using System.Globalization;
using System.Text;

namespace PocketAdmin;

internal enum MonitoringSection { Background, Notifications, History }

internal sealed class MonitoringPage : ContentPage
{
    private readonly MonitoringViewModel model;
    private readonly DashboardViewModel dashboard;
    private readonly MonitoringPlot plot = new();
    private GraphicsView? chart;
    private readonly Label summary = TextLabel("");
    private readonly Label times = TextLabel("");
    private readonly Label alerts = TextLabel("");
    private readonly Label status = TextLabel("");
    private readonly List<Entry> fields = [];
    private Switch? background;
    private readonly MonitoringSection section;
    private long refreshVersion;

    internal MonitoringPage(DashboardViewModel dashboard, MonitoringSection section)
    {
        this.dashboard = dashboard;
        this.section = section;
        model = new(dashboard.MonitoringProfileId);
        Title = UiText.Get(section switch
        {
            MonitoringSection.Background => "Фоновый мониторинг",
            MonitoringSection.Notifications => "Уведомления",
            _ => "История и экспорт данных"
        });
        SafeAreaEdges = SafeAreaEdges.Container;
        BackgroundColor = Color.FromArgb("#0B1220");
        var body = new VerticalStackLayout { Padding = 20, Spacing = 12 };
        body.Children.Add(Button(UiText.Get("Назад"), () => Navigation.PopModalAsync()));
        body.Children.Add(Header(Title));
        body.Children.Add(TextLabel(dashboard.ProfileName));
        var options = model.Options;
        // Категория открывает только относящиеся к ней данные и настройки.
        switch (section)
        {
            case MonitoringSection.History:
                AddHistory(body);
                break;
            case MonitoringSection.Notifications:
                body.Children.Add(Header(UiText.Get("Предупреждения")));
                body.Children.Add(alerts);
                AddField(body, "CPU (%)", options.Cpu);
                AddField(body, "RAM (%)", options.Ram);
                AddField(body, UiText.Get("Заполнение диска (%)"), options.Disk);
                AddField(body, UiText.Get("Температура CPU (°C)"), options.Temperature);
                AddField(body, UiText.Get("Недоступность SSH (10–600 с)"), options.OutageSeconds);
                AddField(body, UiText.Get("Задержка порогов и служб (0–600 с)"), options.DelaySeconds);
                body.Children.Add(Button(UiText.Get("Сохранить настройки"), SaveAsync));
#if ANDROID
                body.Children.Add(Button(UiText.Get("Разрешить уведомления Android"), async () =>
                    status.Text = await AndroidMonitoringService.RequestNotificationsAsync()
                        ? UiText.Get("Уведомления разрешены.") : UiText.Get("Android не разрешил уведомления.")));
#endif
                break;
            case MonitoringSection.Background:
                AddField(body, UiText.Get("Интервал опроса (5–120 с)"), options.PollSeconds);
                background = new Switch { IsToggled = options.Background };
                body.Children.Add(new HorizontalStackLayout { Spacing = 10, Children = { TextLabel(UiText.Get("Разрешить опрос в фоне")), background } });
                body.Children.Add(Button(UiText.Get("Сохранить настройки"), SaveAsync));
#if ANDROID
                body.Children.Add(Button(UiText.Get("Запустить фоновый мониторинг"), StartBackgroundAsync));
                body.Children.Add(Button(UiText.Get("Остановить фоновый мониторинг"), () =>
                {
                    dashboard.ChangeMonitoringSettings(dashboard.MonitoringSettings with { Background = false });
                    if (background is not null) background.IsToggled = false;
                    status.Text = UiText.Get("Фоновый мониторинг остановлен.");
                    return Task.CompletedTask;
                }));
                body.Children.Add(TextLabel(UiText.Get("В фоне опрашиваются профили, для которых включён опрос и уже открыт SSH-сеанс. Запуск действует до остановки сервиса Android или приложения.")));
#endif
                break;
        }
        body.Children.Add(status);
        Content = new ScrollView { Content = body };
    }

    private void AddHistory(VerticalStackLayout body)
    {
        var metric = new Picker { Title = UiText.Get("Показатель"), TextColor = Colors.White, ItemsSource = MetricDefinition.All.Select(item => item.Name).ToArray(), SelectedIndex = 0 };
        var period = new Picker { Title = UiText.Get("Интервал"), TextColor = Colors.White, ItemsSource = MonitoringViewModel.Periods.ToArray(), SelectedIndex = 0 };
        metric.SelectedIndexChanged += async (_, _) =>
        {
            if (metric.SelectedIndex < 0) return;
            model.Metric = MetricDefinition.All[metric.SelectedIndex];
            await RefreshAsync();
        };
        period.SelectedIndexChanged += async (_, _) =>
        {
            if (period.SelectedIndex < 0) return;
            model.Period = period.SelectedIndex;
            await RefreshAsync();
        };
        chart = new GraphicsView { Drawable = plot, HeightRequest = 180, BackgroundColor = Color.FromArgb("#172638") };
        var buttons = new HorizontalStackLayout { Spacing = 8, Children = { Button(UiText.Get("Обновить"), RefreshAsync), Button(UiText.Get("Экспорт CSV"), ExportAsync) } };
        foreach (var view in new View[] { metric, period, chart, times, summary, buttons })
            body.Children.Add(view);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (section != MonitoringSection.Background) await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        long version = ++refreshVersion;
        var unit = model.Metric.Unit;
        try
        {
            if (section == MonitoringSection.Notifications)
            {
                var history = await model.AlertsAsync();
                if (version == refreshVersion)
                    alerts.Text = string.Join("\n", history.Select(alert =>
                        $"{alert.Time.ToLocalTime():dd.MM HH:mm:ss} · {UiText.Relabel(alert.Message)}")
                        .DefaultIfEmpty(UiText.Get("Предупреждений пока нет.")));
                return;
            }
            var frame = await model.LoadAsync();
            if (version != refreshVersion)
                return;
            plot.Frame = frame;
            chart?.Invalidate();
            times.Text = $"{frame.Start.ToLocalTime():dd.MM HH:mm}  —  {frame.End.ToLocalTime():dd.MM HH:mm}";
            var rows = frame.Points;
            summary.Text = rows.Count == 0 ? UiText.Get("За выбранный период нет измерений.")
                : UiText.Format("Мин. {0:0.##} {1}  ·  Макс. {2:0.##} {3}\nСреднее {4:0.##} {5} · измерений {6}", rows.Min(p => p.Minimum), unit, rows.Max(p => p.Maximum), unit, rows.Sum(p => p.Sum) / rows.Sum(p => p.Count), unit, rows.Sum(p => p.Count));
        }
        catch (Exception) when (version == refreshVersion) { (section == MonitoringSection.Notifications ? alerts : summary).Text = UiText.Get("Не удалось прочитать историю."); }
        catch (Exception) { /* Запрос уже заменён новым. */ }
    }

    private async Task ExportAsync()
    {
#if ANDROID
        try
        {
            if (Platform.CurrentActivity is not MainActivity activity ||
                await activity.ChooseTransferDocumentAsync("PocketAdmin-history.csv", "text/csv") is not { } document)
                return;
            string csv = await model.ExportAsync();
            AppSecurity.Demand();
            await using var output = activity.ContentResolver?.OpenOutputStream(document, "w") ?? throw new IOException();
            await using var writer = new StreamWriter(output, new UTF8Encoding(false));
            await writer.WriteAsync(csv);
            status.Text = UiText.Get("История экспортирована.");
        }
        catch (Exception) { status.Text = UiText.Get("Экспорт не завершён."); }
#else
        await Task.CompletedTask;
        status.Text = "Системное сохранение доступно на Android.";
#endif
    }

    private void AddField(VerticalStackLayout body, string title, double value)
    {
        var entry = new Entry { Text = value.ToString(CultureInfo.CurrentCulture), Keyboard = Keyboard.Numeric, TextColor = Colors.White };
        fields.Add(entry);
        body.Children.Add(TextLabel(title));
        body.Children.Add(entry);
    }

    private Task SaveAsync()
    {
        var values = fields.Select(entry => double.TryParse(entry.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
            || double.TryParse(entry.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value : double.NaN).ToArray();
        bool InRange(int index, double min, double max) => values[index] >= min && values[index] <= max;
        bool Integer(int index) => values[index] == Math.Truncate(values[index]);
        var options = model.Options;
        if (background is not null && InRange(0, 5, 120) && Integer(0))
            dashboard.ChangeMonitoringSettings(options with { PollSeconds = (int)values[0], Background = background.IsToggled });
        else if (background is null && InRange(0, 5, 100) && InRange(1, 5, 100)
            && InRange(2, 5, 100) && InRange(3, 5, 150) && InRange(4, 10, 600) && Integer(4)
            && InRange(5, 0, 600) && Integer(5))
            dashboard.ChangeMonitoringSettings(options with { Cpu = values[0], Ram = values[1], Disk = values[2],
                Temperature = values[3], OutageSeconds = (int)values[4], DelaySeconds = (int)values[5] });
        else
        {
            status.Text = UiText.Get(background is null
                ? "Проверьте значения. Пороги загрузки 5–100%, температуры 5–150 °C; интервалы целые."
                : "Интервал опроса должен быть целым числом от 5 до 120 секунд.");
            return Task.CompletedTask;
        }
        status.Text = UiText.Get("Настройки для сервера сохранены.");
        return Task.CompletedTask;
    }

#if ANDROID
    private async Task StartBackgroundAsync()
    {
        status.Text = !model.Options.Background ? UiText.Get("Сохраните разрешение опроса в фоне для этого профиля.")
            : !dashboard.Connected ? UiText.Get("Сначала откройте SSH-сеанс на вкладке «Обзор».")
            : await AndroidMonitoringService.StartAsync(stillAllowed: () => dashboard.WantsBackground && dashboard.Connected) ? UiText.Get("Запрошен запуск фонового мониторинга.")
            : UiText.Get("Android не разрешил запустить мониторинг. Проверьте разрешение уведомлений.");
    }
#endif

    private static Label Header(string text) => new() { Text = text, TextColor = Colors.White, FontSize = 20, FontAttributes = FontAttributes.Bold };
    private static Label TextLabel(string text) => new() { Text = text, TextColor = Color.FromArgb("#CBD7EA"), VerticalOptions = LayoutOptions.Center };
    private static Button Button(string text, Func<Task> action)
    {
        var button = new Button { Text = text };
        button.Clicked += async (_, _) =>
        {
            if (!AppSecurity.CanInteract) return;
            button.IsEnabled = false;
            try { await action(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }
}
