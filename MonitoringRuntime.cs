using System.Text.Json;

namespace PocketAdmin;

internal static class MonitoringRuntime
{
    internal static MonitoringHistory History { get; } =
        new(Path.Combine(FileSystem.AppDataDirectory, "telemetry.sqlite3"));
    internal static event Action? BackgroundChanged;
    internal static BackgroundRunPolicy RunPolicy { get; } = new();
    internal static bool BackgroundRunning { get; private set; }
    internal static bool BackgroundStarting { get; private set; }
    internal static string BackgroundStatus => UiText.Get(RunPolicy.Paused
        ? "Фоновый мониторинг временно остановлен." : backgroundStatus);
    private static string backgroundStatus = Preferences.Default.Get("monitor-last-stop", "Фоновый мониторинг выключен.");

    internal static void PreserveLegacyDefaults(IEnumerable<ServerProfile> profiles)
    {
        const string migration = "monitor-background-default-v19";
        if (Preferences.Default.Get(migration, false)) return;
        foreach (var profile in profiles)
            if (!Preferences.Default.ContainsKey(Key(profile.Id)))
                Save(profile.Id, MonitoringOptions.Default with { Background = false });
        Preferences.Default.Set(migration, true);
    }

    internal static MonitoringOptions Load(Guid id)
    {
        try
        {
            return JsonSerializer.Deserialize<MonitoringOptions>(Preferences.Default.Get(Key(id), "")) ?? MonitoringOptions.Default;
        }
        catch (JsonException) { return MonitoringOptions.Default; }
    }

    internal static void Save(Guid id, MonitoringOptions options) =>
        Preferences.Default.Set(Key(id), JsonSerializer.Serialize(options));

    internal static void StartPending()
    {
        BackgroundStarting = true;
        backgroundStatus = "Android запускает фоновую службу…";
        BackgroundChanged?.Invoke();
    }

    internal static void SetBackground(bool running, string? status = null)
    {
        BackgroundStarting = false;
        BackgroundRunning = running;
        backgroundStatus = status ?? (running ? "Фоновая служба Android работает." : "Фоновый мониторинг выключен.");
        if (!running) Preferences.Default.Set("monitor-last-stop", backgroundStatus);
        BackgroundChanged?.Invoke();
    }

    internal static void Notify(IEnumerable<MonitoringAlert> alerts, Guid server)
    {
#if ANDROID
        foreach (var alert in alerts)
        {
            string key = "monitor-alert-" + server.ToString("N") + "-" + alert.Code;
            long now = alert.Time.ToUnixTimeSeconds();
            long previous = Preferences.Default.Get(key, 0L);
            if (alert.Code is not ("ssh-down" or "ssh-up") && MonitoringAlert.IsDuplicate(now, previous)) continue;
            if (!AndroidMonitoringService.Notify(alert, server)) continue;
            Preferences.Default.Set(key, now);
            if (alert.Code is "ssh-down" or "ssh-up")
                Preferences.Default.Remove("monitor-alert-" + server.ToString("N") + "-" +
                    (alert.Code == "ssh-down" ? "ssh-up" : "ssh-down"));
        }
#endif
    }

    private static string Key(Guid id) => "monitoring-" + id.ToString("N");
}
