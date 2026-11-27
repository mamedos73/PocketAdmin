namespace PocketAdmin;

public partial class MainPage : ContentPage
{
    public MainPage(DashboardViewModel viewModel)
    {
        InitializeComponent();
        // Страница получает данные и команды через привязки к модели представления.
        BindingContext = viewModel;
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
    private async void OpenMonitoring(object? sender, EventArgs args)
    {
        if (BindingContext is DashboardViewModel dashboard && Navigation.ModalStack.Count == 0)
            await Navigation.PushModalAsync(new MonitoringPage(dashboard));
    }
}
