namespace PocketAdmin;

public partial class AppShell : Shell
{
	public AppShell()
	{
		InitializeComponent();
		// Обзор и настройки используют один сеанс SSH и общую модель представления.
		var ssh = new SshService();
		ViewModel = new DashboardViewModel(ssh);
#if ANDROID
		TerminalTab.ContentTemplate = new DataTemplate(() =>
			terminal = new TerminalPage(new TerminalViewModel(ssh)));
#endif
		OverviewTab.ContentTemplate = new DataTemplate(() => new MainPage(ViewModel));
		SettingsTab.ContentTemplate = new DataTemplate(() => new SettingsPage(ViewModel));
	}

	internal DashboardViewModel ViewModel { get; }

#if ANDROID
	private TerminalPage? terminal;
#endif

	internal void ShutdownTerminal()
	{
#if ANDROID
		terminal?.Shutdown();
#endif
	}
}
