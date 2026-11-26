namespace PocketAdmin;

public sealed record SshEndpoint(string Host, int Port, string User, string Fingerprint);
public sealed record ServerInfo(string HostName, string Kernel, TimeSpan Uptime);
public sealed record SshTerminalChannel(Renci.SshNet.ShellStream Stream, Func<bool> IsConnected);

public interface ISshService
{
    bool IsConnected { get; }
    Task<ServerInfo> ConnectAsync(SshEndpoint endpoint, byte[] key, string? passphrase, IProgress<string> progress);
    Task<ServerTelemetry> ReadTelemetryAsync(CancellationToken cancellationToken);
    Task<SshTerminalChannel> OpenTerminalAsync(uint columns, uint rows);
    Task DisconnectAsync();
}
