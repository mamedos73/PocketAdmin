using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PocketAdmin;

public enum AuditAction
{
    SshConnect = 1, SshDisconnect, SftpConnect, SftpDisconnect, Authentication, ProfileSave,
    ProfileDelete, ProfileImport, HostTrust, KeyReplace, KeyDelete, FileCreate, FileMove, FileDelete,
    FileUpload, FileDownload, FileRead, FileSave, SystemdStart, SystemdStop, SystemdRestart,
    SystemdEnable, SystemdDisable, EmergencyDisconnect, ApplicationUnlock, PolicyChange
}

public enum AuditOutcome { Success = 1, Failed, Denied, Cancelled }

public sealed record AuditEvent(DateTimeOffset Time, Guid? Server, AuditAction Action, AuditOutcome Outcome);

public interface IAuditService
{
    Task RecordAsync(AuditEvent entry);
    Task<IReadOnlyList<AuditEvent>> ReadAsync(Guid? server, DateTimeOffset start, AuditAction? action, int maximum,
        bool localOnly = false);
}

internal sealed class AuditService(string path, TimeProvider? clock = null) : IAuditService
{
    internal const int MaximumRows = 10000;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

    public Task RecordAsync(AuditEvent entry)
    {
        if (!Enum.IsDefined(entry.Action) || !Enum.IsDefined(entry.Outcome))
            throw new ArgumentOutOfRangeException(nameof(entry));
        return RunAsync(db =>
        {
            // Таблица принимает только время, UUID и перечисления. Свободного текста нет.
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO audit(stamp,server,action,outcome) VALUES($stamp,$server,$action,$outcome);
                DELETE FROM audit WHERE stamp<$cutoff;
                DELETE FROM audit WHERE id < COALESCE((SELECT id FROM audit ORDER BY id DESC LIMIT 1 OFFSET $cap),0);
                """;
            command.Parameters.AddWithValue("$stamp", entry.Time.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$server", entry.Server?.ToString("N") ?? "");
            command.Parameters.AddWithValue("$action", (int)entry.Action);
            command.Parameters.AddWithValue("$outcome", (int)entry.Outcome);
            command.Parameters.AddWithValue("$cutoff", Cutoff);
            command.Parameters.AddWithValue("$cap", MaximumRows - 1);
            command.ExecuteNonQuery();
            transaction.Commit();
            return true;
        });
    }

    public Task<IReadOnlyList<AuditEvent>> ReadAsync(Guid? server, DateTimeOffset start, AuditAction? action, int maximum,
        bool localOnly = false) => RunAsync<IReadOnlyList<AuditEvent>>(db =>
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT stamp,server,action,outcome FROM audit
            WHERE stamp >= $start AND ($server IS NULL OR server=$server) AND ($action IS NULL OR action=$action)
            ORDER BY stamp DESC,id DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$start", Math.Max(start.ToUnixTimeMilliseconds(), Cutoff));
        command.Parameters.AddWithValue("$server", localOnly ? "" : (object?)server?.ToString("N") ?? DBNull.Value);
        command.Parameters.AddWithValue("$action", action.HasValue ? (int)action.Value : DBNull.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(maximum, 1, MaximumRows));
        using var reader = command.ExecuteReader();
        var entries = new List<AuditEvent>();
        while (reader.Read())
            entries.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),
                Guid.TryParseExact(reader.GetString(1), "N", out var id) ? id : null,
                (AuditAction)reader.GetInt32(2), (AuditOutcome)reader.GetInt32(3)));
        return entries;
    });

    internal static string Anonymize(IReadOnlyList<AuditEvent> entries)
    {
        var servers = new Dictionary<Guid, int>();
        return JsonSerializer.Serialize(entries.Select(entry =>
        {
            string server = "device";
            if (entry.Server is Guid id)
            {
                if (!servers.TryGetValue(id, out int ordinal))
                    servers.Add(id, ordinal = servers.Count + 1);
                server = "server-" + ordinal.ToString(CultureInfo.InvariantCulture);
            }
            return new { time_utc = entry.Time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                server, operation = entry.Action.ToString(), outcome = entry.Outcome.ToString() };
        }).ToArray(), new JsonSerializerOptions { WriteIndented = true });
    }

    private long Cutoff => time.GetUtcNow().AddDays(-30).ToUnixTimeMilliseconds();

    private async Task<T> RunAsync<T>(Func<SqliteConnection, T> work)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var db = new SqliteConnection(connection);
                db.Open();
                using var init = db.CreateCommand();
                init.CommandText = """
                    PRAGMA max_page_count=1024;
                    CREATE TABLE IF NOT EXISTS audit(
                        id INTEGER PRIMARY KEY, stamp INTEGER NOT NULL, server TEXT NOT NULL,
                        action INTEGER NOT NULL, outcome INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS audit_time ON audit(stamp);
                    """;
                init.ExecuteNonQuery();
                using var trim = db.CreateCommand();
                trim.CommandText = "DELETE FROM audit WHERE stamp < $cutoff";
                trim.Parameters.AddWithValue("$cutoff", Cutoff);
                trim.ExecuteNonQuery();
                return work(db);
            }).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
}
