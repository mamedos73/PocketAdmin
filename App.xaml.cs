using Microsoft.Extensions.DependencyInjection;

namespace PocketAdmin;

public partial class App : Application
{
	public App()
	{
		UiText.Select(Preferences.Default.Get("interface-language", "system"));
		InitializeComponent();
		// Используем тёмную тему и для системных элементов приложения.
		UserAppTheme = AppTheme.Dark;
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		var shell = new AppShell();
		var window = new Window(shell);
		// После возврата из фона возобновляем опрос только при сохранённом сеансе.
		window.Stopped += (_, _) => shell.SetForeground(false);
		window.Resumed += (_, _) => shell.SetForeground(true);
		window.Destroying += (_, _) =>
		{
			_ = shell.ShutdownAsync();
		};
		return window;
	}
}
