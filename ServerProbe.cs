using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PocketAdmin;

internal static class ServerProbe
{
    internal static async Task TcpAsync(ServerProfile profile)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { await client.ConnectAsync(profile.Host, profile.Port, timeout.Token); }
        catch (OperationCanceledException) { throw new SshUserException(UiText.Get("Истекло время проверки TCP.")); }
        catch (SocketException) { throw new SshUserException(UiText.Get("Не удалось открыть TCP-порт сервера.")); }
    }

    internal static async Task<string> FingerprintAsync(ServerProfile profile)
    {
        var info = new ConnectionInfo(profile.Host, profile.Port, profile.User,
            new NoneAuthenticationMethod(profile.User)) { Timeout = TimeSpan.FromSeconds(10) };
        foreach (var algorithm in info.HostKeyAlgorithms.Keys.ToArray())
            if (algorithm != "ssh-ed25519")
                info.HostKeyAlgorithms.Remove(algorithm);
        using var client = new SshClient(info);
        string? fingerprint = null;
        client.HostKeyReceived += (_, args) =>
        {
            // Показ кандидата не устанавливает доверие и не отправляет пользовательский ключ.
            args.CanTrust = false;
            fingerprint = "SHA256:" + args.FingerPrintSHA256.TrimEnd('=');
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try { await client.ConnectAsync(timeout.Token); }
        catch (Exception) when (fingerprint is not null) { }
        catch (Exception) { throw new SshUserException(UiText.Get("Не удалось получить ключ хоста Ed25519.")); }
        return fingerprint ?? throw new SshUserException(UiText.Get("Сервер не предложил ключ Ed25519."));
    }
}
