using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace PocketAdmin;

public sealed class SftpService : ISftpService
{
    private SftpClient? client;
    private PrivateKeyFile? sessionKey;
    private SshEndpoint? sessionEndpoint;
    public bool IsConnected => client?.IsConnected == true;
    public bool HasSession => sessionKey is not null;
    public string Home => Active.WorkingDirectory;
    private SftpClient Active => IsConnected && client is { } connected ? connected : throw new SshConnectionLostException();

    public async Task ConnectAsync(SshEndpoint endpoint, byte[] key, string? passphrase, CancellationToken token)
    {
        await DisconnectAsync().ConfigureAwait(false);
        var privateKey = await Task.Run(() => SshService.ReadKey(key, passphrase), token).ConfigureAwait(false);
        try
        {
            client = await OpenClientAsync(endpoint, privateKey, token).ConfigureAwait(false);
            sessionEndpoint = endpoint;
            // Пока пользователь не отключит SFTP, держим разобранный ключ только в памяти.
            // Парольная фраза для восстановления соединения больше не нужна.
            sessionKey = privateKey;
        }
        finally
        {
            if (sessionKey != privateKey)
                privateKey.Dispose();
        }
    }

    private static async Task<SftpClient> OpenClientAsync(SshEndpoint endpoint, PrivateKeyFile privateKey, CancellationToken token)
    {
        var connection = new PrivateKeyConnectionInfo(endpoint.Host, endpoint.Port, endpoint.User, privateKey)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        foreach (string algorithm in connection.HostKeyAlgorithms.Keys.ToArray())
            if (algorithm != "ssh-ed25519")
                connection.HostKeyAlgorithms.Remove(algorithm);

        var candidate = new SftpClient(connection)
        {
            OperationTimeout = TimeSpan.FromSeconds(20),
            KeepAliveInterval = TimeSpan.FromSeconds(30)
        };
        bool rejected = false;
        bool opened = false;
        candidate.HostKeyReceived += (_, args) =>
        {
            // SFTP открывает самостоятельное SSH-соединение и сверяет тот же доверенный отпечаток.
            args.CanTrust = string.Equals("SHA256:" + args.FingerPrintSHA256.TrimEnd('='),
                endpoint.Fingerprint, StringComparison.Ordinal);
            rejected = !args.CanTrust;
        };
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            await candidate.ConnectAsync(deadline.Token).ConfigureAwait(false);
            opened = true;
            return candidate;
        }
        catch (Exception) when (rejected)
        {
            throw new SshTrustException(UiText.Get("Отпечаток сервера SFTP не совпал с доверенным."));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new SshUserException(UiText.Get("Истекло время подключения SFTP."));
        }
        finally
        {
            if (!opened)
                await Task.Run(candidate.Dispose).ConfigureAwait(false);
        }
    }

    public async Task DisconnectAsync()
    {
        var key = Interlocked.Exchange(ref sessionKey, null);
        sessionEndpoint = null;
        try { await CloseClientAsync().ConfigureAwait(false); }
        finally { key?.Dispose(); }
    }

    internal Task SuspendTransportAsync() => CloseClientAsync();

    internal async Task ResumeTransportAsync(CancellationToken token) => _ = await ReadyAsync(token).ConfigureAwait(false);

    private Task CloseClientAsync()
    {
        var previous = Interlocked.Exchange(ref client, null);
        return previous is null ? Task.CompletedTask : Task.Run(previous.Dispose);
    }

    private async Task<SftpClient> ReadyAsync(CancellationToken token)
    {
        if (IsConnected)
            return Active;
        if (sessionEndpoint is not { } endpoint || sessionKey is not { } key)
            throw new SshConnectionLostException();
        await CloseClientAsync().ConfigureAwait(false);
        client = await OpenClientAsync(endpoint, key, token).ConfigureAwait(false);
        return client;
    }

    private async Task<SftpClient> PreflightAsync(Func<SftpClient, Task> check, CancellationToken token)
    {
        var connection = await ReadyAsync(token).ConfigureAwait(false);
        try
        {
            await check(connection).ConfigureAwait(false);
            return connection;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is SshConnectionException or SshOperationTimeoutException || !connection.IsConnected))
        {
            // Повторяем только чтение метаданных, до открытия потока или изменения файлов.
            await CloseClientAsync().ConfigureAwait(false);
            connection = await ReadyAsync(token).ConfigureAwait(false);
            await check(connection).ConfigureAwait(false);
            return connection;
        }
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken token)
    {
        var connection = await PreflightAsync(current => RequireDirectoryAsync(current, path, token), token).ConfigureAwait(false);
        var entries = new List<RemoteEntry>();
        await foreach (var file in connection.ListDirectoryAsync(path, token).ConfigureAwait(false))
        {
            if (file.Name is "." or ".." || file.Name.Contains('/'))
                continue;
            // Используем имя из листинга: REALPATH может раскрыть символическую ссылку.
            entries.Add(ToEntry(path.TrimEnd('/') + "/" + file.Name, file.Name, file.Attributes));
        }
        return entries;
    }

    public async Task<RemoteEntry?> FindAsync(string path, CancellationToken token)
    {
        RemoteEntry? entry = null;
        await PreflightAsync(async current => entry = await FindAsync(current, path, token).ConfigureAwait(false), token).ConfigureAwait(false);
        return entry;
    }

    private static async Task<RemoteEntry?> FindAsync(SftpClient connection, string path, CancellationToken token)
    {
        try
        {
            var file = await connection.GetAsync(path, token).ConfigureAwait(false);
            if (!string.Equals(file.FullName.TrimEnd('/'), path.TrimEnd('/'), StringComparison.Ordinal))
                return new RemoteEntry(path, path[(path.LastIndexOf('/') + 1)..], SftpEntryKind.Link, 0, default, 0, 0, 0);
            return ToEntry(path, file.Name, file.Attributes);
        }
        catch (SftpPathNotFoundException) { return null; }
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken token)
    {
        var connection = await PreflightAsync(current => RequireDirectoryAsync(current, RemotePath.Parent(path), token), token).ConfigureAwait(false);
        await connection.CreateDirectoryAsync(path, token).ConfigureAwait(false);
    }

    public async Task MoveAsync(RemoteEntry source, string target, CancellationToken token)
    {
        var connection = await PreflightAsync(current => CheckSelectedAsync(current, source, token), token).ConfigureAwait(false);
        await RequireDirectoryAsync(connection, RemotePath.Parent(target), token).ConfigureAwait(false);
        if (await FindAsync(connection, target, token).ConfigureAwait(false) is not null)
            throw new SshUserException(UiText.Get("По новому пути уже есть объект. Укажите свободное имя."));
        await connection.RenameFileAsync(source.Path, target, token).ConfigureAwait(false);
    }

    public async Task DeleteAsync(RemoteEntry entry, CancellationToken token)
    {
        var connection = await PreflightAsync(current => CheckSelectedAsync(current, entry, token), token).ConfigureAwait(false);
        // Удаление каталога выполняется только для пустого каталога.
        if (entry.Directory)
            await connection.DeleteDirectoryAsync(entry.Path, token).ConfigureAwait(false);
        else
            await connection.DeleteFileAsync(entry.Path, token).ConfigureAwait(false);
    }

    public async Task UploadAsync(string path, Stream source, long? length, RemoteEntry? overwrite,
        IProgress<SftpTransfer> progress, CancellationToken token)
    {
        var connection = await PreflightAsync(current => RequireDirectoryAsync(current, RemotePath.Parent(path), token), token).ConfigureAwait(false);
        await UploadCoreAsync(connection, path, source, length, overwrite, null, progress, token).ConfigureAwait(false);
    }

    private static async Task UploadCoreAsync(SftpClient connection, string path, Stream source, long? length,
        RemoteEntry? overwrite, byte[]? originalDigest, IProgress<SftpTransfer> progress, CancellationToken token)
    {
        if (overwrite is not null && (!overwrite.Regular || overwrite.Path != path))
            throw new SshUserException(UiText.Get("Перезаписать можно только выбранный обычный файл."));
        if (overwrite is not null && (overwrite.Mode & 3584) != 0)
            throw new SshUserException(UiText.Get("Файл имеет специальные биты доступа. Перезапись отменена."));
        string parent = RemotePath.Parent(path);
        await RequireDirectoryAsync(connection, parent, token).ConfigureAwait(false);
        await CheckTargetAsync(connection, path, overwrite, token).ConfigureAwait(false);

        string staging = RemotePath.Child(parent, ".pocketadmin-" + Guid.NewGuid().ToString("N") + ".part");
        bool created = false;
        bool committed = false;
        try
        {
            token.ThrowIfCancellationRequested();
            await using (var remote = await connection.OpenAsync(staging, FileMode.CreateNew, FileAccess.Write, CancellationToken.None).ConfigureAwait(false))
            {
                created = true;
                // Пока файл передаётся, его содержимое доступно только владельцу.
                await Task.Run(() => connection.ChangePermissions(staging, 600), token).ConfigureAwait(false);
                await CopyAsync(source, remote, length, progress, token).ConfigureAwait(false);
                await remote.FlushAsync(token).ConfigureAwait(false);
            }

            if (overwrite is not null)
            {
                await Task.Run(() =>
                {
                    var attributes = connection.GetAttributes(staging);
                    if (attributes.UserId != overwrite.UserId || attributes.GroupId != overwrite.GroupId)
                        throw new SshUserException(UiText.Get("Перезапись изменила бы владельца или группу файла."));
                    // SSH.NET принимает восьмеричные цифры режима в десятичном Int16.
                    short mode = (short)((overwrite.Mode >> 6) * 100 + ((overwrite.Mode >> 3) & 7) * 10 + (overwrite.Mode & 7));
                    connection.ChangePermissions(staging, mode);
                }, token).ConfigureAwait(false);
            }
            await CheckTargetAsync(connection, path, overwrite, token).ConfigureAwait(false);
            if (originalDigest is not null)
            {
                byte[] current = await ReadBytesAsync(connection, overwrite!, token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(current), originalDigest))
                    throw new SshUserException(UiText.Get("Файл изменился на сервере. Откройте его заново перед сохранением."));
            }

            // Отмену проверяем до отправки rename, чтобы не потерять результат уже выполненной записи.
            token.ThrowIfCancellationRequested();
            if (overwrite is null)
                await connection.RenameFileAsync(staging, path, CancellationToken.None).ConfigureAwait(false);
            else
                await Task.Run(() => connection.RenameFile(staging, path, isPosix: true)).ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            if (created && !committed)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await connection.DeleteFileAsync(staging, cleanup.Token).ConfigureAwait(false);
                }
                catch (SftpPathNotFoundException) { }
                catch (Exception)
                {
                    throw new SshUserException(UiText.Get("Не удалось убрать временный файл передачи. Проверьте каталог после подключения."));
                }
            }
        }
    }

    public async Task DownloadAsync(RemoteEntry entry, Stream destination, IProgress<SftpTransfer> progress, CancellationToken token)
    {
        RequireRegular(entry);
        var connection = await PreflightAsync(current => CheckSelectedAsync(current, entry, token), token).ConfigureAwait(false);
        await using var remote = await connection.OpenAsync(entry.Path, FileMode.Open, FileAccess.Read, token).ConfigureAwait(false);
        await CopyAsync(remote, destination, entry.Size, progress, token).ConfigureAwait(false);
    }

    public async Task<RemoteText> ReadTextAsync(RemoteEntry entry, CancellationToken token)
    {
        var connection = await PreflightAsync(current => CheckSelectedAsync(current, entry, token), token).ConfigureAwait(false);
        byte[] bytes = await ReadBytesAsync(connection, entry, token).ConfigureAwait(false);
        var (text, encoding) = RemoteTextFormat.Decode(bytes);
        return new RemoteText(entry, text, SHA256.HashData(bytes), encoding);
    }

    public async Task<RemoteText> SaveTextAsync(RemoteText original, string text, IProgress<SftpTransfer> progress, CancellationToken token)
    {
        byte[] bytes = RemoteTextFormat.Encode(text, original.Encoding);
        using var source = new MemoryStream(bytes, writable: false);
        var connection = await PreflightAsync(current => CheckSelectedAsync(current, original.Entry, token), token).ConfigureAwait(false);
        await UploadCoreAsync(connection, original.Entry.Path, source, bytes.Length, original.Entry,
            original.Digest, progress, token).ConfigureAwait(false);
        var saved = await FindAsync(connection, original.Entry.Path, CancellationToken.None).ConfigureAwait(false);
        return new RemoteText(saved ?? throw new SshUserException(UiText.Get("Файл сохранён, но его свойства недоступны.")),
            text, SHA256.HashData(bytes), original.Encoding);
    }

    private static async Task<byte[]> ReadBytesAsync(SftpClient connection, RemoteEntry entry, CancellationToken token)
    {
        RequireRegular(entry);
        if (entry.Size > RemoteTextFormat.Limit)
            throw new SshUserException(UiText.Get("Предпросмотр и редактор поддерживают файлы до 1 МиБ."));
        await CheckSelectedAsync(connection, entry, token).ConfigureAwait(false);
        await using var remote = await connection.OpenAsync(entry.Path, FileMode.Open, FileAccess.Read, token).ConfigureAwait(false);
        byte[] bytes = new byte[checked((int)entry.Size)];
        int read = await remote.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: token).ConfigureAwait(false);
        if (read != bytes.Length || await remote.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
            throw new SshUserException(UiText.Get("Размер файла изменился во время чтения."));
        return bytes;
    }

    private static async Task CopyAsync(Stream source, Stream target, long? total, IProgress<SftpTransfer> progress, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        var clock = Stopwatch.StartNew();
        long bytes = 0;
        long last = 0;
        try
        {
            while (await source.ReadAsync(buffer.AsMemory(0, 65536), token).ConfigureAwait(false) is > 0 and var count)
            {
                bytes += count;
                if (total is long size && bytes > size)
                    throw new SshUserException(UiText.Get("Размер файла изменился во время передачи."));
                await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                if (clock.ElapsedMilliseconds - last >= 150)
                {
                    progress.Report(new SftpTransfer(bytes, total, bytes / Math.Max(.001, clock.Elapsed.TotalSeconds)));
                    last = clock.ElapsedMilliseconds;
                }
            }
            if (total is long expected && bytes != expected)
                throw new SshUserException(UiText.Get("Размер файла изменился во время передачи."));
            token.ThrowIfCancellationRequested();
            progress.Report(new SftpTransfer(bytes, total ?? bytes, bytes / Math.Max(.001, clock.Elapsed.TotalSeconds)));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static async Task CheckTargetAsync(SftpClient connection, string path, RemoteEntry? expected, CancellationToken token)
    {
        if (await FindAsync(connection, path, token).ConfigureAwait(false) != expected)
            throw new SshUserException(UiText.Get("Файл появился или изменился на сервере. Обновите список и повторите операцию."));
    }

    private static async Task CheckSelectedAsync(SftpClient connection, RemoteEntry entry, CancellationToken token)
    {
        if ((!entry.Directory && !entry.Regular) || entry.Path == "/")
            throw new SshUserException(UiText.Get("Операция доступна для обычных файлов и каталогов."));
        await RequireDirectoryAsync(connection, RemotePath.Parent(entry.Path), token).ConfigureAwait(false);
        await CheckTargetAsync(connection, entry.Path, entry, token).ConfigureAwait(false);
    }

    private static async Task RequireDirectoryAsync(SftpClient connection, string path, CancellationToken token)
    {
        if (await FindAsync(connection, path, token).ConfigureAwait(false) is not { Directory: true })
            throw new SshUserException(UiText.Get("Каталог недоступен или путь ведёт через символическую ссылку."));
    }

    private static void RequireRegular(RemoteEntry entry)
    {
        if (!entry.Regular)
            throw new SshUserException(UiText.Get("Доступно только для обычных файлов."));
    }

    private static RemoteEntry ToEntry(string path, string name, SftpFileAttributes attributes)
    {
        var kind = attributes.IsSymbolicLink ? SftpEntryKind.Link : attributes.IsDirectory ? SftpEntryKind.Directory :
            attributes.IsRegularFile ? SftpEntryKind.File : SftpEntryKind.Other;
        short mode = (short)((attributes.OwnerCanRead ? 256 : 0) | (attributes.OwnerCanWrite ? 128 : 0) |
            (attributes.OwnerCanExecute ? 64 : 0) | (attributes.GroupCanRead ? 32 : 0) |
            (attributes.GroupCanWrite ? 16 : 0) | (attributes.GroupCanExecute ? 8 : 0) |
            (attributes.OthersCanRead ? 4 : 0) | (attributes.OthersCanWrite ? 2 : 0) |
            (attributes.OthersCanExecute ? 1 : 0) | (attributes.IsUIDBitSet ? 2048 : 0) |
            (attributes.IsGroupIDBitSet ? 1024 : 0) | (attributes.IsStickyBitSet ? 512 : 0));
        return new RemoteEntry(path, name, kind, attributes.Size, attributes.LastWriteTimeUtc,
            attributes.UserId, attributes.GroupId, mode);
    }
}
