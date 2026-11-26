using Microsoft.Extensions.DependencyInjection;

namespace PocketAdmin;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
		// Используем тёмную тему и для системных элементов приложения.
		UserAppTheme = AppTheme.Dark;
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(new AppShell());
	}
}
