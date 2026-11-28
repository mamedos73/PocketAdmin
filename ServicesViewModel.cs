using System.ComponentModel;
using System.Runtime.CompilerServices;
using Renci.SshNet.Common;

namespace PocketAdmin;

internal sealed class ServicesViewModel(ISystemdService service, string profileName, Guid profileId) : INotifyPropertyChanged
{
    private IReadOnlyList<SystemdUnit> units = [];
    private IReadOnlyList<SystemdUnit> visibleUnits = [];
    private string search = "";
    private int filter;
    private int sort;
    private bool autoRefresh = true;
    private bool busy;
    private bool visible;
    private bool profileActive;
    private bool foreground = true;
    private CancellationTokenSource? polling;
    private CancellationTokenSource? pageReads;
    private string status = UiText.Get("Подключитесь по SSH на вкладке «Обзор».");
    private SystemdDetails? details;
    private string journal = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<SystemdUnit> Units => visibleUnits;
    public string ProfileName => profileName;
    public bool Busy => busy;
    public bool Idle => !busy;
    public string Status => UiText.Relabel(status);
    public SystemdDetails? Details => details;
    public string Journal => journal;
    public bool CanChange => profileActive && !busy && !ReadOnly && service.IsConnected && details is { ProtectedReason: null };
    public string? Protection => details?.ProtectedReason;
    public bool HasProtection => Protection is not null;

    public string Search
    {
        get => search;
        set { if (search != value) { search = value ?? ""; Notify(); FilterUnits(); } }
    }

    public int Filter
    {
        get => filter;
        set { if (filter != value) { filter = value; Notify(); FilterUnits(); } }
    }

    public int Sort
    {
        get => sort;
        set { if (sort != value) { sort = value; Notify(); FilterUnits(); } }
    }

    public bool AutoRefresh
    {
        get => autoRefresh;
        set
        {
            if (autoRefresh == value) return;
            autoRefresh = value;
            Notify();
            UpdatePolling();
        }
    }

    public bool ReadOnly
    {
        get => service.ReadOnly;
        set
        {
            if ((!profileActive || !AppSecurity.CanInteract) && !value) return;
            if (service.ReadOnly == value) return;
            service.ReadOnly = value;
            Notify();
            Notify(nameof(CanChange));
        }
    }

    internal void SetVisible(bool value)
    {
        visible = value;
        UpdatePolling();
    }

    internal void SetProfileActive(bool value)
    {
        profileActive = value;
        if (!value)
            CloseDetails();
        Notify(nameof(CanChange));
    }

    internal void SetForeground(bool value)
    {
        foreground = value;
        if (!foreground)
            ReadOnly = true;
        UpdatePolling();
    }

    internal Task RefreshAsync(CancellationToken token = default) => RunAsync(async () =>
    {
        units = await service.ListAsync(token);
        FilterUnits();
        SetStatus(UiText.Format("Служб: {0} · {1:HH:mm:ss}", units.Count, DateTime.Now));
    }, token);

    internal void CloseDetails()
    {
        pageReads?.Cancel();
        ReadOnly = true;
    }

    internal async Task OpenDetailsAsync(string name)
    {
        CloseDetails();
        journal = "";
        details = null;
        UpdateDetails();
        await RefreshDetailsAsync(name);
    }

    internal Task RefreshDetailsAsync(string name) => RunDetailReadAsync(async token =>
    {
        details = await service.ReadDetailsAsync(name, token);
        SetStatus(UiText.Get("Состояние службы обновлено."));
        UpdateDetails();
    });

    internal Task ReadJournalAsync(string name) => RunDetailReadAsync(async token =>
    {
        journal = await service.ReadJournalAsync(name, token);
        Notify(nameof(Journal));
        SetStatus(UiText.Get("Журнал обновлён."));
    });

    internal Task ChangeAsync(string name, SystemdAction action, bool confirmed) => RunAsync(async () =>
    {
        var kind = AuditAction.SystemdStart + (int)action;
        if (!confirmed || !await AuditRuntime.AuthorizeAsync(profileId, kind, UiText.Get("Подтвердите изменение службы Linux")))
            return;
        AppSecurity.Demand();
        await AuditRuntime.TrackAsync(profileId, kind, () => service.ApplyAsync(name, action, confirmed, CancellationToken.None));
        SetStatus(UiText.Get("Systemd подтвердил действие."));
        try
        {
            details = await service.ReadDetailsAsync(name, CancellationToken.None);
            UpdateDetails();
        }
        catch (Exception)
        {
            SetStatus(UiText.Get("Действие выполнено. Обновите состояние службы вручную."));
        }
    });

    private async Task RunDetailReadAsync(Func<CancellationToken, Task> work)
    {
        if (busy || !profileActive || !AppSecurity.CanInteract)
            return;
        using var source = new CancellationTokenSource();
        pageReads = source;
        try { await RunAsync(() => work(source.Token), source.Token); }
        finally { if (pageReads == source) pageReads = null; }
    }

    private async Task RunAsync(Func<Task> work, CancellationToken token = default)
    {
        if (busy || !profileActive || !AppSecurity.CanInteract)
            return;
        if (!service.IsConnected)
        {
            ReadOnly = true;
            units = [];
            FilterUnits();
            SetStatus(UiText.Get("Подключитесь по SSH на вкладке «Обзор»."));
            return;
        }
        busy = true;
        UpdateActivity();
        try { await work(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SshUserException error) { SetStatus(error.Message); }
        catch (SshOperationTimeoutException)
        {
            SetStatus(UiText.Get("Истекло время операции. Обновите состояние перед повторным действием."));
        }
        catch (Exception)
        {
            if (!service.IsConnected)
                ReadOnly = true;
            // Ответы сервера не записываются в журнал приложения.
            SetStatus(service.IsConnected ? UiText.Get("Не удалось получить ответ systemd.") : UiText.Get("SSH-соединение недоступно."));
        }
        finally
        {
            busy = false;
            UpdateActivity();
        }
    }

    private void UpdatePolling()
    {
        if (polling is { } previous)
        {
            polling = null;
            previous.Cancel();
        }
        if (!visible || !foreground || !profileActive)
            return;
        var source = new CancellationTokenSource();
        polling = source;
        _ = PollAsync(source, autoRefresh);
    }

    private async Task PollAsync(CancellationTokenSource source, bool repeat)
    {
        try
        {
            await RefreshAsync(source.Token);
            if (!repeat)
                return;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(source.Token))
                await RefreshAsync(source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            if (polling == source)
                polling = null;
            source.Dispose();
        }
    }

    private void FilterUnits()
    {
        var result = units.Where(unit =>
            (search.Length == 0 || unit.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                unit.Description.Contains(search, StringComparison.OrdinalIgnoreCase)) &&
            (filter switch
            {
                1 => unit.ActiveState == "active",
                2 => unit.ActiveState == "inactive",
                3 => unit.ActiveState == "failed",
                4 => unit.UnitFileState is "enabled" or "enabled-runtime",
                _ => true
            }));
        result = sort switch
        {
            1 => result.OrderBy(unit => unit.ActiveState, StringComparer.OrdinalIgnoreCase),
            2 => result.OrderBy(unit => unit.Description, StringComparer.OrdinalIgnoreCase),
            _ => result.OrderBy(unit => unit.Name, StringComparer.OrdinalIgnoreCase)
        };
        visibleUnits = result.ToArray();
        Notify(nameof(Units));
    }

    private void UpdateDetails()
    {
        Notify(nameof(Details));
        Notify(nameof(Journal));
        Notify(nameof(Protection));
        Notify(nameof(HasProtection));
        Notify(nameof(CanChange));
    }
    private void UpdateActivity()
    {
        Notify(nameof(Busy));
        Notify(nameof(Idle));
        Notify(nameof(CanChange));
    }
    private void SetStatus(string text)
    {
        status = text;
        Notify(nameof(Status));
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
