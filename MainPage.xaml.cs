namespace PocketAdmin;

public partial class MainPage : ContentPage
{
    private readonly Func<Page> securityPage;
    private readonly DockerViewModel docker;
    private bool updatingBackground;
    private DashboardViewModel Model => (DashboardViewModel)BindingContext;

    internal MainPage(DashboardViewModel viewModel, DockerViewModel docker, Func<Page> securityPage)
    {
        this.securityPage = securityPage;
        this.docker = docker;
        updatingBackground = true;
        InitializeComponent();
        // Страница получает данные и команды через привязки к модели представления.
        BindingContext = viewModel;
        updatingBackground = false;
        UpdateBackground();
#if ANDROID
        Secret.HandlerChanged += (_, _) =>
        {
            if (Secret.Handler?.PlatformView is Android.Views.View view)
            {
                view.SaveEnabled = false;
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    view.ImportantForAutofill = Android.Views.ImportantForAutofill.No;
            }
        };
#endif
    }
    protected override void OnAppearing()
    {
        base.OnAppearing();
        MonitoringRuntime.BackgroundChanged += UpdateBackground;
        Model.PropertyChanged += OnDashboardChanged;
        UpdateBackground();
    }

    protected override void OnDisappearing()
    {
        MonitoringRuntime.BackgroundChanged -= UpdateBackground;
        Model.PropertyChanged -= OnDashboardChanged;
        base.OnDisappearing();
    }

    private void OnDashboardChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DashboardViewModel.ConnectionStatus)) UpdateBackground();
    }

    private void UpdateBackground()
    {
        updatingBackground = true;
        bool enabled = MonitoringRuntime.RunPolicy.Enabled;
        BackgroundToggle.IsToggled = enabled;
        BackgroundToggle.IsEnabled = true;
        BackgroundStatus.Text = enabled && MonitoringRuntime.BackgroundRunning
            ? UiText.Get("Работает · уведомление Android активно")
            : !enabled ? UiText.Get("Фоновый мониторинг выключен.")
            : Model.Connected ? MonitoringRuntime.BackgroundStatus : UiText.Get("Фоновый мониторинг запустится после подключения SSH.");
        updatingBackground = false;
    }

    private async void BackgroundToggled(object? sender, ToggledEventArgs args)
    {
        if (updatingBackground || !AppSecurity.CanInteract) return;
#if ANDROID
        BackgroundToggle.IsEnabled = false;
        try
        {
            MonitoringRuntime.SetEnabled(args.Value);
            if (args.Value) await Model.StartAllowedBackgroundAsync(userInitiated: true);
            else AndroidMonitoringService.Stop();
        }
        catch (Exception)
        {
            MonitoringRuntime.SetBackground(MonitoringRuntime.BackgroundRunning, UiText.Get("Не удалось изменить фоновый мониторинг."));
        }
        finally { UpdateBackground(); }
#endif
    }

    private async void OpenSettings(object? sender, EventArgs args)
    {
        if (AppSecurity.CanInteract) await Shell.Current.GoToAsync("//settings");
    }

    private async void OpenConnectionPolicy(object? sender, EventArgs args)
    {
        if (AppSecurity.CanInteract && Navigation.ModalStack.Count == 0)
            await Navigation.PushModalAsync(securityPage());
    }

    private async void OpenDocker(object? sender, EventArgs args)
    {
        if (docker.Available && AppSecurity.CanInteract && Navigation.ModalStack.Count == 0)
            await Navigation.PushModalAsync(new DockerPage(docker));
    }

    private async void OpenMonitoring(object? sender, EventArgs args)
    {
        if (BindingContext is DashboardViewModel dashboard && Navigation.ModalStack.Count == 0)
            await Navigation.PushModalAsync(new MonitoringPage(dashboard, MonitoringSection.History));
    }
}
