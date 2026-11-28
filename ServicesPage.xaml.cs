namespace PocketAdmin;

public partial class ServicesPage : ContentPage
{
    private readonly ServicesViewModel model;
    private bool opening;

    internal ServicesPage(ServicesViewModel model)
    {
        InitializeComponent();
        this.model = model;
        BindingContext = model;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        model.SetVisible(true);
    }

    protected override void OnDisappearing()
    {
        model.SetVisible(false);
        base.OnDisappearing();
    }

    private async void RefreshClicked(object? sender, EventArgs e) => await model.RefreshAsync();

    private async void UnitSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not CollectionView collection || e.CurrentSelection.FirstOrDefault() is not SystemdUnit unit)
            return;
        collection.SelectedItem = null;
        if (opening || model.Busy)
            return;
        opening = true;
        try
        {
            await Navigation.PushModalAsync(new ServiceDetailsPage(model, unit.Name));
            await model.OpenDetailsAsync(unit.Name);
        }
        finally { opening = false; }
    }
}

internal sealed class ServiceDetailsPage : ContentPage
{
    private readonly ServicesViewModel model;
    private readonly string unit;
    private readonly Label summary = new() { TextColor = Color.FromArgb("#E5EEF9") };
    private bool confirming;

    internal ServiceDetailsPage(ServicesViewModel model, string unit)
    {
        this.model = model;
        this.unit = unit;
        BindingContext = model;
        SafeAreaEdges = SafeAreaEdges.All;
        BackgroundColor = Color.FromArgb("#0C121C");

        var close = new Button { Text = UiText.Get("Закрыть") };
        close.Clicked += async (_, _) => await CloseAsync();
        var name = new Label { Text = $"{model.ProfileName}\n{unit}", FontFamily = "monospace", TextColor = Color.FromArgb("#6EE7D2"),
            VerticalTextAlignment = TextAlignment.Center, LineBreakMode = LineBreakMode.MiddleTruncation };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        header.Add(name);
        header.Add(close, 1);

        var mode = new Switch();
        mode.SetBinding(Switch.IsToggledProperty, nameof(ServicesViewModel.ReadOnly), BindingMode.TwoWay);
        SemanticProperties.SetDescription(mode, UiText.Get("Только чтение"));
        var modeRow = new HorizontalStackLayout
        {
            Spacing = 6,
            Children = { new Label { Text = UiText.Get("Только чтение"), VerticalTextAlignment = TextAlignment.Center }, mode }
        };

        var buttons = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
        foreach (var (action, label) in new (SystemdAction, string)[]
        {
            (SystemdAction.Start, UiText.Get("Запустить")), (SystemdAction.Stop, UiText.Get("Остановить")),
            (SystemdAction.Restart, UiText.Get("Перезапустить")), (SystemdAction.Enable, UiText.Get("Включить автозапуск")),
            (SystemdAction.Disable, UiText.Get("Отключить автозапуск"))
        })
        {
            var button = new Button { Text = label, Margin = new Thickness(0, 0, 5, 5), FontSize = 13 };
            button.SetBinding(IsEnabledProperty, nameof(ServicesViewModel.CanChange));
            button.Clicked += async (_, _) => await ConfirmAsync(action, label);
            buttons.Children.Add(button);
        }

        var refresh = new Button { Text = UiText.Get("Обновить состояние") };
        refresh.SetBinding(IsEnabledProperty, nameof(ServicesViewModel.Idle));
        refresh.Clicked += async (_, _) => await model.RefreshDetailsAsync(unit);
        var loadJournal = new Button { Text = UiText.Get("Открыть / обновить журнал") };
        loadJournal.SetBinding(IsEnabledProperty, nameof(ServicesViewModel.Idle));
        loadJournal.Clicked += async (_, _) => await model.ReadJournalAsync(unit);
        var status = new Label { TextColor = Color.FromArgb("#B1BDD0") };
        status.SetBinding(Label.TextProperty, nameof(ServicesViewModel.Status));
        var protection = new Label { TextColor = Color.FromArgb("#F2BA7A") };
        protection.SetBinding(Label.TextProperty, nameof(ServicesViewModel.Protection));
        protection.SetBinding(IsVisibleProperty, nameof(ServicesViewModel.HasProtection));
        var journal = new Editor { IsReadOnly = true, FontFamily = "monospace", FontSize = 12,
            AutoSize = EditorAutoSizeOption.Disabled, HeightRequest = 250 };
        journal.SetBinding(Editor.TextProperty, nameof(ServicesViewModel.Journal));
        var scroll = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 7,
                Children = { summary, protection, refresh, modeRow, buttons, loadJournal, status, journal }
            }
        };
        var grid = new Grid { Padding = 12, RowSpacing = 6 };
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        grid.Add(header);
        grid.Add(scroll, 0, 1);
        Content = grid;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        model.PropertyChanged += ModelChanged;
        UpdateSummary();
    }

    protected override void OnDisappearing()
    {
        model.PropertyChanged -= ModelChanged;
        model.CloseDetails();
        base.OnDisappearing();
    }

    protected override bool OnBackButtonPressed()
    {
        _ = CloseAsync();
        return true;
    }

    private async Task CloseAsync()
    {
        if (confirming || Navigation.ModalStack.LastOrDefault() != this)
            return;
        model.CloseDetails();
        await Navigation.PopModalAsync();
    }

    private async Task ConfirmAsync(SystemdAction action, string label)
    {
        if (confirming || !model.CanChange)
            return;
        confirming = true;
        try
        {
            if (await DisplayAlertAsync(UiText.Get("Подтвердите действие"), $"{label}: {unit}?", UiText.Get("Выполнить"), UiText.Get("Отмена")))
                await model.ChangeAsync(unit, action, confirmed: true);
        }
        finally { confirming = false; }
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServicesViewModel.Details))
            UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (model.Details is not { } details)
        {
            summary.Text = UiText.Get("Состояние службы ещё не получено.");
            return;
        }
        string cpu = details.CpuNanoseconds is ulong nanoseconds ? UiText.Format("{0:0.###} с CPU", nanoseconds / 1_000_000_000d) : "—";
        string memory = details.MemoryBytes is ulong bytes && bytes <= long.MaxValue ?
            SftpTransfer.FormatBytes((long)bytes) : "—";
        summary.Text = $"{details.Unit.Description}\n{details.Unit.StateLine}\n{details.Unit.PolicyLine}\n" +
            UiText.Format("PID: {0} · Запуск: {1}\n", details.Pid?.ToString() ?? "—", details.Started ?? "—") +
            UiText.Format("CPU: {0} · RAM: {1} · Задачи: {2}", cpu, memory, details.Tasks?.ToString() ?? "—");
    }
}
