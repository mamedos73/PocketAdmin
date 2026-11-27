namespace PocketAdmin;

public partial class SettingsPage : ContentPage
{
    private readonly DashboardViewModel model;

    public SettingsPage(DashboardViewModel viewModel)
    {
        InitializeComponent();
        model = viewModel;
        BindingContext = model;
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

    private async void ImportClicked(object? sender, EventArgs e)
    {
        if (model.ImportKeyCommand.CanExecute(null) &&
            await DisplayAlertAsync("Импорт ключа", "Сохранение нового ключа заменит предыдущий ключ этого профиля и закроет его соединения.",
                "Выбрать файл", "Отмена"))
            model.ImportKeyCommand.Execute(null);
    }

    private async void RemoveClicked(object? sender, EventArgs e)
    {
        if (model.RemoveKeyCommand.CanExecute(null) &&
            await DisplayAlertAsync("Удалить ключ?", $"Сеансы сервера «{model.ProfileName}» будут закрыты.", "Удалить", "Отмена"))
            model.RemoveKeyCommand.Execute(null);
    }

    protected override void OnDisappearing()
    {
        model.ImportPassphrase = "";
        base.OnDisappearing();
    }

    private async void CloseClicked(object? sender, EventArgs e) => await Navigation.PopModalAsync();
}
