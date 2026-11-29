namespace PocketAdmin;

public partial class AppShell : Shell
{
    private readonly ConnectionManager<ServerWorkspace> connections;
    private ServerWorkspace? current;
    private readonly ServersViewModel servers;
    private Task? emergency;
    private bool foreground = true;
    private bool initialized;
    private bool shuttingDown;

    public AppShell()
    {
        InitializeComponent();
        MonitoringRuntime.BackgroundChanged += RefreshBackgroundMonitoring;
        var storage = new ServerProfileService(new MauiProfileStorage());
        if (storage.StorageError is null) MonitoringRuntime.PreserveLegacyDefaults(storage.Profiles);
        MonitoringRuntime.ManualStop += DisableBackgroundPolling;
        connections = new ConnectionManager<ServerWorkspace>(profile => new ServerWorkspace(profile, storage));
        servers = new ServersViewModel(storage, connections, BindWorkspace, () => foreground);
        SettingsTab.ContentTemplate = new DataTemplate(() => new PreferencesPage(servers, () => current));
        UiText.Changed += RefreshLanguage;
        AppSecurity.Locked += LockWorkspaces;
        AppSecurity.Unlocked += ResumeAllowedMonitoring;
        AppSecurity.DisconnectRequested += CloseAllAsync;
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
        if (workspace is not null) workspace.Dashboard.BackgroundPreferenceChanged = StopUnusedBackgroundService;
        workspace?.Activate();
        SetTab(OverviewTab, () => workspace is null ? Placeholder() : new MainPage(workspace.Dashboard, () => new SecurityPage(servers.Security())));
        SetTab(FilesTab, () => workspace is null ? Placeholder() : new FilesPage(workspace.Files));
        SetTab(ServicesTab, () => workspace is null ? Placeholder() : new ServicesPage(workspace.Services));
#if ANDROID
        SetTab(TerminalTab, () => workspace is null ? Placeholder() : workspace.NewTerminal());
#else
        SetTab(TerminalTab, () => Placeholder(UiText.Get("Терминал доступен на Android.")));
#endif
        initialized = true;
    }

    private void RefreshLanguage()
    {
        OverviewTab.Title = UiText.Get("Обзор");
        TerminalTab.Title = UiText.Get("Терминал");
        FilesTab.Title = UiText.Get("Файлы");
        ServicesTab.Title = UiText.Get("Службы");
        SettingsTab.Title = UiText.Get("Настройки");
        // Терминал и рабочие пространства остаются прежними. Пересобираются только представления.
        var workspace = current;
        SetTab(OverviewTab, () => workspace is null ? Placeholder() : new MainPage(workspace.Dashboard, () => new SecurityPage(servers.Security())));
        SetTab(FilesTab, () => workspace is null ? Placeholder() : new FilesPage(workspace.Files));
        SetTab(ServicesTab, () => workspace is null ? Placeholder() : new ServicesPage(workspace.Services));
#if ANDROID
        AndroidMonitoringService.RefreshLanguage();
#endif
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

    private static ContentPage Placeholder(string? text = null) => new()
    {
        SafeAreaEdges = SafeAreaEdges.Container,
        BackgroundColor = Color.FromArgb("#0B1220"),
        Content = new Label { Text = text ?? UiText.Get("Выберите профиль на вкладке «Серверы»."), TextColor = Colors.White, Margin = 20, VerticalOptions = LayoutOptions.Center }
    };

    internal void SetForeground(bool value)
    {
        bool changed = foreground != value;
        foreground = value;
        foreach (Guid id in connections.SessionIds)
        {
            if (connections.Find(id) is not { } workspace) continue;
            if (changed && value) _ = workspace.Dashboard.StartAllowedBackgroundAsync();
            workspace.SetForeground(value && !AppSecurity.IsLocked);
            if (changed && workspace.Dashboard.Connected)
                workspace.Dashboard.RecordSessionClosure(value ? UiText.Get("Android: возврат приложения на экран.") :
                    UiText.Get("Android: приложение в фоне. SSH не закрывается при OnStop."));
        }
    }

    internal void NetworkRouteChanged()
    {
        foreach (Guid id in connections.SessionIds)
            connections.Find(id)?.Dashboard.WakeNetworkMonitor(routeChanged: true);
    }

    private void DisableBackgroundPolling()
    {
        foreach (Guid id in connections.SessionIds)
            if (connections.Find(id)?.Dashboard is { WantsBackground: true } dashboard)
                dashboard.ChangeMonitoringSettings(dashboard.MonitoringSettings with { Background = false });
    }

    private void StopUnusedBackgroundService()
    {
#if ANDROID
        if (!connections.SessionIds.Any(id => connections.Find(id)?.Dashboard.WantsBackground == true))
            AndroidMonitoringService.Stop();
#endif
    }

    private void ResumeAllowedMonitoring()
    {
        SetForeground(foreground);
        if (foreground)
            foreach (Guid id in connections.SessionIds)
                if (connections.Find(id) is { } workspace) _ = workspace.Dashboard.StartAllowedBackgroundAsync();
    }

    private void RefreshBackgroundMonitoring() => SetForeground(foreground);

    private void LockWorkspaces()
    {
        SetForeground(foreground);
        foreach (Guid id in connections.SessionIds)
            connections.Find(id)?.LockInterface();
    }

    private Task CloseAllAsync(string reason) => emergency ??= CloseAllCoreAsync(reason);

    private async Task CloseAllCoreAsync(string reason)
    {
        await Task.Yield();
#if ANDROID
        AndroidMonitoringService.Stop(reason);
#endif
        var ids = connections.SessionIds;
        foreach (var id in ids)
            if (connections.Find(id) is { } workspace && (workspace.Dashboard.Connected || workspace.Files.Connected))
                AppSecurity.RecordSessionClosure(id, reason);
        BindWorkspace(null);
        try { await Task.WhenAll(ids.Select(connections.CloseAsync)); }
        finally
        {
            emergency = null;
            if (!shuttingDown) servers.RestoreSelection();
        }
    }

    internal async Task ShutdownAsync()
    {
        shuttingDown = true;
        UiText.Changed -= RefreshLanguage;
        AppSecurity.Locked -= LockWorkspaces;
        AppSecurity.Unlocked -= ResumeAllowedMonitoring;
        AppSecurity.DisconnectRequested -= CloseAllAsync;
        MonitoringRuntime.BackgroundChanged -= RefreshBackgroundMonitoring;
        MonitoringRuntime.ManualStop -= DisableBackgroundPolling;
#if ANDROID
        AndroidMonitoringService.Stop(UiText.Get("Окно PocketAdmin закрыто. Фоновая служба остановлена."));
#endif
        SetForeground(false);
        foreach (var id in connections.SessionIds)
            if (connections.Find(id) is { } workspace && (workspace.Dashboard.Connected || workspace.Files.Connected))
                AppSecurity.RecordSessionClosure(id, UiText.Get("Android уничтожил окно PocketAdmin. Сеансы этого окна закрыты."));
        BindWorkspace(null);
        if (emergency is { } closing)
        {
            try { await closing; }
            catch (Exception) { /* Завершаем освобождение оставшихся сеансов. */ }
        }
        await Task.WhenAll(connections.SessionIds.Select(connections.CloseAsync));
    }
}
