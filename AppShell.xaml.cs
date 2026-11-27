namespace PocketAdmin;

public partial class AppShell : Shell
{
    private readonly ConnectionManager<ServerWorkspace> connections;
    private ServerWorkspace? current;
    private bool foreground = true;

    public AppShell()
    {
        InitializeComponent();
        var storage = new ServerProfileService(new MauiProfileStorage());
        connections = new ConnectionManager<ServerWorkspace>(profile => new ServerWorkspace(profile, storage));
        var servers = new ServersViewModel(storage, connections, BindWorkspace, () => foreground);
        ServersTab.Content = new ServersPage(servers);
        BindWorkspace(null);
        servers.RestoreSelection();
    }

    private void BindWorkspace(ServerWorkspace? workspace)
    {
        if (workspace == current && OverviewTab.Content is not null)
            return;
        current?.Deactivate();
        current = workspace;
        OverviewTab.Content = workspace is null ? Placeholder() : new MainPage(workspace.Dashboard);
        FilesTab.Content = workspace is null ? Placeholder() : new FilesPage(workspace.Files);
        ServicesTab.Content = workspace is null ? Placeholder() : new ServicesPage(workspace.Services);
#if ANDROID
        TerminalTab.Content = workspace is null ? Placeholder() : workspace.NewTerminal();
#else
        TerminalTab.Content = Placeholder("Терминал доступен на Android.");
#endif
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

    internal async Task ShutdownAsync()
    {
        SetForeground(false);
        BindWorkspace(null);
        await Task.WhenAll(connections.SessionIds.Select(connections.CloseAsync));
    }
}
