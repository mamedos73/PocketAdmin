using System.Text.Json;

namespace PocketAdmin;

internal static class MonitoringRuntime
{
    internal static MonitoringHistory History { get; } =
        new(Path.Combine(FileSystem.AppDataDirectory, "telemetry.sqlite3"));
    internal static event Action? BackgroundChanged;
    internal static bool BackgroundRunning { get; private set; }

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

    internal static void SetBackground(bool running)
    {
        if (BackgroundRunning == running)
            return;
        BackgroundRunning = running;
        BackgroundChanged?.Invoke();
    }

    internal static void Notify(IEnumerable<MonitoringAlert> alerts, Guid server)
    {
#if ANDROID
        foreach (var alert in alerts)
            AndroidMonitoringService.Notify(alert, server);
#endif
    }

    private static string Key(Guid id) => "monitoring-" + id.ToString("N");
}
