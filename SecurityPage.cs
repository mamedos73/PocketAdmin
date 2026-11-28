using System.Text;

namespace PocketAdmin;

internal sealed class SecurityPage : ContentPage
{
    private readonly SecurityViewModel model;
    private readonly Picker server = new() { Title = UiText.Get("Сервер") };
    private readonly Picker period = new() { Title = UiText.Get("Период") };
    private readonly Picker action = new() { Title = UiText.Get("Событие") };
    private readonly Picker delay = new() { Title = UiText.Get("Блокировать после сворачивания") };
    private readonly Switch enabled = new();
    private readonly Switch screenOff = new();
    private readonly Switch secureScreens = new();
    private readonly Switch disconnect = new();
    private readonly Label status = LabelFor("");
    private readonly Label records = LabelFor("");
    private IReadOnlyList<(Guid Id, string Name)> servers = [];
    private long generation;
    private bool ready;

    internal SecurityPage(SecurityViewModel model)
    {
        this.model = model;
        Title = UiText.Get("Безопасность");
        SafeAreaEdges = SafeAreaEdges.Container;
        BackgroundColor = Color.FromArgb("#0B1220");
        var content = new VerticalStackLayout { Padding = 20, Spacing = 12 };
        content.Children.Add(ButtonFor(UiText.Get("Назад"), () => Navigation.PopModalAsync()));
        content.Children.Add(Header(UiText.Get("Безопасность")));
        var defaults = AppSecurity.ReadOptions(false);
#if ANDROID
        if (Platform.CurrentActivity is MainActivity activity)
            defaults = activity.Security.Options;
#endif
        enabled.IsToggled = defaults.Enabled;
        delay.ItemsSource = new[] { UiText.Get("Сразу"), UiText.Get("30 секунд"), UiText.Get("1 минута"), UiText.Get("5 минут"), UiText.Get("15 минут") };
        delay.SelectedIndex = Math.Max(0, SecurityOptions.Delays.ToList().IndexOf(defaults.DelaySeconds));
        screenOff.IsToggled = defaults.LockOnScreenOff;
        secureScreens.IsToggled = defaults.SecureScreens;
        disconnect.IsToggled = defaults.Disconnect;

        foreach (var view in new View[] { Toggle(UiText.Get("Блокировка приложения"), enabled), delay,
            Toggle(UiText.Get("Блокировать при выключении экрана"), screenOff),
            Toggle(UiText.Get("Запретить снимки экрана"), secureScreens), Toggle(UiText.Get("Отключать соединения при блокировке"), disconnect),
            LabelFor(UiText.Get("При сохранённых соединениях фоновый опрос доступен только по ранее включённой политике мониторинга.")),
            ButtonFor(UiText.Get("Сохранить настройки защиты"), SaveAsync), ButtonFor(UiText.Get("Заблокировать приложение"), LockAsync),
            ButtonFor(UiText.Get("Экстренно отключить все соединения"), DisconnectAsync), status, Header(UiText.Get("Журнал действий")),
            LabelFor(UiText.Get("Локальный журнал хранится 30 дней, до 10 000 записей. Он может быть изменён при доступе к данным приложения.")),
            server, period, action,
            ButtonFor(UiText.Get("Обновить журнал"), ReloadAsync), ButtonFor(UiText.Get("Экспорт обезличенного журнала"), ExportAsync), records })
            content.Children.Add(view);

        period.ItemsSource = SecurityViewModel.Periods.ToArray();
        period.SelectedIndex = model.Period;
        action.ItemsSource = new[] { UiText.Get("Все события") }.Concat(SecurityViewModel.Actions.Select(SecurityViewModel.Caption)).ToArray();
        action.SelectedIndex = 0;
        foreach (var picker in new[] { server, period, action })
            picker.SelectedIndexChanged += async (_, _) => { if (ready) await ReloadAsync(); };
        Content = new ScrollView { Content = content };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            servers = await model.ServersAsync();
            ready = false;
            server.ItemsSource = new[] { UiText.Get("Все серверы и устройство"), UiText.Get("Только устройство") }.Concat(servers.Select(item => item.Name)).ToArray();
            server.SelectedIndex = 0;
            ready = true;
            await ReloadAsync();
        }
        catch (Exception) { records.Text = UiText.Get("Не удалось открыть журнал."); }
    }

    private async Task ReloadAsync()
    {
        long version = ++generation;
        model.Server = server.SelectedIndex >= 2 ? servers[server.SelectedIndex - 2].Id : null;
        model.LocalOnly = server.SelectedIndex == 1;
        model.Period = Math.Max(0, period.SelectedIndex);
        model.Action = action.SelectedIndex > 0 ? SecurityViewModel.Actions[action.SelectedIndex - 1] : null;
        try
        {
            var entries = await model.LoadAsync(100);
            if (version != generation) return;
            records.Text = string.Join("\n", entries.Select(entry =>
                $"{entry.Time.ToLocalTime():dd.MM HH:mm:ss} · {ServerName(entry.Server)} · {SecurityViewModel.Caption(entry.Action)} · {SecurityViewModel.Status(entry.Outcome)}")
                .DefaultIfEmpty(UiText.Get("За выбранный период записей нет.")));
            if (AuditRuntime.Unavailable) status.Text = UiText.Get("Недавняя запись журнала не была сохранена.");
        }
        catch (Exception) { if (version == generation) records.Text = UiText.Get("Не удалось прочитать журнал."); }
    }

    private string ServerName(Guid? id) => id is null ? UiText.Get("Устройство") :
        servers.FirstOrDefault(item => item.Id == id).Name ?? id.Value.ToString("N")[..8];

    private async Task SaveAsync()
    {
        if (!await AuditRuntime.AuthorizeAsync(null, AuditAction.PolicyChange, UiText.Get("Подтвердите изменение настроек защиты")))
        {
            status.Text = UiText.Get("Настройки не изменены. Требуется проверка устройства.");
            return;
        }
        var next = new SecurityOptions(enabled.IsToggled, SecurityOptions.Delays[Math.Max(0, delay.SelectedIndex)],
            screenOff.IsToggled, secureScreens.IsToggled, disconnect.IsToggled);
        AppSecurity.SaveOptions(next);
#if ANDROID
        if (Platform.CurrentActivity is MainActivity activity) activity.Security.SettingsChanged();
#endif
        await AuditRuntime.RecordAsync(null, AuditAction.PolicyChange, AuditOutcome.Success);
        status.Text = UiText.Get("Настройки сохранены.");
    }

    private Task LockAsync()
    {
#if ANDROID
        if (Platform.CurrentActivity is MainActivity { Security: { CanAuthenticate: true } security })
            security.LockNow();
        else
            status.Text = UiText.Get("На устройстве требуется системный код блокировки.");
#endif
        return Task.CompletedTask;
    }

    private async Task DisconnectAsync()
    {
        if (!await DisplayAlertAsync(UiText.Get("Закрыть все соединения?"), UiText.Get("Передачи и терминалы будут остановлены."), UiText.Get("Отключить"), UiText.Get("Отмена")))
            return;
        try
        {
            await AuditRuntime.TrackAsync(null, AuditAction.EmergencyDisconnect, AppSecurity.DisconnectAllAsync);
            status.Text = UiText.Get("Соединения закрыты.");
        }
        catch (Exception) { status.Text = UiText.Get("Закрытие всех соединений не подтверждено."); }
    }

    private async Task ExportAsync()
    {
#if ANDROID
        try
        {
            if (!await AppSecurity.ConfirmAsync(UiText.Get("Подтвердите экспорт журнала")) ||
                Platform.CurrentActivity is not MainActivity activity ||
                await activity.ChooseTransferDocumentAsync("PocketAdmin-audit.json", "application/json") is not { } document)
                return;
            string json = await model.ExportAsync();
            AppSecurity.Demand();
            await using var target = activity.ContentResolver?.OpenOutputStream(document, "w") ?? throw new IOException();
            await using var writer = new StreamWriter(target, new UTF8Encoding(false));
            await writer.WriteAsync(json);
            status.Text = UiText.Get("Журнал экспортирован.");
        }
        catch (Exception) { status.Text = UiText.Get("Экспорт не завершён."); }
#else
        await Task.CompletedTask;
#endif
    }

    private static Label LabelFor(string text) => new() { Text = text, TextColor = Color.FromArgb("#CBD7EA"), VerticalOptions = LayoutOptions.Center };
    private static Label Header(string text) => new() { Text = text, FontSize = 22, TextColor = Colors.White, FontAttributes = FontAttributes.Bold };
    private static View Toggle(string text, Switch control)
    {
        var row = new Grid { ColumnDefinitions = [new(GridLength.Star), new(GridLength.Auto)] };
        row.Add(LabelFor(text), 0, 0);
        row.Add(control, 1, 0);
        return row;
    }

    private static Button ButtonFor(string text, Func<Task> operation)
    {
        var button = new Button { Text = text };
        button.Clicked += async (_, _) =>
        {
            if (!AppSecurity.CanInteract) return;
            button.IsEnabled = false;
            try { await operation(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }
}
