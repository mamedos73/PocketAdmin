using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace PocketAdmin;

public sealed class SshService : ISshService
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
    private volatile SshClient? client;

    public bool IsConnected => client?.IsConnected == true;

    public Task<ServerInfo> ConnectAsync(SshEndpoint endpoint, byte[] key, string? passphrase, IProgress<string> progress) =>
        ConnectCoreAsync(endpoint, key, passphrase, progress, CancellationToken.None);

    internal Task<ServerInfo> ReconnectAsync(SshEndpoint endpoint, byte[] key, IProgress<string> progress, CancellationToken token) =>
        ConnectCoreAsync(endpoint, key, null, progress, token);

    private async Task<ServerInfo> ConnectCoreAsync(SshEndpoint endpoint, byte[] key, string? passphrase,
        IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await DisconnectAsync();

        // Разбор зашифрованного ключа выполняется вне потока интерфейса.
        using var privateKey = await Task.Run(() => ReadKey(key, passphrase));
        progress.Report(UiText.Get("Ключ Ed25519 открыт."));
        var connectionInfo = new PrivateKeyConnectionInfo(endpoint.Host, endpoint.Port, endpoint.User, privateKey)
        {
            Timeout = ConnectTimeout
        };
        // Сверяем именно ключ хоста Ed25519, указанный в настройках.
        foreach (string algorithm in connectionInfo.HostKeyAlgorithms.Keys.ToArray())
        {
            if (algorithm != "ssh-ed25519")
                connectionInfo.HostKeyAlgorithms.Remove(algorithm);
        }
        var candidate = new SshClient(connectionInfo) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        bool hostKeyRejected = false;
        int receivedIdentification = 0;
        int checkedHostKey = 0;
        EventHandler<SshIdentificationEventArgs> onIdentification = (_, _) =>
        {
            Interlocked.Exchange(ref receivedIdentification, 1);
            progress.Report(UiText.Get("TCP: соединение установлено, сервер ответил по SSH."));
        };
        candidate.ServerIdentificationReceived += onIdentification;

        // Проверяем заранее сверенный отпечаток до отправки данных аутентификации.
        candidate.HostKeyReceived += (_, args) =>
        {
            args.CanTrust = string.Equals("SHA256:" + args.FingerPrintSHA256.TrimEnd('='),
                endpoint.Fingerprint, StringComparison.Ordinal);
            hostKeyRejected = !args.CanTrust;
            if (Interlocked.Exchange(ref checkedHostKey, 1) == 0)
            {
                progress.Report(UiText.Get("Проверка отпечатка ключа сервера Ed25519."));
                if (args.CanTrust)
                {
                    progress.Report(UiText.Get("Отпечаток сервера подтверждён."));
                    progress.Report(UiText.Get("Аутентификация: ожидаем подтверждение ключа пользователя."));
                }
            }
        };

        try
        {
            progress.Report(UiText.Get("TCP: подключение к серверу и ожидание ответа SSH."));
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(ConnectTimeout);
                await candidate.ConnectAsync(deadline.Token);
            }
            if (!candidate.IsConnected)
                throw new SshUserException(UiText.Get("SSH-сеанс завершился до подтверждения аутентификации."));

            progress.Report(UiText.Get("Аутентификация пройдена. Читаем сведения об Ubuntu."));

            // Фиксированные команды читают только сведения о системе.
            string hostName = await ReadAsync(candidate, "hostname", token);
            string kernel = await ReadAsync(candidate, "uname -r", token);
            string uptime = await ReadAsync(candidate, "cat /proc/uptime", token);
            string uptimeSeconds = uptime.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (!double.TryParse(uptimeSeconds, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
                || !double.IsFinite(seconds) || seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
                throw new SshUserException(UiText.Get("Сервер вернул время работы в неизвестном формате."));

            var info = new ServerInfo(hostName, kernel, TimeSpan.FromSeconds(seconds));
            token.ThrowIfCancellationRequested();
            client = candidate;
            return info;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception) when (hostKeyRejected)
        {
            throw new SshTrustException(UiText.Get("Отпечаток сервера не совпал. Сверьте ключ сервера через доверенный канал."));
        }
        catch (SshAuthenticationException)
        {
            throw new SshLoginException(UiText.Get("Сервер отклонил SSH-ключ. Проверьте имя пользователя и разрешённый публичный ключ."));
        }
        catch (Exception error) when (error is OperationCanceledException or SshOperationTimeoutException or TimeoutException)
        {
            string stage = Volatile.Read(ref receivedIdentification) == 0
                ? UiText.Get("TCP или ответа SSH. Проверьте Tailscale, доступность сервера и порт.")
                : Volatile.Read(ref checkedHostKey) == 0
                    ? UiText.Get("обмена ключами SSH.")
                    : candidate.IsConnected ? UiText.Get("ответа на команду чтения.") : UiText.Get("аутентификации SSH.");
            throw new SshUserException(UiText.Format("Истекло время ожидания {0}", stage));
        }
        catch (SocketException error)
        {
            throw new SshUserException(error.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => UiText.Get("Сервер отклонил TCP-соединение. Проверьте порт и доступность службы SSH."),
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => UiText.Get("Не удалось разрешить адрес сервера. Проверьте имя и DNS в Tailscale."),
                SocketError.NetworkUnreachable or SocketError.HostUnreachable => UiText.Get("Нет маршрута до сервера. Проверьте подключение Tailscale на телефоне."),
                SocketError.TimedOut => UiText.Get("Сервер не ответил на сетевое соединение вовремя. Проверьте Tailscale и порт SSH."),
                _ => UiText.Get("Сетевое соединение прервано. Проверьте Tailscale, адрес и порт.")
            });
        }
        catch (SshConnectionException error) when (error.DisconnectReason == DisconnectReason.KeyExchangeFailed)
        {
            throw new SshUserException(UiText.Get("Обмен ключами SSH не удался. Проверьте, что сервер предлагает ключ хоста Ed25519."));
        }
        catch (SshException)
        {
            throw new SshUserException(UiText.Get("SSH-сеанс прерван или сервер отклонил обмен. Проверьте последний этап в журнале."));
        }
        catch (IOException)
        {
            throw new SshUserException(UiText.Get("Не удалось прочитать ответ SSH. Проверьте доступность сервера через Tailscale."));
        }
        finally
        {
            candidate.ServerIdentificationReceived -= onIdentification;
            if (client != candidate)
                await Task.Run(candidate.Dispose);
        }
    }

    public Task<ServerTelemetry> ReadTelemetryAsync(CancellationToken cancellationToken) =>
        // SSH.NET открывает канал синхронно даже перед асинхронным чтением.
        Task.Run(() => ReadTelemetryCoreAsync(cancellationToken), cancellationToken);

    private async Task<ServerTelemetry> ReadTelemetryCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = client;
        if (connection?.IsConnected != true)
            throw new SshConnectionLostException();

        try
        {
            using var command = connection.CreateCommand(UbuntuTelemetry.Command);
            command.CommandTimeout = TimeSpan.FromSeconds(9);
            await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (command.ExitStatus != 0 || string.IsNullOrWhiteSpace(command.Result))
                throw new SshUserException(UiText.Get("Сервер не вернул снимок показателей."));
            return UbuntuTelemetry.Parse(command.Result);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            (error is SocketException or SshConnectionException || !connection.IsConnected))
        {
            throw new SshConnectionLostException(error switch
            {
                SocketException socket => UiText.Get("Сетевая ошибка SSH: ") + socket.SocketErrorCode,
                SshConnectionException sshError => UiText.Get("Сервер или транспорт завершил SSH: ") + sshError.DisconnectReason,
                _ => UiText.Get("SSH.NET сообщил о закрытом транспорте.")
            });
        }
    }

    public Task<SshTerminalChannel> OpenTerminalAsync(uint columns, uint rows) => Task.Run(() =>
    {
        var connection = client;
        if (connection?.IsConnected != true)
            throw new SshConnectionLostException();

        // PTY работает на отдельном канале того же соединения, что и мониторинг.
        var stream = connection.CreateShellStream("xterm-256color", columns, rows, 0, 0, 32768);
        return new SshTerminalChannel(stream, () => ReferenceEquals(client, connection) && connection.IsConnected);
    });

    internal IRemoteCommandSession OpenCommandSession()
    {
        var connection = client;
        if (connection?.IsConnected != true)
            throw new SshConnectionLostException();
        return new CommandSession(connection, () => ReferenceEquals(client, connection));
    }

    private sealed class CommandSession(SshClient connection, Func<bool> isCurrent) : IRemoteCommandSession
    {
        public Task<RemoteCommandResult> ExecuteAsync(string text, TimeSpan timeout, int outputLimit, CancellationToken token) =>
            Task.Run(async () =>
            {
                if (!isCurrent() || !connection.IsConnected)
                    throw new SshConnectionLostException();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(timeout + TimeSpan.FromSeconds(2));
                using var command = connection.CreateCommand(text);
                command.CommandTimeout = timeout;
                var execution = command.ExecuteAsync(deadline.Token);
                // Читаем оба потока сразу, чтобы объём вывода не рос в памяти SSH.NET.
                var output = ReadBoundedAsync(command.OutputStream, outputLimit, deadline.Token);
                var errors = ReadBoundedAsync(command.ExtendedOutputStream, 8192, deadline.Token);
                try
                {
                    await Task.WhenAll(execution, output, errors).ConfigureAwait(false);
                    return new RemoteCommandResult(command.ExitStatus, output.Result.Text, errors.Result.Text, output.Result.Truncated);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new SshOperationTimeoutException("Remote operation timed out.");
                }
            }, token);

        private static async Task<(string Text, bool Truncated)> ReadBoundedAsync(Stream stream, int limit, CancellationToken token)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var builder = new StringBuilder(Math.Min(limit, 8192));
            char[] buffer = new char[4096];
            bool truncated = false;
            while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is > 0 and var count)
            {
                int available = Math.Min(count, limit - builder.Length);
                builder.Append(buffer, 0, available);
                truncated |= available != count;
            }
            return (builder.ToString(), truncated);
        }
    }

    public async Task DisconnectAsync()
    {
        var previous = client;
        client = null;
        if (previous is not null)
            await Task.Run(previous.Dispose);
    }

    internal static PrivateKeyFile ReadKey(byte[] bytes, string? passphrase)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        PrivateKeyFile key;
        try
        {
            key = new PrivateKeyFile(stream, string.IsNullOrEmpty(passphrase) ? null : passphrase);
        }
        catch (Exception error) when (error is SshException or ArgumentException or InvalidOperationException
            or FormatException or System.Security.Cryptography.CryptographicException)
        {
            throw new SshUserException(UiText.Get("Не удалось открыть приватный ключ. Проверьте файл и парольную фразу."));
        }

        if (key.Key is Renci.SshNet.Security.ED25519Key)
            return key;

        key.Dispose();
        throw new SshUserException(UiText.Get("Выберите приватный ключ Ed25519."));
    }

    private static async Task<string> ReadAsync(SshClient connection, string commandText, CancellationToken token)
    {
        using var command = connection.CreateCommand(commandText);
        command.CommandTimeout = CommandTimeout;
        await command.ExecuteAsync(token);
        string output = command.Result;
        if (command.ExitStatus != 0 || string.IsNullOrWhiteSpace(output))
            throw new SshUserException(UiText.Get("Подключение установлено, но прочитать сведения о сервере не удалось."));
        return output.Trim();
    }
}

internal class SshUserException(string message) : Exception(message);
internal sealed class SshTrustException(string message) : SshUserException(message);
internal sealed class SshLoginException(string message) : SshUserException(message);

internal sealed class SshConnectionLostException(string? reason = null) : Exception(reason ?? UiText.Get("SSH.NET сообщил о закрытом транспорте."));
