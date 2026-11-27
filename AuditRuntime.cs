namespace PocketAdmin;

internal static class AuditRuntime
{
    internal static IAuditService Store { get; } =
        new AuditService(Path.Combine(FileSystem.AppDataDirectory, "audit.sqlite3"));
    internal static bool Unavailable { get; private set; }

    internal static async Task RecordAsync(Guid? server, AuditAction action, AuditOutcome result)
    {
        try
        {
            await Store.RecordAsync(new(DateTimeOffset.UtcNow, server, action, result));
            Unavailable = false;
        }
        catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            Unavailable = true;
        }
    }

    internal static async Task<bool> AuthorizeAsync(Guid? server, AuditAction action, string title)
    {
        if (await AppSecurity.ConfirmAsync(title))
            return true;
        await RecordAsync(server, action, AuditOutcome.Denied);
        return false;
    }

    internal static async Task TrackAsync(Guid? server, AuditAction action, Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            await RecordAsync(server, action, AuditOutcome.Cancelled);
            throw;
        }
        catch (Exception)
        {
            await RecordAsync(server, action, AuditOutcome.Failed);
            throw;
        }
        await RecordAsync(server, action, AuditOutcome.Success);
    }
}
