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
            await DisplayAlertAsync(UiText.Get("Импорт ключа"), UiText.Get("Сохранение нового ключа заменит предыдущий ключ этого профиля и закроет его соединения."),
                UiText.Get("Выбрать файл"), UiText.Get("Отмена")))
            model.ImportKeyCommand.Execute(null);
    }

    private async void RemoveClicked(object? sender, EventArgs e)
    {
        if (model.RemoveKeyCommand.CanExecute(null) &&
            await DisplayAlertAsync(UiText.Get("Удалить ключ?"), UiText.Format("Сеансы сервера «{0}» будут закрыты.", model.ProfileName), UiText.Get("Удалить"), UiText.Get("Отмена")))
            model.RemoveKeyCommand.Execute(null);
    }

    protected override void OnDisappearing()
    {
        model.ImportPassphrase = "";
        base.OnDisappearing();
    }

    private async void CloseClicked(object? sender, EventArgs e) => await Navigation.PopModalAsync();
}
