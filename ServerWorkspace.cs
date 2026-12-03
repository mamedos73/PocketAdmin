namespace PocketAdmin;

internal sealed class ServerWorkspace : IAsyncDisposable
{
    internal ServerWorkspace(ServerProfile profile, IServerProfileService storage)
    {
        Profile = profile;
        Ssh = new SshService();
        Dashboard = new DashboardViewModel(Ssh, profile, storage);
        Files = new FilesViewModel(new SftpService(), Dashboard);
        Services = new ServicesViewModel(new SystemdService(Ssh.OpenCommandSession, () => Ssh.IsConnected), profile.Name, profile.Id);
        Docker = new DockerViewModel(profile.Id, profile.Name, new DockerService(Ssh.OpenCommandSession));
        Dashboard.CloseFileSession = Files.DisconnectAsync;
        Dashboard.SuspendFileTransport = Files.SuspendTransportAsync;
        Dashboard.RestoreFileTransport = Files.RestoreTransportAsync;
    }

    internal ServerProfile Profile { get; }
    internal SshService Ssh { get; }
    internal DashboardViewModel Dashboard { get; }
    internal FilesViewModel Files { get; }
    internal ServicesViewModel Services { get; }
    internal DockerViewModel Docker { get; }
    private bool active;
    private bool foreground;
#if ANDROID
    private TerminalPage? terminal;
    internal Page NewTerminal() => terminal = new TerminalPage(new TerminalViewModel(Ssh), Profile.Name);
#endif

    internal void Deactivate()
    {
        active = false;
        Docker.SetAvailable(false);
        Dashboard.SetProfileActive(false);
        Files.SetProfileActive(false);
        Services.SetProfileActive(false);
        Services.SetVisible(false);
#if ANDROID
        // WebView и PTY относятся к своему профилю. При смене экрана закрываем только PTY.
        terminal?.Shutdown();
        terminal = null;
#endif
    }

    internal void Activate()
    {
        active = true;
        Docker.SetAvailable(foreground && AppSecurity.CanInteract);
        Dashboard.SetProfileActive(true);
        Files.SetProfileActive(true);
        Services.SetProfileActive(true);
    }

    internal void SetForeground(bool value)
    {
        foreground = value;
        Docker.SetAvailable(active && value && AppSecurity.CanInteract);
        Dashboard.SetForeground(value);
        Services.SetForeground(value);
    }

    internal void LockInterface()
    {
        Docker.SetAvailable(false);
        Dashboard.Passphrase = "";
        Dashboard.ImportPassphrase = "";
        Files.Cancel();
        Services.ReadOnly = true;
        Services.SetVisible(false);
#if ANDROID
        terminal?.CloseForLock();
#endif
    }

    public async ValueTask DisposeAsync()
    {
        Deactivate();
        SetForeground(false);
        try { await Files.RetireAsync(); }
        finally { await Dashboard.RetireAsync(); }
    }
}
