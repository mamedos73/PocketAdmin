namespace PocketAdmin;

public partial class FilesPage : ContentPage
{
    private readonly FilesViewModel model;
    private bool dialogOpen;

    internal FilesPage(FilesViewModel model)
    {
        InitializeComponent();
        this.model = model;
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

    protected override void OnDisappearing()
    {
        // Передача использует свой профиль. Ввод пароля при уходе со страницы очищаем.
        Secret.Text = "";
        base.OnDisappearing();
    }

    private async void ConnectionClicked(object? sender, EventArgs e)
    {
        string? phrase = Secret.Text;
        Secret.Text = "";
        Secret.Unfocus();
        await model.ToggleConnectionAsync(phrase);
    }

    private async void UpClicked(object? sender, EventArgs e) => await model.NavigateAsync(RemotePath.Parent(model.Path));
    private async void RefreshClicked(object? sender, EventArgs e) => await model.RefreshAsync();
    private void CancelClicked(object? sender, EventArgs e) => model.Cancel();

    private async void PathClicked(object? sender, EventArgs e)
    {
        string? path = await DisplayPromptAsync(UiText.Get("Открыть каталог"), UiText.Get("Абсолютный или относительный путь"),
            UiText.Get("Открыть"), UiText.Get("Отмена"), initialValue: model.Path);
        if (!string.IsNullOrWhiteSpace(path))
        {
            try { await model.NavigateAsync(RemotePath.Resolve(model.Path, path)); }
            catch (SshUserException error) { model.SetStatus(error.Message); }
        }
    }

    private async void CreateClicked(object? sender, EventArgs e)
    {
        string? name = await DisplayPromptAsync(UiText.Get("Новый каталог"), UiText.Get("Имя каталога"), UiText.Get("Создать"), UiText.Get("Отмена"));
        if (name is not null)
            await model.CreateAsync(name);
    }

    private async void EntrySelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not CollectionView view || e.CurrentSelection.FirstOrDefault() is not RemoteEntry entry)
            return;
        view.SelectedItem = null;
        if (!model.CanBrowse)
            return;
        if (entry.Directory)
            await model.NavigateAsync(entry.Path);
        else
            await ShowMenuAsync(entry);
    }

    private async void EntryMenuClicked(object? sender, EventArgs e)
    {
        if (sender is Button { BindingContext: RemoteEntry entry } && model.CanBrowse)
            await ShowMenuAsync(entry);
    }

    private async Task ShowMenuAsync(RemoteEntry entry)
    {
        if (dialogOpen)
            return;
        dialogOpen = true;
        try
        {
            if (!entry.Regular && !entry.Directory)
            {
                await DisplayAlertAsync(entry.Name, entry.Kind == SftpEntryKind.Link
                    ? UiText.Get("Символическая ссылка. Операции по ссылке недоступны.")
                    : UiText.Get("Специальный файл Linux. Операции с ним недоступны."), UiText.Get("Закрыть"));
                return;
            }

            string[] options = entry.Regular
                ? [UiText.Get("Скачать"), UiText.Get("Просмотреть"), UiText.Get("Редактировать"), UiText.Get("Переименовать / переместить")]
                : [UiText.Get("Открыть каталог"), UiText.Get("Переименовать / переместить")];
            string? action = await DisplayActionSheetAsync(entry.Name, UiText.Get("Закрыть"), UiText.Get("Удалить"), options);
            switch (UiText.MatchAction(action, "Открыть каталог", "Скачать", "Просмотреть", "Редактировать", "Переименовать / переместить", "Удалить"))
            {
                case "Открыть каталог":
                    await model.NavigateAsync(entry.Path);
                    break;
                case "Скачать":
                    await DownloadAsync(entry);
                    break;
                case "Просмотреть":
                case "Редактировать":
                    var document = await model.GetTextAsync(entry);
                    if (document is not null)
                        await Navigation.PushModalAsync(new TextEditorPage(model, document, action == UiText.Get("Редактировать")));
                    break;
                case "Переименовать / переместить":
                    string? target = await DisplayPromptAsync(UiText.Get("Переименовать или переместить"),
                        UiText.Get("Введите новое имя или полный путь вместе с именем."), UiText.Get("Применить"), UiText.Get("Отмена"),
                        initialValue: entry.Path);
                    if (!string.IsNullOrWhiteSpace(target))
                        await model.MoveAsync(entry, target);
                    break;
                case "Удалить":
                    string message = entry.Directory
                        ? UiText.Format("Удалить пустой каталог «{0}»?", entry.Path)
                        : UiText.Format("Удалить файл «{0}»?", entry.Path);
                    if (await DisplayAlertAsync(UiText.Get("Подтвердите удаление"), message, UiText.Get("Удалить"), UiText.Get("Отмена")))
                        await model.DeleteAsync(entry);
                    break;
            }
        }
        finally { dialogOpen = false; }
    }

    private async void UploadClicked(object? sender, EventArgs e)
    {
#if ANDROID
        if (dialogOpen || !model.CanBrowse)
            return;
        dialogOpen = true;
        try
        {
            if (Platform.CurrentActivity is not MainActivity activity ||
                await activity.ChooseTransferDocumentAsync(null) is not { } document)
                return;

            var resolver = activity.ContentResolver ?? throw new IOException();
            string? name = null;
            long? size = null;
            using (var cursor = resolver.Query(document, ["_display_name", "_size"], null, null, null))
            {
                if (cursor?.MoveToFirst() == true)
                {
                    int nameIndex = cursor.GetColumnIndex("_display_name");
                    int sizeIndex = cursor.GetColumnIndex("_size");
                    if (nameIndex >= 0)
                        name = cursor.GetString(nameIndex);
                    if (sizeIndex >= 0 && !cursor.IsNull(sizeIndex) && cursor.GetLong(sizeIndex) >= 0)
                        size = cursor.GetLong(sizeIndex);
                }
            }
            if (string.IsNullOrEmpty(name))
                name = await DisplayPromptAsync(UiText.Get("Загрузка файла"), UiText.Get("Введите имя для сохранения на Ubuntu."),
                    UiText.Get("Продолжить"), UiText.Get("Отмена"));
            if (string.IsNullOrEmpty(name))
                return;

            await using var input = resolver.OpenInputStream(document) ?? throw new IOException();
            await model.UploadAsync(name, input, size, existing => DisplayAlertAsync(UiText.Get("Подтвердите перезапись"),
                UiText.Format("Заменить файл «{0}»?", existing.Path), UiText.Get("Перезаписать"), UiText.Get("Отмена")));
        }
        catch (Exception) { model.SetStatus(UiText.Get("Не удалось открыть выбранный файл Android.")); }
        finally { dialogOpen = false; }
#else
        await Task.CompletedTask;
#endif
    }

    private async Task DownloadAsync(RemoteEntry entry)
    {
#if ANDROID
        Android.Net.Uri? document = null;
        Android.Content.ContentResolver? resolver = null;
        bool finished = false;
        try
        {
            if (Platform.CurrentActivity is not MainActivity activity ||
                await activity.ChooseTransferDocumentAsync(entry.Name) is not { } selected)
                return;
            document = selected;
            resolver = activity.ContentResolver ?? throw new IOException();
            bool transferred;
            await using (var output = resolver.OpenOutputStream(document, "w") ?? throw new IOException())
                transferred = await model.DownloadAsync(entry, output);
            finished = transferred;
        }
        catch (Exception) { model.SetStatus(UiText.Get("Не удалось записать файл в выбранное место на Android.")); }
        finally
        {
            // ACTION_CREATE_DOCUMENT создаёт отдельный документ. Удаляем только этот неполный результат.
            if (!finished && document is not null && resolver is not null)
            {
                try
                {
                    if (!Android.Provider.DocumentsContract.DeleteDocument(resolver, document))
                        model.SetStatus(model.Status + UiText.Get(" В выбранном месте остался неполный файл."));
                }
                catch (Exception) { model.SetStatus(model.Status + UiText.Get(" В выбранном месте остался неполный файл.")); }
            }
        }
#else
        await Task.CompletedTask;
#endif
    }
}

internal sealed class TextEditorPage : ContentPage
{
    private readonly FilesViewModel model;
    private readonly Editor editor;
    private readonly bool editable;
    private readonly Button save;
    private RemoteText original;
    private bool saving;
    private bool closing;

    internal TextEditorPage(FilesViewModel model, RemoteText document, bool editable)
    {
        this.model = model;
        this.editable = editable;
        original = document;
        BackgroundColor = Color.FromArgb("#0C121C");
        SafeAreaEdges = SafeAreaEdges.All;
        BindingContext = model;

        editor = new Editor
        {
            Text = document.Text, IsReadOnly = !editable, FontFamily = "monospace",
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            TextColor = Color.FromArgb("#E5EEF9")
        };
        var close = new Button { Text = UiText.Get("Закрыть") };
        close.Clicked += async (_, _) => await CloseAsync();
        save = new Button { Text = UiText.Get("Сохранить"), IsVisible = editable, IsEnabled = false };
        save.Clicked += async (_, _) => await SaveAsync();
        editor.TextChanged += (_, _) => UpdateSave();
        var actions = new HorizontalStackLayout { Spacing = 5, Children = { close, save } };
        var filename = new Label
        {
            Text = $"{model.ProfileName}\n{document.Entry.Name}", LineBreakMode = LineBreakMode.MiddleTruncation,
            TextColor = Color.FromArgb("#6EE7D2"), VerticalTextAlignment = TextAlignment.Center
        };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        header.Add(filename);
        header.Add(actions, 1);

        var status = new Label { TextColor = Color.FromArgb("#B1BDD0") };
        status.SetBinding(Label.TextProperty, nameof(FilesViewModel.Status));
        var speed = new Label { TextColor = Color.FromArgb("#6EE7D2") };
        speed.SetBinding(Label.TextProperty, nameof(FilesViewModel.TransferStatus));
        speed.SetBinding(IsVisibleProperty, nameof(FilesViewModel.HasTransfer));
        var progress = new ProgressBar { ProgressColor = Color.FromArgb("#6EE7D2") };
        progress.SetBinding(ProgressBar.ProgressProperty, nameof(FilesViewModel.Fraction));
        progress.SetBinding(IsVisibleProperty, nameof(FilesViewModel.HasProgressBar));
        var cancel = new Button { Text = UiText.Get("Отменить передачу") };
        cancel.SetBinding(IsVisibleProperty, nameof(FilesViewModel.Busy));
        cancel.Clicked += (_, _) => model.Cancel();
        var footer = new VerticalStackLayout { Spacing = 3, Children = { status, speed, progress, cancel } };
        var grid = new Grid { Padding = new Thickness(12), RowSpacing = 6 };
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.Add(header);
        grid.Add(editor, 0, 1);
        grid.Add(footer, 0, 2);
        Content = grid;
    }

    protected override bool OnBackButtonPressed()
    {
        _ = CloseAsync();
        return true;
    }

    private bool Dirty => editable && (editor.Text ?? "") != original.Text;
    private void UpdateSave() => save.IsEnabled = Dirty && !saving && !closing;

    private async Task SaveAsync()
    {
        if (saving || closing || !Dirty)
            return;
        saving = true;
        UpdateSave();
        try
        {
            if (!await DisplayAlertAsync(UiText.Get("Сохранение"), UiText.Format("Перезаписать файл «{0}»?", original.Entry.Path),
                UiText.Get("Сохранить"), UiText.Get("Отмена")))
                return;
            var saved = await model.SaveAsync(original, editor.Text ?? "");
            if (saved is not null)
                original = saved;
        }
        finally { saving = false; UpdateSave(); }
    }

    private async Task CloseAsync()
    {
        if (closing || saving)
            return;
        closing = true;
        UpdateSave();
        try
        {
            if (Dirty && !await DisplayAlertAsync(UiText.Get("Несохранённые изменения"),
                UiText.Get("Выйти из редактора и отбросить изменения?"), UiText.Get("Отбросить"), UiText.Get("Продолжить редактирование")))
                return;
            editor.Unfocus();
            await Navigation.PopModalAsync();
            if (model.CanBrowse)
                await model.RefreshAsync();
        }
        finally { closing = false; UpdateSave(); }
    }
}
