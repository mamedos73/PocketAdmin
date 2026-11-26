namespace PocketAdmin;

public partial class AppShell : Shell
{
	public AppShell()
	{
		InitializeComponent();
		// Обзор и настройки используют один сеанс SSH и общую модель представления.
		ViewModel = new DashboardViewModel(new SshService());
		OverviewTab.ContentTemplate = new DataTemplate(() => new MainPage(ViewModel));
		SettingsTab.ContentTemplate = new DataTemplate(() => new SettingsPage(ViewModel));
	}

	internal DashboardViewModel ViewModel { get; }
}
