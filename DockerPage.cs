namespace PocketAdmin;

internal sealed class DockerPage : ContentPage
{
    private readonly DockerViewModel model;
    private readonly Label summary = new() { TextColor = Colors.White };
    private readonly CollectionView list;
    private readonly Button refresh = new() { Text = UiText.Get("Обновить") };
    private CancellationTokenSource? lifetime;
    private bool visible;
    private bool busy;

    internal DockerPage(DockerViewModel model)
    {
        this.model = model;
        SafeAreaEdges = SafeAreaEdges.All;
        BackgroundColor = Color.FromArgb("#0C121C");
        list = new CollectionView { ItemTemplate = new DataTemplate(() =>
        {
            var name = new Label { FontAttributes = FontAttributes.Bold, TextColor = Colors.White };
            var details = new Label { TextColor = Color.FromArgb("#B1BDD0") };
            var state = new Label();
            var card = new VerticalStackLayout { Padding = new Thickness(0, 8), Spacing = 3, Children = { name, state, details } };
            card.BindingContextChanged += (_, _) =>
            {
                if (card.BindingContext is not DockerContainer item) return;
                name.Text = $"{item.Name} · {item.Id}";
                state.Text = StateText(item.State);
                if (item.Health.Length > 0) state.Text += " · " + HealthText(item.Health);
                state.TextColor = (item.Health, item.State) switch
                {
                    ("unhealthy", _) or (_, DockerState.Error or DockerState.Dead) => Color.FromArgb("#FF8892"),
                    (_, DockerState.Running) => Color.FromArgb("#75D5A2"),
                    (_, DockerState.Restarting or DockerState.Paused) => Color.FromArgb("#F5CA76"),
                    _ => Color.FromArgb("#B1BDD0")
                };
                details.Text = string.Join("\n", new[] { item.Image, StatusText(item.Status),
                    item.Ports.Length == 0 ? "" : UiText.Format("Порты: {0}", item.Ports) }.Where(text => text.Length > 0));
            };
            return card;
        }) };
        var close = new Button { Text = UiText.Get("Закрыть") };
        close.Clicked += async (_, _) => await Navigation.PopModalAsync();
        refresh.Clicked += async (_, _) => { if (lifetime is { } source) await RefreshAsync(source.Token); };
        var header = new Label { Text = $"Docker · {model.ProfileName}", FontSize = 20, TextColor = Colors.White };
        var actions = new HorizontalStackLayout { Spacing = 8, Children = { refresh, close } };
        var layout = new Grid { Padding = 16, RowSpacing = 8, RowDefinitions =
            { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star) } };
        layout.Add(header, 0, 0);
        layout.Add(actions, 0, 1);
        layout.Add(summary, 0, 2);
        layout.Add(list, 0, 3);
        Content = layout;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        visible = true;
        model.AvailabilityChanged += UpdatePolling;
        UpdatePolling();
    }

    protected override void OnDisappearing()
    {
        visible = false;
        model.AvailabilityChanged -= UpdatePolling;
        UpdatePolling();
        base.OnDisappearing();
    }

    private void UpdatePolling()
    {
        if (!visible || !model.Available || !AppSecurity.CanInteract)
        {
            var old = lifetime;
            lifetime = null;
            old?.Cancel();
            list.ItemsSource = null;
            summary.Text = "";
            refresh.IsEnabled = false;
            return;
        }
        if (lifetime is not null) return;
        var source = new CancellationTokenSource();
        lifetime = source;
        refresh.IsEnabled = true;
        _ = PollAsync(source);
    }

    private async Task PollAsync(CancellationTokenSource source)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            do { await RefreshAsync(source.Token); }
            while (await timer.WaitForNextTickAsync(source.Token));
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally { source.Dispose(); }
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        if (busy || token.IsCancellationRequested || !model.Available || !AppSecurity.CanInteract) return;
        busy = true;
        refresh.IsEnabled = false;
        try
        {
            var snapshot = await model.RefreshAsync(token);
            token.ThrowIfCancellationRequested();
            if (!AppSecurity.CanInteract) return;
            list.ItemsSource = snapshot.Containers;
            string description = snapshot.Availability switch
            {
                DockerAvailability.Missing => UiText.Get("Docker не установлен."),
                DockerAvailability.PermissionDenied => UiText.Get("Нет прав доступа к Docker Engine."),
                DockerAvailability.EngineUnavailable => UiText.Get("Docker Engine недоступен."),
                DockerAvailability.Ready => Counts(snapshot.Containers),
                _ => UiText.Get("Не удалось прочитать данные Docker.")
            };
            summary.Text = snapshot.Version.Length == 0 ? description : snapshot.Version + "\n" + description;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested || !AppSecurity.CanInteract) return;
            list.ItemsSource = null;
            summary.Text = error switch
            {
                SshConnectionLostException or Renci.SshNet.Common.SshConnectionException => UiText.Get("Подключитесь к серверу по SSH."),
                TimeoutException or Renci.SshNet.Common.SshOperationTimeoutException => UiText.Get("Docker не ответил вовремя."),
                _ => UiText.Get("Не удалось прочитать данные Docker.")
            };
        }
        finally { busy = false; refresh.IsEnabled = lifetime is not null; }
    }

    private static string Counts(IReadOnlyList<DockerContainer> items)
    {
        int running = items.Count(item => item.State == DockerState.Running);
        int stopped = items.Count(item => item.State is DockerState.Stopped or DockerState.Created);
        return UiText.Format("Всего: {0} · Работают: {1} · Остановлены: {2} · Другие: {3}",
            items.Count, running, stopped, items.Count - running - stopped);
    }

    private static string StateText(DockerState state) => UiText.Get(state switch
    {
        DockerState.Running => "Работает",
        DockerState.Stopped => "Остановлен",
        DockerState.Created => "Создан",
        DockerState.Restarting => "Перезапускается",
        DockerState.Paused => "Приостановлен",
        DockerState.Error => "Ошибка",
        DockerState.Dead => "Контейнер аварийно завершён",
        _ => "Другое состояние"
    });

    private static string HealthText(string health) => UiText.Get(health switch
    {
        "healthy" => "Проверка здоровья пройдена",
        "unhealthy" => "Проверка здоровья не пройдена",
        "starting" => "Идёт проверка здоровья",
        _ => health
    });

    private static string StatusText(string status)
    {
        string clean = System.Text.RegularExpressions.Regex.Replace(status, @"\s+\((?:health:\s*)?(?:healthy|unhealthy|starting|paused)\)$", "");
        return UiText.DockerStatus(clean);
    }
}
