namespace PocketAdmin;

public partial class MainPage : ContentPage
{
    private readonly Func<Page> securityPage;
    private bool updatingBackground;
    private DashboardViewModel Model => (DashboardViewModel)BindingContext;

    internal MainPage(DashboardViewModel viewModel, Func<Page> securityPage)
    {
        this.securityPage = securityPage;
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
        if (args.PropertyName is nameof(DashboardViewModel.ConnectionStatus) or nameof(DashboardViewModel.MonitoringSettings)) UpdateBackground();
    }

    private void UpdateBackground()
    {
        updatingBackground = true;
        bool enabled = Model.MonitoringSettings.Background;
        BackgroundToggle.IsToggled = enabled;
        BackgroundToggle.IsEnabled = true;
        BackgroundStatus.Text = enabled && MonitoringRuntime.BackgroundRunning
            ? UiText.Get("Работает · уведомление Android активно")
            : !enabled ? UiText.Get("Фоновый мониторинг выключен.")
            : Model.Connected || MonitoringRuntime.RunPolicy.Paused ? MonitoringRuntime.BackgroundStatus : UiText.Get("Фоновый мониторинг запустится после подключения SSH.");
#if ANDROID
        BackgroundAction.IsVisible = enabled && (Model.Connected || MonitoringRuntime.BackgroundRunning);
        BackgroundAction.Text = UiText.Get(MonitoringRuntime.BackgroundRunning
            ? "Временно остановить" : "Запустить фоновый мониторинг");
        BackgroundAction.IsEnabled = !MonitoringRuntime.BackgroundStarting;
#endif
        updatingBackground = false;
    }

    private async void BackgroundActionClicked(object? sender, EventArgs args)
    {
#if ANDROID
        if (!AppSecurity.CanInteract) return;
        if (MonitoringRuntime.BackgroundRunning) AndroidMonitoringService.Pause();
        else await Model.StartAllowedBackgroundAsync(userInitiated: true, explicitResume: true);
        UpdateBackground();
#endif
    }

    private async void BackgroundToggled(object? sender, ToggledEventArgs args)
    {
        if (updatingBackground || !AppSecurity.CanInteract) return;
#if ANDROID
        BackgroundToggle.IsEnabled = false;
        try
        {
            Model.ChangeMonitoringSettings(Model.MonitoringSettings with { Background = args.Value });
            if (args.Value) await Model.StartAllowedBackgroundAsync(userInitiated: true, explicitResume: true);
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

    private async void OpenMonitoring(object? sender, EventArgs args)
    {
        if (BindingContext is DashboardViewModel dashboard && Navigation.ModalStack.Count == 0)
            await Navigation.PushModalAsync(new MonitoringPage(dashboard, MonitoringSection.History));
    }
}
