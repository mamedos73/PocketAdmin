using System.Globalization;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PocketAdmin;

public sealed class SshService : ISshService
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
    private SshClient? client;

    public bool IsConnected => client?.IsConnected == true;

    public async Task<ServerInfo> ConnectAsync(SshEndpoint endpoint, byte[] key, string? passphrase)
    {
        await DisconnectAsync();

        // Разбор зашифрованного ключа выполняется вне потока интерфейса.
        using var privateKey = await Task.Run(() => ReadKey(key, passphrase));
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

        // Проверяем заранее сверенный отпечаток до отправки данных аутентификации.
        candidate.HostKeyReceived += (_, args) =>
        {
            args.CanTrust = string.Equals("SHA256:" + args.FingerPrintSHA256.TrimEnd('='),
                endpoint.Fingerprint, StringComparison.Ordinal);
            hostKeyRejected = !args.CanTrust;
        };

        try
        {
            using (var deadline = new CancellationTokenSource(ConnectTimeout))
                await candidate.ConnectAsync(deadline.Token);

            // Фиксированные команды читают только сведения о системе.
            string hostName = await ReadAsync(candidate, "hostname");
            string kernel = await ReadAsync(candidate, "uname -r");
            string uptime = await ReadAsync(candidate, "cat /proc/uptime");
            string uptimeSeconds = uptime.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (!double.TryParse(uptimeSeconds, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
                || !double.IsFinite(seconds) || seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
                throw new SshUserException("Сервер вернул время работы в неизвестном формате.");

            var info = new ServerInfo(hostName, kernel, TimeSpan.FromSeconds(seconds));
            client = candidate;
            return info;
        }
        catch (Exception) when (hostKeyRejected)
        {
            throw new SshUserException("Отпечаток сервера не совпал. Сверьте ключ сервера через доверенный канал.");
        }
        catch (SshAuthenticationException)
        {
            throw new SshUserException("Сервер отклонил SSH-ключ. Проверьте имя пользователя и разрешённый публичный ключ.");
        }
        catch (Exception error) when (error is OperationCanceledException or SshOperationTimeoutException or TimeoutException)
        {
            throw new SshUserException("Истекло время ожидания SSH. Проверьте доступность сервера через Tailscale.");
        }
        catch (Exception error) when (error is SocketException or SshConnectionException or IOException)
        {
            throw new SshUserException("Соединение с сервером прервано или недоступно. Проверьте Tailscale, адрес и порт.");
        }
        finally
        {
            if (client != candidate)
                await Task.Run(candidate.Dispose);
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
            throw new SshUserException("Не удалось открыть приватный ключ. Проверьте файл и парольную фразу.");
        }

        if (key.Key is Renci.SshNet.Security.ED25519Key)
            return key;

        key.Dispose();
        throw new SshUserException("Выберите приватный ключ Ed25519.");
    }

    private static async Task<string> ReadAsync(SshClient connection, string commandText)
    {
        using var command = connection.CreateCommand(commandText);
        command.CommandTimeout = CommandTimeout;
        await command.ExecuteAsync();
        string output = command.Result;
        if (command.ExitStatus != 0 || string.IsNullOrWhiteSpace(output))
            throw new SshUserException("Подключение установлено, но прочитать сведения о сервере не удалось.");
        return output.Trim();
    }
}

internal sealed class SshUserException(string message) : Exception(message);
