namespace PocketAdmin;

internal sealed record ConnectionLogEntry(DateTimeOffset Timestamp, string Message)
{
    internal string Display => FormattableString.Invariant($"{Timestamp:yyyy-MM-dd HH:mm:ss}  {Message}");
}
