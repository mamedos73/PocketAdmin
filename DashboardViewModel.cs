using System.ComponentModel;

namespace PocketAdmin;

public sealed record ServerMetric(string Name, string Value, string Detail, double Progress, Color Accent);
public sealed record ServerService(string Name, string Detail, bool IsActive);

public sealed partial class DashboardViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<ServerMetric> Metrics { get; } =
    [
        new("Процессор", "28%", "4 ядра", 0.28, Color.FromArgb("#6EE7D2")),
        new("Память", "4,8 ГБ", "из 8 ГБ", 0.60, Color.FromArgb("#91ADFF")),
        new("Диск", "42 ГБ", "из 120 ГБ", 0.35, Color.FromArgb("#F2BA7A"))
    ];

    public IReadOnlyList<ServerService> Services { get; } =
    [
        new("SSH", "openssh-server", true),
        new("Tailscale", "tailscaled", true),
        new("Nginx", "nginx", true),
        new("PostgreSQL", "postgresql", false)
    ];

}
