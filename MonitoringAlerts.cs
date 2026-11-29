namespace PocketAdmin;

public sealed record MonitoringOptions(int PollSeconds = 10, double Cpu = 90, double Ram = 90,
    double Disk = 85, double Temperature = 80, int OutageSeconds = 60, int DelaySeconds = 30,
    bool Background = true)
{
    public static readonly MonitoringOptions Default = new();
}

public sealed record MonitoringAlert(DateTimeOffset Time, string Code, string Message)
{
    internal const int NotificationCooldownSeconds = 60;

    internal static bool IsDuplicate(long eventTime, long previousNotification) =>
        previousNotification > 0 && eventTime >= previousNotification &&
        eventTime - previousNotification < NotificationCooldownSeconds;
}

public interface IAlertService
{
    IReadOnlyList<MonitoringAlert> Evaluate(DateTimeOffset now, bool connected, MonitoringOptions options,
        IReadOnlyDictionary<string, double> metrics, IReadOnlyList<MonitoredService> services);
    void Reset();
}

public sealed class AlertService : IAlertService
{
    private readonly Dictionary<string, Condition> conditions = new(StringComparer.Ordinal);
    private DateTimeOffset? disconnectedAt;
    private bool outage;

    public IReadOnlyList<MonitoringAlert> Evaluate(DateTimeOffset now, bool connected, MonitoringOptions options,
        IReadOnlyDictionary<string, double> metrics, IReadOnlyList<MonitoredService> services)
    {
        var alerts = new List<MonitoringAlert>();
        if (!connected)
        {
            disconnectedAt ??= now;
            foreach (var condition in conditions.Values)
                condition.Since = null;
            if (!outage && now - disconnectedAt.Value >= TimeSpan.FromSeconds(options.OutageSeconds))
            {
                outage = true;
                alerts.Add(new(now, "ssh-down", UiText.Get("SSH недоступен")));
            }
            return alerts;
        }

        disconnectedAt = null;
        if (outage)
        {
            outage = false;
            alerts.Add(new(now, "ssh-up", UiText.Get("SSH-соединение восстановлено")));
        }

        CheckMetric("cpu", options.Cpu, 5, UiText.Get("Высокая загрузка CPU"));
        CheckMetric("ram", options.Ram, 5, UiText.Get("Высокое использование RAM"));
        CheckMetric("disk", options.Disk, 5, UiText.Get("Высокое заполнение диска"));
        CheckMetric("temp", options.Temperature, 3, UiText.Get("Высокая температура CPU"));
        foreach (string unit in new[] { "ssh.service", "tailscaled.service" })
        {
            string? state = services.FirstOrDefault(service => service.Unit == unit)?.State;
            Check(unit, state is "inactive" or "failed", state == "active", state is "active" or "inactive" or "failed",
                unit == "ssh.service" ? UiText.Get("Служба SSH остановлена") : UiText.Get("Служба Tailscale остановлена"));
        }
        return alerts;

        void CheckMetric(string key, double threshold, double hysteresis, string label)
        {
            bool available = metrics.TryGetValue(key, out double value);
            Check(key, value >= threshold, value <= threshold - hysteresis, available, label);
        }

        void Check(string key, bool exceeded, bool cleared, bool available, string label)
        {
            if (!conditions.TryGetValue(key, out var condition))
                conditions[key] = condition = new();
            // Пропуск прерывает ожидание порога, сохраняя уже активное предупреждение.
            if (!available || !exceeded)
                condition.Since = null;
            if (!available)
                return;
            if (condition.Active)
            {
                if (cleared)
                    condition.Active = false;
                return;
            }
            if (!exceeded)
                return;
            condition.Since ??= now;
            if (now - condition.Since.Value >= TimeSpan.FromSeconds(options.DelaySeconds))
            {
                condition.Active = true;
                alerts.Add(new(now, key, label));
            }
        }
    }

    internal MonitoringAlert? ConfirmOutage(DateTimeOffset now, string message)
    {
        if (outage) return null;
        disconnectedAt ??= now;
        outage = true;
        return new(now, "ssh-down", message);
    }

    public void Reset()
    {
        conditions.Clear();
        disconnectedAt = null;
        outage = false;
    }

    private sealed class Condition
    {
        public DateTimeOffset? Since { get; set; }
        public bool Active { get; set; }
    }
}
