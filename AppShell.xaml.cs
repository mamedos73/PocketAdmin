namespace PocketAdmin;

public partial class AppShell : Shell
{
    private readonly ConnectionManager<ServerWorkspace> connections;
    private ServerWorkspace? current;
    private bool foreground = true;
    private bool initialized;

    public AppShell()
    {
        InitializeComponent();
        MonitoringRuntime.BackgroundChanged += RefreshBackgroundMonitoring;
        var storage = new ServerProfileService(new MauiProfileStorage());
        connections = new ConnectionManager<ServerWorkspace>(profile => new ServerWorkspace(profile, storage));
        var servers = new ServersViewModel(storage, connections, BindWorkspace, () => foreground);
        ServersTab.ContentTemplate = new DataTemplate(() => new ServersPage(servers));
        servers.RestoreSelection();
        if (!initialized)
            BindWorkspace(null);
    }

    private void BindWorkspace(ServerWorkspace? workspace)
    {
        if (initialized && workspace == current)
            return;
        current?.Deactivate();
        current = workspace;
        workspace?.Activate();
        SetTab(OverviewTab, () => workspace is null ? Placeholder() : new MainPage(workspace.Dashboard));
        SetTab(FilesTab, () => workspace is null ? Placeholder() : new FilesPage(workspace.Files));
        SetTab(ServicesTab, () => workspace is null ? Placeholder() : new ServicesPage(workspace.Services));
#if ANDROID
        SetTab(TerminalTab, () => workspace is null ? Placeholder() : workspace.NewTerminal());
#else
        SetTab(TerminalTab, () => Placeholder("Терминал доступен на Android."));
#endif
        initialized = true;
    }

    private void SetTab(ShellContent tab, Func<Page> create)
    {
        // При запуске Shell поднимает вкладки лениво. После смены профиля заменяем их кэшированные страницы.
        if (!initialized)
        {
            tab.ContentTemplate = new DataTemplate(() => create());
            return;
        }
        tab.ContentTemplate = null;
        tab.Content = create();
    }

    private static ContentPage Placeholder(string text = "Выберите профиль на вкладке «Серверы».") => new()
    {
        SafeAreaEdges = SafeAreaEdges.Container,
        BackgroundColor = Color.FromArgb("#0C121C"),
        Content = new Label { Text = text, TextColor = Colors.White, Margin = 20, VerticalOptions = LayoutOptions.Center }
    };

    internal void SetForeground(bool value)
    {
        foreground = value;
        foreach (Guid id in connections.SessionIds)
            connections.Find(id)?.SetForeground(value);
    }

    private void RefreshBackgroundMonitoring() => SetForeground(foreground);

    internal async Task ShutdownAsync()
    {
        MonitoringRuntime.BackgroundChanged -= RefreshBackgroundMonitoring;
#if ANDROID
        AndroidMonitoringService.Stop();
#endif
        SetForeground(false);
        BindWorkspace(null);
        await Task.WhenAll(connections.SessionIds.Select(connections.CloseAsync));
    }
}
