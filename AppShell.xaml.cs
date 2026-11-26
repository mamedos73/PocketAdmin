namespace PocketAdmin;

public partial class AppShell : Shell
{
	public AppShell()
	{
		InitializeComponent();
		// Обзор и настройки используют один сеанс SSH и общую модель представления.
		var viewModel = new DashboardViewModel(new SshService());
		OverviewTab.ContentTemplate = new DataTemplate(() => new MainPage(viewModel));
		SettingsTab.ContentTemplate = new DataTemplate(() => new SettingsPage(viewModel));
	}
}
