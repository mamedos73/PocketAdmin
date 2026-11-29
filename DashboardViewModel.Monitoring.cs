using System.Diagnostics;

namespace PocketAdmin;

public sealed partial class DashboardViewModel
{
    private readonly AlertService alertService = new();
    private bool tracking;
    private ServerTelemetry? lastExtended;
    private long lastExtendedTime;
    private string extendedSummary = UiText.Get("Данные недоступны");
    private bool historyUnavailable;

    public string ExtendedSummary => extendedSummary;
    internal Guid MonitoringProfileId => profile.Id;
    private MonitoringOptions? cachedMonitoringSettings;
    internal MonitoringOptions MonitoringSettings => cachedMonitoringSettings ??= MonitoringRuntime.Load(profile.Id);

    internal bool WantsBackground => tracking && !retired && MonitoringRuntime.RunPolicy.Enabled;
    internal Action? MonitoringSessionClosed { get; set; }

    internal Task OnMonitoringSshAuthorizedAsync(bool userInitiated = false)
    {
        if (!tracking || retired || !Connected) return Task.CompletedTask;
        MonitoringRuntime.SetEnabled(true);
        return StartAllowedBackgroundAsync(userInitiated);
    }

    internal async Task StartAllowedBackgroundAsync(bool userInitiated = false)
    {
#if ANDROID
        if (MonitoringRuntime.RunPolicy.CanStart(tracking && !retired && Connected, AppSecurity.CanInteract))
            await AndroidMonitoringService.StartAsync(requestPermission: userInitiated, stillAllowed: () => WantsBackground && Connected);
#else
        await Task.CompletedTask;
#endif
    }

    internal void ChangeMonitoringSettings(MonitoringOptions options)
    {
        MonitoringRuntime.Save(profile.Id, options);
        cachedMonitoringSettings = options;
        SetForeground(isForeground);
        RequestRefresh();
    }

    private bool CanMonitor => AppSecurity.AllowsBackgroundTransport &&
        (isForeground || (MonitoringRuntime.BackgroundRunning && WantsBackground));

    private async Task StoreMonitoringAsync(ServerTelemetry? sample, bool connected)
    {
        var now = DateTimeOffset.UtcNow;
        var options = MonitoringSettings;
        var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
        void Add(string key, double? value)
        {
            if (value is double number && double.IsFinite(number))
                metrics.Add(key, number);
        }

        if (sample?.Extended is { } extended)
        {
            long clock = Stopwatch.GetTimestamp();
            var elapsed = lastExtendedTime == 0 ? 0 : Stopwatch.GetElapsedTime(lastExtendedTime, clock).TotalSeconds;
            bool sameBoot = lastExtended?.Uptime is { } previous && sample.Uptime is { } current && current >= previous;
            var prior = elapsed <= options.PollSeconds * 3 && sameBoot ? lastExtended?.Extended : null;
            lastExtended = sample;
            lastExtendedTime = clock;

            Add("cpu", prior is null ? null : cpuPercent);
            Add("ram", Percent(sample.Memory));
            Add("swap", Percent(extended.Swap));
            Add("disk", sample.Disks.Where(disk => !disk.IsTechnical && disk.Device.StartsWith("/dev/", StringComparison.Ordinal))
                .Select(disk => disk.Percent).Max());
            Add("temp", sample.Temperature);
            Add("load1", extended.Load1);
            Add("load5", extended.Load5);
            Add("load15", extended.Load15);
            Add("processes", extended.ProcessCount);

            var network = Rates(extended.Network, prior?.Network, elapsed);
            var block = Rates(extended.Block, prior?.Block, elapsed);
            var external = network.Where(pair => pair.Key != "lo").Select(pair => pair.Value).ToArray();
            Add("rx", Sum(external.Select(rate => rate.Read)));
            Add("tx", Sum(external.Select(rate => rate.Written)));
            Add("read", Sum(block.Values.Select(rate => rate.Read)));
            Add("write", Sum(block.Values.Select(rate => rate.Written)));

            var coreRows = extended.Cores.Select(pair =>
                $"{pair.Key}: {Format(prior?.Cores.TryGetValue(pair.Key, out var before) == true ? pair.Value.UsageSince(before) : null, "%")}");
            extendedSummary = string.Join("\n\n",
                UiText.Get("Load Average (1 / 5 / 15 мин) · ") + string.Join(" / ", new[] { extended.Load1, extended.Load5, extended.Load15 }.Select(value => Format(value, ""))),
                UiText.Get("Логические CPU\n") + Rows(coreRows),
                "Swap · " + (extended.Swap is { TotalKiB: 0 } ? UiText.Get("отключён") : extended.Swap is { } swap
                    ? UiText.Format("{0} из {1}", UbuntuTelemetry.FormatSize(swap.TotalKiB - swap.AvailableKiB), UbuntuTelemetry.FormatSize(swap.TotalKiB)) : UiText.Get("нет данных")),
                UiText.Get("Диски · чтение / запись\n") + RateRows(block),
                UiText.Get("Сеть · приём / передача\n") + RateRows(network),
                UiText.Get("Температурные датчики\n") + Rows(extended.Sensors.Select(sensor => $"{sensor.Name}: {Format(sensor.Degrees, "°C")}")),
                UiText.Get("Процессы · ") + (extended.ProcessCount?.ToString() ?? UiText.Get("нет данных")),
                UiText.Get("По CPU (среднее за время работы процесса)\n") + Rows(extended.TopCpu.Select(ProcessRow)),
                UiText.Get("По RAM (RSS)\n") + Rows(extended.TopRam.Select(ProcessRow)));
            Notify(nameof(ExtendedSummary));
        }
        else
        {
            lastExtended = null;
            lastExtendedTime = 0;
        }

        var alerts = alertService.Evaluate(now, connected, options, metrics, sample?.Services ?? []);
        if (alerts.Count > 0)
            MonitoringRuntime.Notify(alerts, profile.Id);
        if (metrics.Count == 0 && alerts.Count == 0)
            return;
        try
        {
            await MonitoringRuntime.History.RecordAsync(profile.Id, now, metrics, alerts);
            historyUnavailable = false;
        }
        catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            historyUnavailable = true;
        }
    }

    private static IReadOnlyDictionary<string, TransferRate> Rates(
        IReadOnlyDictionary<string, TransferCounters> current, IReadOnlyDictionary<string, TransferCounters>? previous, double elapsed) =>
        current.ToDictionary(pair => pair.Key, pair => previous?.TryGetValue(pair.Key, out var before) == true
            ? TransferRate.Since(pair.Value, before, elapsed) : new TransferRate(null, null));

    private static double? Sum(IEnumerable<double?> values)
    {
        var items = values.ToArray();
        return items.Length > 0 && items.All(item => item.HasValue) ? items.Sum() : null;
    }

    private static double? Percent(MemoryUsage? memory) => memory is { TotalKiB: > 0 }
        ? 100d * (memory.TotalKiB - memory.AvailableKiB) / memory.TotalKiB : null;
    private static string Format(double? value, string unit) => value is double number ? $"{number:0.##} {unit}".TrimEnd() : "—";
    private static string Rows(IEnumerable<string> rows) => string.Join("\n", rows.DefaultIfEmpty(UiText.Get("Нет данных")));
    private static string RateRows(IReadOnlyDictionary<string, TransferRate> rates) =>
        Rows(rates.Select(pair => $"{pair.Key}: {Format(pair.Value.Read, "Б/с")} / {Format(pair.Value.Written, "Б/с")}"));
    private static string ProcessRow(ProcessReading process) =>
        $"{process.Pid} · {process.Name} · {Format(process.Cpu, "%")} · {UbuntuTelemetry.FormatSize(process.RamKiB)}";
}
