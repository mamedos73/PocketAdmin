using System.Globalization;
using System.Text;

namespace PocketAdmin;

public partial class ServersPage : ContentPage
{
    private readonly ServersViewModel model;
    private bool menuOpen;

    internal ServersPage(ServersViewModel model)
    {
        InitializeComponent();
        this.model = model;
        BindingContext = model;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        model.Refresh();
    }

    private async void Selected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not CollectionView list || e.CurrentSelection.FirstOrDefault() is not ServerCard card)
            return;
        list.SelectedItem = null;
        await model.SelectAsync(card.Profile);
    }

    private async void CloseProfiles(object? sender, EventArgs args) => await Navigation.PopModalAsync();

    private async void AboutClicked(object? sender, EventArgs e)
    {
        if (AppSecurity.CanInteract && Navigation.ModalStack.Count == 0)
            await Navigation.PushModalAsync(new AboutPage());
    }

    private async void SecurityClicked(object? sender, EventArgs e)
    {
        if (AppSecurity.CanInteract && Navigation.ModalStack.Count == 0)
            await Navigation.PushModalAsync(new SecurityPage(model.Security()));
    }

    private async void AddClicked(object? sender, EventArgs e) =>
        await EditAsync(new ServerProfile(Guid.NewGuid(), "", "", 22, "", "", false));

    private async Task EditAsync(ServerProfile profile) =>
        await Navigation.PushModalAsync(new ProfileEditorPage(profile, model.SaveAsync,
            () => model.KeyInfoAsync(profile.Id), () => model.Status));

    private async void MenuClicked(object? sender, EventArgs e)
    {
        if (menuOpen || sender is not Button { BindingContext: ServerCard card })
            return;
        menuOpen = true;
        var profile = card.Profile;
        try
        {
            string? action = await DisplayActionSheetAsync(profile.Name, UiText.Get("Закрыть"), null,
                UiText.Get("Выбрать"), UiText.Get("Редактировать"), UiText.Get("Дублировать"), UiText.Get("SSH-ключ"), UiText.Get("Проверить доступность"),
                UiText.Get("Проверить отпечаток"), UiText.Get("Тест SSH"), UiText.Get("Закрыть сеанс"), UiText.Get("Удалить профиль"));
            switch (UiText.MatchAction(action, "Выбрать", "Редактировать", "Дублировать", "SSH-ключ", "Проверить доступность", "Проверить отпечаток", "Тест SSH", "Закрыть сеанс", "Удалить профиль"))
            {
                case "Выбрать": await model.SelectAsync(profile); break;
                case "Редактировать": await EditAsync(profile); break;
                case "Дублировать": await model.DuplicateAsync(profile); break;
                case "SSH-ключ":
                    await model.ShowSessionAsync(profile, workspace => Navigation.PushModalAsync(new SettingsPage(workspace.Dashboard)));
                    break;
                case "Проверить доступность": await model.ProbeAsync(profile); break;
                case "Проверить отпечаток":
                    await model.VerifyAsync(profile, observed => DisplayAlertAsync(UiText.Get("Проверка отпечатка Ed25519"),
                        UiText.Format("{0}\nПолучен: {1}\nСохранён: {2}\n", profile.Address, observed, (profile.Fingerprint.Length == 0 ? "—" : profile.Fingerprint)) +
                        UiText.Get("Подтвердите только после сверки по независимому доверенному каналу."),
                        UiText.Get("Доверять"), UiText.Get("Отмена")));
                    break;
                case "Тест SSH":
                    await model.ShowSessionAsync(profile, workspace => Navigation.PushModalAsync(new SshTestPage(workspace.Dashboard)));
                    break;
                case "Закрыть сеанс":
                    if (await DisplayAlertAsync(UiText.Get("Закрыть сеанс?"), UiText.Format("Подключения и передачи «{0}» завершатся.", profile.Name), UiText.Get("Закрыть"), UiText.Get("Отмена")))
                        await model.CloseAsync(profile.Id);
                    break;
                case "Удалить профиль":
                    if (await DisplayAlertAsync(UiText.Get("Удалить профиль?"), UiText.Format("«{0}»: сеансы будут закрыты, ключ профиля удалён.", profile.Name),
                        UiText.Get("Удалить"), UiText.Get("Отмена")))
                        await model.RemoveAsync(profile.Id);
                    break;
            }
        }
        finally { menuOpen = false; }
    }

    private async void ImportClicked(object? sender, EventArgs e) => await model.ImportAsync(async () =>
    {
#if ANDROID
        if (Platform.CurrentActivity is not MainActivity activity ||
            await activity.ChooseTransferDocumentAsync(null) is not { } uri)
            return null;
        await using var stream = activity.ContentResolver?.OpenInputStream(uri) ?? throw new IOException();
#else
        var file = await FilePicker.Default.PickAsync();
        if (file is null) return null;
        await using var stream = await file.OpenReadAsync();
#endif
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        var buffer = new char[ServerProfileService.MaximumJsonLength + 1];
        int length = await reader.ReadBlockAsync(buffer.AsMemory());
        if (length > ServerProfileService.MaximumJsonLength)
            throw new SshUserException(UiText.Get("JSON превышает допустимый размер."));
        return new string(buffer, 0, length);
    });

    private async void ExportClicked(object? sender, EventArgs e) => await model.ExportAsync(async json =>
    {
#if ANDROID
        if (Platform.CurrentActivity is not MainActivity activity ||
            await activity.ChooseTransferDocumentAsync("PocketAdmin-servers.json", "application/json") is not { } uri)
            return false;
        await using var stream = activity.ContentResolver?.OpenOutputStream(uri, "w") ?? throw new IOException();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(json));
        return true;
#else
        await Task.Yield();
        throw new SshUserException("Системный экспорт доступен на Android.");
#endif
    });
}

internal sealed class ProfileEditorPage : ContentPage
{
    private PrivateKeyImport? draftKey;
    private readonly Func<Task<(bool Present, string Fingerprint)>> keyInfo;
    private readonly Label keyStatus = new() { TextColor = Color.FromArgb("#B1BDD0") };
    private bool closed;
    private bool busy;

    internal ProfileEditorPage(ServerProfile profile, Func<ServerProfile, PrivateKeyImport?, Task<bool>> save,
        Func<Task<(bool Present, string Fingerprint)>> keyInfo, Func<string> error)
    {
        SafeAreaEdges = SafeAreaEdges.All;
        BackgroundColor = Color.FromArgb("#0C121C");
        Entry Field(string label, string value, Keyboard? keyboard = null) => new()
        {
            Placeholder = label, Text = value, Keyboard = keyboard ?? Keyboard.Default,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false
        };
        var name = Field(UiText.Get("Название"), profile.Name);
        var host = Field(UiText.Get("IPv4, IPv6 или DNS-имя"), profile.Host);
        var port = Field(UiText.Get("SSH-порт"), profile.Port.ToString(CultureInfo.InvariantCulture), Keyboard.Numeric);
        var user = Field(UiText.Get("Пользователь SSH"), profile.User);
        var fingerprint = Field(UiText.Get("Отпечаток Ed25519 (SHA256:…)"), profile.Fingerprint);
        this.keyInfo = keyInfo;
        var phrase = Field(UiText.Get("Парольная фраза, если есть"), "");
        phrase.IsPassword = true;
#if ANDROID
        phrase.HandlerChanged += (_, _) =>
        {
            if (phrase.Handler?.PlatformView is Android.Views.View view)
            {
                view.SaveEnabled = false;
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    view.ImportantForAutofill = Android.Views.ImportantForAutofill.No;
            }
        };
#endif
        var import = new Button { Text = UiText.Get("Импортировать приватный ключ") };
        var submit = new Button { Text = UiText.Get("Сохранить") };
        var cancel = new Button { Text = UiText.Get("Отмена") };
        var status = new Label { TextColor = Color.FromArgb("#F2BA7A") };
        void SetBusy(bool value)
        {
            busy = value;
            import.IsEnabled = submit.IsEnabled = cancel.IsEnabled = !value;
        }
        cancel.Clicked += async (_, _) => await CloseAsync();
        import.Clicked += async (_, _) =>
        {
            if (busy || !AppSecurity.CanInteract) return;
            string secret = phrase.Text ?? "";
            phrase.Text = "";
            SetBusy(true);
            try
            {
                await using var input = await DashboardViewModel.OpenPrivateKeyAsync();
                if (input is null) return;
                var picked = await PrivateKeyImport.ReadAsync(input, secret);
                if (closed || !AppSecurity.CanInteract)
                {
                    picked.Dispose();
                    return;
                }
                draftKey?.Dispose();
                draftKey = picked;
                keyStatus.Text = UiText.Get("Ключ выбран для сохранения.") + "\n" + picked.Fingerprint;
                status.Text = "";
            }
            catch (SshUserException problem) { status.Text = problem.Message; }
            catch (Exception) { status.Text = UiText.Get("Не удалось прочитать файл приватного ключа."); }
            finally { SetBusy(false); }
        };
        submit.Clicked += async (_, _) =>
        {
            if (busy || !AppSecurity.CanInteract) return;
            phrase.Text = "";
            SetBusy(true);
            try
            {
                int.TryParse(port.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int number);
                bool saved = await save(profile with
                {
                    Name = name.Text ?? "", Host = host.Text ?? "", Port = number,
                    User = user.Text ?? "", Fingerprint = fingerprint.Text ?? ""
                }, draftKey);
                if (saved)
                    await CloseAsync();
                else
                    status.Text = error();
            }
            finally { SetBusy(false); }
        };
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 16, Spacing = 8, Children =
                {
                    new Label { Text = UiText.Get("Профиль сервера"), TextColor = Colors.White, FontSize = 20 },
                    name, host, port, user, fingerprint, phrase, import, keyStatus,
                    new Label { Text = UiText.Get("Изменение профиля закрывает его открытые подключения. После смены адреса или порта подтвердите отпечаток заново."), TextColor = Color.FromArgb("#B1BDD0") },
                    status, submit, cancel
                }
            }
        };
    }
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (draftKey is not null) return;
        try
        {
            var (present, fingerprint) = await keyInfo();
            if (closed || draftKey is not null || !AppSecurity.CanInteract) return;
            keyStatus.Text = present
                ? UiText.Get("Приватный ключ импортирован.") + (fingerprint.Length == 0 ? "" : "\n" + fingerprint)
                : UiText.Get("Приватный ключ не импортирован.");
        }
        catch (Exception) { keyStatus.Text = UiText.Get("Не удалось проверить наличие ключа."); }
    }

    protected override bool OnBackButtonPressed()
    {
        if (!busy) _ = CloseAsync();
        return true;
    }

    private Task CloseAsync()
    {
        closed = true;
        draftKey?.Dispose();
        draftKey = null;
        return Navigation.PopModalAsync();
    }

    protected override void OnDisappearing()
    {
        if (!Navigation.ModalStack.Contains(this))
        {
            closed = true;
            draftKey?.Dispose();
            draftKey = null;
        }
        base.OnDisappearing();
    }
}

internal sealed class SshTestPage : ContentPage
{
    internal SshTestPage(DashboardViewModel dashboard)
    {
        SafeAreaEdges = SafeAreaEdges.All;
        BackgroundColor = Color.FromArgb("#0C121C");
        BindingContext = dashboard;
        var phrase = new Entry { Placeholder = UiText.Get("Парольная фраза, если есть"), IsPassword = true, IsTextPredictionEnabled = false };
#if ANDROID
        phrase.HandlerChanged += (_, _) =>
        {
            if (phrase.Handler?.PlatformView is Android.Views.View view)
            {
                view.SaveEnabled = false;
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    view.ImportantForAutofill = Android.Views.ImportantForAutofill.No;
            }
        };
#endif
        var run = new Button { Text = UiText.Get("Выполнить тест SSH") };
        var close = new Button { Text = UiText.Get("Закрыть") };
        var result = new Label { TextColor = Colors.White };
        var log = new Label { TextColor = Color.FromArgb("#B1BDD0") };
        result.SetBinding(Label.TextProperty, nameof(DashboardViewModel.ConnectionStatus));
        log.SetBinding(Label.TextProperty, nameof(DashboardViewModel.ConnectionLog));
        run.Clicked += async (_, _) =>
        {
            string? secret = phrase.Text;
            phrase.Text = "";
            phrase.Unfocus();
            run.IsEnabled = false;
            try { await dashboard.TestSshAsync(secret); }
            finally { run.IsEnabled = true; }
        };
        close.Clicked += async (_, _) =>
        {
            phrase.Text = "";
            await Navigation.PopModalAsync();
        };
        Content = new ScrollView
        {
            Content = new VerticalStackLayout { Padding = 16, Spacing = 8, Children =
            {
                new Label { Text = dashboard.ProfileName, TextColor = Colors.White, FontSize = 20 },
                phrase, run, result, log, close
            } }
        };
    }
}
