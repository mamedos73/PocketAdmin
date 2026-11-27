namespace PocketAdmin;

internal sealed record RemoteCommandResult(int? ExitStatus, string Output, string Error, bool Truncated = false);

internal interface IRemoteCommandSession
{
    Task<RemoteCommandResult> ExecuteAsync(string command, TimeSpan timeout, int outputLimit, CancellationToken token);
}
