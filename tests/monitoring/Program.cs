using PocketAdmin;

static void Check(bool result, string test)
{
    if (!result)
        throw new Exception(test);
    Console.WriteLine("PASS " + test);
}

if (args is ["--command"])
{
    Console.Write(UbuntuTelemetry.Command);
    return;
}

Check(MonitoringAlert.IsDuplicate(120, 100) && !MonitoringAlert.IsDuplicate(160, 100) &&
    !MonitoringAlert.IsDuplicate(100, 120), "notification cooldown and system clock adjustment");

const string fixture = """
    @stat
    cpu 100 0 20 190
    cpu0 15 0 40 90
    cpu17 10 0 95 100
    cpuX 3 0 0 0
    @memory
    MemTotal: 1000 kB
    MemAvailable: 250 kB
    SwapTotal: 300 kB
    SwapFree: 25 kB
    @load
    0.10 0.21 0.03 5/312 333
    @network
    eth0: 1024 1 0 0 0 0 0 0 512 1 0 0 0 0 0 0
    lo: 100 1 0 0 0 0 0 0 200 1 0 0 0 0 0 0
    invalid: 5
    @block
    nvme0n1 4 0 21 0 5 0 6 0
    @sensors
    coretemp	hwmon0/Core 0	43000
    nvme	hwmon1/NVMe	55000
    acpi	broken	999999
    @disks
    /dev/nvme0n1 ext4 1000 350 650 35% /
    @processcount
    312
    @topcpu
    10 81.2   512 my application
    @topram
    11  0.2 43210 postgres
    @ssh
    LoadState=loaded
    ActiveState=active
    @tailscale
    LoadState=loaded
    ActiveState=failed
    """;
var snapshot = UbuntuTelemetry.Parse(fixture);
var data = snapshot.Extended!;
Check(data.Cores.Count == 2 && data.Cores.ContainsKey("cpu17"), "logical cores and malformed labels");
Check(data.Load1 == .1 && data.Load5 == .21 && data.Load15 == .03, "load average");
Check(data.Swap == new MemoryUsage(300, 25) && snapshot.Memory?.AvailableKiB == 250, "RAM and Swap");
Check(data.Network.Count == 2 && data.Network["eth0"] == new TransferCounters(1024, 512), "network counters");
Check(data.Block["nvme0n1"] == new TransferCounters(21 * 512, 6 * 512) && snapshot.Disks.Single().Percent == 35, "disk counters and capacity");
Check(data.Sensors.Count == 2 && snapshot.Temperature == 43, "temperature validation and CPU sensor selection");
Check(data.ProcessCount == 312 && data.TopCpu.Single().Name == "my application" && data.TopRam.Single().RamKiB == 43210, "process count, names and RSS");
Check(snapshot.Services[1].State == "failed" && snapshot.Services[0].IsActive, "service state");
var missing = UbuntuTelemetry.Parse("@load\nNaN -1 Inf\n@memory\nSwapTotal: 3\nSwapFree: 4").Extended!;
Check(missing.Load1 is null && missing.Load5 is null && missing.Swap is null && missing.Sensors.Count == 0, "unavailable samples");
Check(TransferRate.Since(new(50, 10), new(30, 15), 2) == new TransferRate(10, null)
    && TransferRate.Since(new(1, 1), new(0, 0), 0) == new TransferRate(null, null), "rate and reset behavior");

var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
var alerts = new AlertService();
var options = MonitoringOptions.Default;
var metrics = new Dictionary<string, double> { ["cpu"] = 94 };
IReadOnlyList<MonitoringAlert> Evaluate(int seconds, bool connected = true, bool includeService = false) =>
    alerts.Evaluate(now.AddSeconds(seconds), connected, options, metrics, includeService ? snapshot.Services : []);
Check(Evaluate(0).Count == 0 && Evaluate(29).Count == 0 && Evaluate(30).Single().Code == "cpu", "threshold delay");
metrics["cpu"] = 88;
Check(Evaluate(40).Count == 0, "hysteresis retains condition");
metrics["cpu"] = 99;
Check(Evaluate(80).Count == 0, "deduplication");
metrics["cpu"] = 85;
Evaluate(81);
metrics["cpu"] = 98;
Evaluate(82);
Check(Evaluate(112).Single().Code == "cpu", "rearm after recovery");
Check(Evaluate(120, false).Count == 0 && Evaluate(179, false).Count == 0
    && Evaluate(180, false).Single().Code == "ssh-down" && Evaluate(240, false).Count == 0, "SSH outage delay and deduplication");
Check(Evaluate(241, true).Single().Code == "ssh-up", "SSH recovery");
Check(options.Background, "background monitoring defaults on for new profiles");
var migratedOff = System.Text.Json.JsonSerializer.Deserialize<MonitoringOptions>("{\"Background\":false,\"PollSeconds\":25}");
Check(migratedOff is { Background: false, PollSeconds: 25 }, "saved OFF and polling interval survive deserialization");
var confirmed = new AlertService();
Check(confirmed.ConfirmOutage(now, "offline") is { Code: "ssh-down", Message: "offline" },
    "confirmed loss alerts without waiting for telemetry threshold");
Check(confirmed.ConfirmOutage(now.AddSeconds(1), "duplicate") is null &&
    confirmed.Evaluate(now.AddMinutes(2), false, options, new Dictionary<string, double>(), []).Count == 0,
    "route and telemetry produce only one outage alert");
Check(confirmed.Evaluate(now.AddMinutes(3), true, options, new Dictionary<string, double>(), []).Single().Code == "ssh-up" &&
    confirmed.ConfirmOutage(now.AddMinutes(3), "second outage") is not null,
    "recovery re-arms confirmed outage immediately");
Check(Evaluate(242, includeService: true).Count == 0 && Evaluate(272, includeService: true).Single().Code == "tailscaled.service",
    "critical service alert");
alerts.Reset();
Evaluate(300);
metrics.Clear();
Evaluate(310);
metrics["cpu"] = 95;
Check(Evaluate(330).Count == 0 && Evaluate(360).Single().Code == "cpu", "missing metric interrupts delay");

string dir = Path.Combine(Path.GetTempPath(), "pocketadmin-monitor-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
try
{
    var store = new MonitoringHistory(Path.Combine(dir, "test.sqlite3"));
    var a = Guid.NewGuid();
    var b = Guid.NewGuid();
    var samples = new Dictionary<string, double> { ["cpu"] = 20, ["ram"] = double.NaN, ["ignored"] = 99 };
    await store.RecordAsync(a, now, samples, [new(now, "test", "test")]);
    await store.RecordAsync(a, now.AddSeconds(30), new Dictionary<string, double> { ["cpu"] = 30 }, []);
    await store.RecordAsync(a, now.AddMinutes(2), new Dictionary<string, double> { ["cpu"] = 70 }, []);
    await store.RecordAsync(b, now, new Dictionary<string, double> { ["cpu"] = 97 }, []);
    var rows = await store.ReadAsync(a, "cpu", now, now.AddHours(1), 60);
    Check(rows.Count == 2 && rows[0].Count == 2 && rows[0].Average == 25 && rows[1].Bucket - rows[0].Bucket == 120, "SQLite minute buckets and missing buckets");
    Check((await store.ReadAsync(b, "cpu", now, now.AddHours(1), 60)).Single().Average == 97
        && (await store.ReadAlertsAsync(a)).Count == 1 && (await store.ReadAlertsAsync(b)).Count == 0, "SQLite profile and alert isolation");
    await store.RecordAsync(a, now.AddDays(3), new Dictionary<string, double>(), []);
    var aggregate = (await store.ReadAsync(a, "cpu", now, now.AddHours(1), 3600)).Single();
    Check(aggregate.Count == 3 && aggregate.Minimum == 20 && aggregate.Maximum == 70
        && aggregate.Average == 40, "hourly compaction preserves weighted summary");
    var export = await store.ExportAsync(a, now, now.AddHours(1));
    Check(export.Contains(",cpu,3600,3,20,70,40") && !export.Contains(",ram,") && !export.Contains("ignored")
        && !export.Contains(a.ToString("N")) && !export.Contains(",97,"), "CSV isolation and numeric-only export");
    await store.RecordAsync(a, now.AddDays(32), new Dictionary<string, double>(), []);
    Check((await store.ReadAsync(a, "cpu", now, now.AddHours(1), 3600)).Count == 0
        && (await store.ReadAlertsAsync(a)).Count == 0, "retention");
}
finally { Directory.Delete(dir, true); }
