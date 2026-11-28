namespace PocketAdmin;

internal sealed class PreferencesPage(ServersViewModel servers, Func<ServerWorkspace?> workspace) : ContentPage
{
    private static readonly string[] Languages = ["system", "ru", "en"];

    protected override void OnAppearing()
    {
        base.OnAppearing();
        UiText.Changed += Refresh;
        Refresh();
    }

    protected override void OnDisappearing()
    {
        UiText.Changed -= Refresh;
        base.OnDisappearing();
    }

    private void Refresh()
    {
        Title = UiText.Get("Настройки");
        SafeAreaEdges = SafeAreaEdges.Container;
        var body = new VerticalStackLayout { Padding = 18, Spacing = 12, MaximumWidthRequest = 680 };
        body.Children.Add(new Label { Text = Title, Style = (Style)Application.Current!.Resources["DashboardTitle"] });
        var language = new Picker
        {
            ItemsSource = new[] { UiText.Get("Системный язык"), "Русский", "English" },
            SelectedIndex = Array.IndexOf(Languages, UiText.Selection)
        };
        SemanticProperties.SetDescription(language, UiText.Get("Язык интерфейса"));
        language.SelectedIndexChanged += (_, _) =>
        {
            if (!AppSecurity.CanInteract || language.SelectedIndex < 0) return;
            var choice = Languages[language.SelectedIndex];
            Preferences.Default.Set("interface-language", choice);
            UiText.Select(choice);
        };
        Add("Язык интерфейса", language);
        var size = new Picker
        {
            Title = UiText.Get("Размер текста терминала"),
            ItemsSource = new[] { UiText.Get("Обычный"), UiText.Get("Крупный") },
            SelectedIndex = TerminalAppearance.Large ? 1 : 0
        };
        size.SelectedIndexChanged += (_, _) =>
        {
            if (AppSecurity.CanInteract && size.SelectedIndex >= 0) TerminalAppearance.SetLarge(size.SelectedIndex == 1);
        };
        Add("Внешний вид", size);
        Add("Профили серверов", Link("Серверы", () => Open(new ServersPage(servers))));
        if (workspace() is { } selected)
        {
            Add("SSH и SFTP", Link("SSH-ключ", () => Open(new SettingsPage(selected.Dashboard))),
                Link("Тест SSH", () => Open(new SshTestPage(selected.Dashboard))),
                Link("Файлы", () => Shell.Current.GoToAsync("//files")));
            Add("Фоновый мониторинг", Link("Настройки мониторинга", () => Open(new MonitoringPage(selected.Dashboard, MonitoringSection.Background))));
            Add("Уведомления", Link("Предупреждения", () => Open(new MonitoringPage(selected.Dashboard, MonitoringSection.Notifications))));
            Add("История и экспорт данных", Link("История", () => Open(new MonitoringPage(selected.Dashboard, MonitoringSection.History))));
            Add("Диагностика", Link("Показать журнал подключения", () =>
                DisplayAlertAsync(UiText.Get("Диагностика"),
                    string.IsNullOrWhiteSpace(selected.Dashboard.ConnectionLog)
                        ? UiText.Get("Данные недоступны") : selected.Dashboard.ConnectionLog, UiText.Get("Закрыть"))));
        }
        else
            body.Children.Add(new Label { Text = UiText.Get("Сначала выберите профиль сервера.") });
#if ANDROID
        if (workspace() is null) Add("Уведомления", Link("Проверить разрешение уведомлений", async () =>
        {
            bool granted = await AndroidMonitoringService.RequestNotificationsAsync();
            if (AppSecurity.CanInteract)
                await DisplayAlertAsync(UiText.Get("Уведомления"),
                    UiText.Get(granted ? "Уведомления разрешены." : "Android не разрешил уведомления."), UiText.Get("Закрыть"));
        }));
#endif
        Add("Безопасность и биометрия", Link("Безопасность", () => Open(new SecurityPage(servers.Security()))));
        Add("О приложении", Link("О программе", () => Open(new AboutPage())));
        Content = new ScrollView { Content = body };

        void Add(string key, params View[] views)
        {
            var card = new VerticalStackLayout { Padding = 14, Spacing = 8 };
            card.Children.Add(new Label
            {
                Text = UiText.Get(key), Style = (Style)Application.Current!.Resources["DashboardHeading"]
            });
            foreach (var view in views) card.Children.Add(view);
            body.Children.Add(new Border
            {
                Style = (Style)Application.Current!.Resources["DashboardCard"], Content = card
            });
        }
    }

    private Task Open(Page page) => Navigation.PushModalAsync(page);

    private static Button Link(string label, Func<Task> action)
    {
        var button = new Button { Text = UiText.Get(label) };
        button.Clicked += async (_, _) =>
        {
            if (!AppSecurity.CanInteract || !button.IsEnabled) return;
            button.IsEnabled = false;
            try { await action(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }
}

internal static class TerminalAppearance
{
    internal static bool Large => Preferences.Default.Get("terminal-large-text", false);
    internal static event Action? Changed;

    internal static void SetLarge(bool large)
    {
        if (Large == large) return;
        Preferences.Default.Set("terminal-large-text", large);
        Changed?.Invoke();
    }
}
