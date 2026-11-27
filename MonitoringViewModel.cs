namespace PocketAdmin;

internal sealed class MonitoringViewModel(Guid server)
{
    internal static IReadOnlyList<string> Periods { get; } = [UiText.Get("1 час"), UiText.Get("6 часов"), UiText.Get("24 часа"), UiText.Get("7 дней"), UiText.Get("30 дней")];
    internal MonitoringOptions Options => MonitoringRuntime.Load(server);
    internal MetricDefinition Metric { get; set; } = MetricDefinition.All[0];
    internal int Period { get; set; }

    internal async Task<MonitorHistoryFrame> LoadAsync()
    {
        var (start, end, interval) = Range();
        var rows = await MonitoringRuntime.History.ReadAsync(server, Metric.Code, start, end, interval);
        return new(start, end, interval, rows);
    }

    internal Task<IReadOnlyList<MonitoringAlert>> AlertsAsync() => MonitoringRuntime.History.ReadAlertsAsync(server);

    internal Task<string> ExportAsync()
    {
        var (start, end, _) = Range();
        return MonitoringRuntime.History.ExportAsync(server, start, end);
    }

    private (DateTimeOffset Start, DateTimeOffset End, int Interval) Range()
    {
        var end = DateTimeOffset.UtcNow;
        int hours = new[] { 1, 6, 24, 168, 720 }[Period];
        int interval = new[] { 60, 300, 900, 3600, 14400 }[Period];
        return (end.AddHours(-hours), end, interval);
    }
}

internal sealed record MonitorHistoryFrame(DateTimeOffset Start, DateTimeOffset End, int Interval,
    IReadOnlyList<HistoryPoint> Points);

internal sealed class MonitoringPlot : IDrawable
{
    internal MonitorHistoryFrame? Frame { get; set; }

    public void Draw(ICanvas canvas, RectF rect)
    {
        if (Frame is not { Points.Count: > 0 } frame)
            return;
        var min = frame.Points.Min(point => point.Minimum);
        var max = frame.Points.Max(point => point.Maximum);
        var span = Math.Max(0.0001, max - min);
        double duration = (frame.End - frame.Start).TotalSeconds;
        canvas.StrokeColor = Color.FromArgb("#344359");
        for (int i = 0; i <= 4; i++)
        {
            float y = 8 + (rect.Height - 16) * i / 4;
            canvas.DrawLine(0, y, rect.Width, y);
        }

        canvas.StrokeColor = Color.FromArgb("#6EE7D2");
        canvas.FillColor = Color.FromArgb("#6EE7D2");
        canvas.StrokeSize = 2;
        (float X, float Y, long Time)? previous = null;
        foreach (var point in frame.Points)
        {
            float x = (float)(Math.Clamp((point.Bucket - frame.Start.ToUnixTimeSeconds()) / duration, 0, 1) * (rect.Width - 8)) + 4;
            float y = 8 + (float)((max - point.Average) / span * (rect.Height - 16));
            // Соединяем только соседние корзины, чтобы на графике были видны пропуски.
            if (previous is { } last && point.Bucket - last.Time == frame.Interval)
                canvas.DrawLine(last.X, last.Y, x, y);
            canvas.FillCircle(x, y, 2.5f);
            previous = (x, y, point.Bucket);
        }
    }
}
