using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace PocketAdmin;

public sealed record HistoryPoint(long Bucket, long Count, double Sum, double Minimum, double Maximum)
{
    public double Average => Sum / Count;
}

public sealed record MetricDefinition(string Code, string Name, string Unit)
{
    public static IReadOnlyList<MetricDefinition> All { get; } =
    [
        new("cpu", "CPU", "%"), new("ram", "RAM", "%"), new("swap", "Swap", "%"),
        new("disk", UiText.Get("Заполнение дисков"), "%"), new("temp", UiText.Get("Температура CPU"), "°C"),
        new("rx", UiText.Get("Сеть · приём"), UiText.Get("Б/с")), new("tx", UiText.Get("Сеть · передача"), UiText.Get("Б/с")),
        new("read", UiText.Get("Диски · чтение"), UiText.Get("Б/с")), new("write", UiText.Get("Диски · запись"), UiText.Get("Б/с")),
        new("load1", UiText.Get("Load Average · 1 мин"), ""), new("load5", UiText.Get("Load Average · 5 мин"), ""),
        new("load15", UiText.Get("Load Average · 15 мин"), ""), new("processes", UiText.Get("Процессы"), "")
    ];
}

internal sealed class MonitoringHistory(string path)
{
    private readonly string connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    private readonly SemaphoreSlim gate = new(1, 1);
    private long nextMaintenance;

    private async Task<T> RunAsync<T>(Func<SqliteConnection, T> run)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var db = new SqliteConnection(connectionString);
                db.Open();
                Execute(db, null, """
                    PRAGMA max_page_count=16384;
                    CREATE TABLE IF NOT EXISTS samples (
                      server TEXT NOT NULL, metric TEXT NOT NULL, resolution INTEGER NOT NULL, bucket INTEGER NOT NULL,
                      n INTEGER NOT NULL, sum REAL NOT NULL, min REAL NOT NULL, max REAL NOT NULL,
                      PRIMARY KEY(server,metric,resolution,bucket)
                    ) WITHOUT ROWID;
                    CREATE INDEX IF NOT EXISTS samples_expiry ON samples(resolution,bucket);
                    CREATE TABLE IF NOT EXISTS alerts (
                      id INTEGER PRIMARY KEY, server TEXT NOT NULL, stamp INTEGER NOT NULL, code TEXT NOT NULL, message TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS alerts_server_time ON alerts(server,stamp);
                    """);
                return run(db);
            }).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public Task RecordAsync(Guid server, DateTimeOffset time, IReadOnlyDictionary<string, double> metrics,
        IReadOnlyList<MonitoringAlert> alerts) => RunAsync(db =>
    {
        long stamp = time.ToUnixTimeSeconds();
        bool maintain = stamp >= nextMaintenance;
        using var tx = db.BeginTransaction();
        if (maintain)
            Maintain(db, tx, stamp);
        foreach (var metric in MetricDefinition.All)
        {
            if (!metrics.TryGetValue(metric.Code, out double value) || !double.IsFinite(value))
                continue;
            Execute(db, tx, """
                INSERT INTO samples VALUES($server,$metric,60,$bucket,1,$value,$value,$value)
                ON CONFLICT DO UPDATE SET n=n+1,sum=sum+excluded.sum,min=min(min,excluded.min),max=max(max,excluded.max);
                """, ("$server", server.ToString("N")), ("$metric", metric.Code), ("$bucket", stamp / 60 * 60), ("$value", value));
        }
        foreach (var alert in alerts)
            Execute(db, tx, "INSERT INTO alerts(server,stamp,code,message) VALUES($server,$stamp,$code,$message)",
                ("$server", server.ToString("N")), ("$stamp", alert.Time.ToUnixTimeSeconds()), ("$code", alert.Code), ("$message", alert.Message));
        tx.Commit();
        if (maintain)
            nextMaintenance = stamp + 300;
        return true;
    });

    private static void Maintain(SqliteConnection db, SqliteTransaction tx, long stamp)
    {
        // Переносим минутные корзины целыми часами, сохраняя вес, минимум и максимум.
        long cutoff = (stamp - 2 * 86400) / 3600 * 3600;
        Execute(db, tx, """
            INSERT INTO samples
            SELECT server,metric,3600,bucket/3600*3600,SUM(n),SUM(sum),MIN(min),MAX(max)
            FROM samples WHERE resolution=60 AND bucket<$cutoff AND bucket>=$expiry
            GROUP BY server,metric,bucket/3600
            ON CONFLICT DO UPDATE SET n=n+excluded.n,sum=sum+excluded.sum,min=min(min,excluded.min),max=max(max,excluded.max);
            DELETE FROM samples WHERE resolution=60 AND bucket<$cutoff;
            DELETE FROM samples WHERE resolution=3600 AND bucket<$expiry;
            DELETE FROM alerts WHERE stamp<$expiry;
            """, ("$cutoff", cutoff), ("$expiry", (stamp - 30 * 86400) / 3600 * 3600));
        foreach (var (resolution, limit) in new[] { (60, 150000), (3600, 80000) })
            Execute(db, tx, """
                DELETE FROM samples WHERE resolution=$r AND bucket <
                COALESCE((SELECT bucket FROM samples WHERE resolution=$r ORDER BY bucket DESC LIMIT 1 OFFSET $limit),-1);
                """, ("$r", resolution), ("$limit", limit));
        Execute(db, tx, "DELETE FROM alerts WHERE id < COALESCE((SELECT id FROM alerts ORDER BY id DESC LIMIT 1 OFFSET 3999),0)");
    }

    public Task<IReadOnlyList<HistoryPoint>> ReadAsync(Guid server, string metric, DateTimeOffset start,
        DateTimeOffset end, int interval) => RunAsync<IReadOnlyList<HistoryPoint>>(db =>
    {
        long from = start.ToUnixTimeSeconds();
        long to = end.ToUnixTimeSeconds();
        using var command = Prepare(db, null, """
            SELECT bucket/$interval*$interval,SUM(n),SUM(sum),MIN(min),MAX(max)
            FROM samples WHERE server=$server AND metric=$metric AND bucket<=$end AND bucket+resolution>$start
            GROUP BY bucket/$interval ORDER BY 1
            """, ("$interval", interval), ("$server", server.ToString("N")), ("$metric", metric), ("$start", from), ("$end", to));
        using var reader = command.ExecuteReader();
        var rows = new List<HistoryPoint>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4)));
        return rows;
    });

    public Task<IReadOnlyList<MonitoringAlert>> ReadAlertsAsync(Guid server) => RunAsync<IReadOnlyList<MonitoringAlert>>(db =>
    {
        using var command = Prepare(db, null, "SELECT stamp,code,message FROM alerts WHERE server=$server ORDER BY stamp DESC,id DESC LIMIT 100",
            ("$server", server.ToString("N")));
        using var reader = command.ExecuteReader();
        var rows = new List<MonitoringAlert>();
        while (reader.Read())
            rows.Add(new(DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0)), reader.GetString(1), reader.GetString(2)));
        return rows;
    });

    public Task<string> ExportAsync(Guid server, DateTimeOffset start, DateTimeOffset end) => RunAsync(db =>
    {
        using var command = Prepare(db, null, """
            SELECT metric,bucket,resolution,n,sum,min,max FROM samples
            WHERE server=$server AND bucket <= $end AND bucket+resolution > $start ORDER BY bucket,metric
            """, ("$server", server.ToString("N")), ("$start", start.ToUnixTimeSeconds()), ("$end", end.ToUnixTimeSeconds()));
        using var reader = command.ExecuteReader();
        var csv = new StringBuilder("time_utc,metric,resolution_seconds,count,min,max,average\r\n");
        while (reader.Read())
            csv.AppendFormat(CultureInfo.InvariantCulture, "{0:O},{1},{2},{3},{4:R},{5:R},{6:R}\r\n",
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1)), reader.GetString(0), reader.GetInt64(2),
                reader.GetInt64(3), reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(4) / reader.GetInt64(3));
        return csv.ToString();
    });

    private static void Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object Value)[] args)
    {
        using var command = Prepare(db, tx, sql, args);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Prepare(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object Value)[] args)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (key, value) in args)
            command.Parameters.AddWithValue(key, value);
        return command;
    }
}
