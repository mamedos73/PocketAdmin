using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PocketAdmin;

internal sealed record ServerCard(ServerProfile Profile, string State, bool Active)
{
    public string Name => Active ? "● " + Profile.Name : Profile.Name;
    public string Address => $"{Profile.User}@{Profile.Address}";
    public string Details => $"{State} · {(Profile.FingerprintTrusted ? "Отпечаток подтверждён" : "Требуется проверка отпечатка")}\n" +
        UiText.Format("Последнее подключение: {0}", (Profile.LastConnected is { } last ? last.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "—"));
}

internal sealed class ServersViewModel(ServerProfileService storage, ConnectionManager<ServerWorkspace> connections,
    Action<ServerWorkspace?> bindWorkspace, Func<bool> foreground) : INotifyPropertyChanged
{
    private string status = UiText.Get("Выберите сервер.");
    private bool busy;
    private IReadOnlyList<ServerCard> cards = [];
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<ServerCard> Cards => cards;
    public string Status => UiText.Relabel(status);
    public string SessionCount => UiText.Format("Открытые сеансы: {0} / {1}", connections.SessionIds.Count, connections.Limit);
    public bool Idle => !busy;
    internal SecurityViewModel Security() => new(() => storage.Profiles);

    internal void RestoreSelection()
    {
        if (storage.StorageError is { } error)
            Report(error);
        if (storage.Profiles.FirstOrDefault(p => p.Id == storage.ActiveId) is { } selected)
            Activate(selected);
        Refresh();
    }

    internal void Refresh()
    {
        cards = storage.Profiles.Select(profile =>
        {
            var workspace = connections.Find(profile.Id);
            string connection = workspace is null ? UiText.Get("Сеанс закрыт.") : $"{workspace.Dashboard.ConnectionStatus} · " +
                (workspace.Files.Connected ? UiText.Get("SFTP подключён") : UiText.Get("SFTP отключён"));
            return new ServerCard(profile, connection, connections.ActiveId == profile.Id);
        }).ToArray();
        Notify(nameof(Cards));
        Notify(nameof(SessionCount));
    }

    internal Task SelectAsync(ServerProfile profile) => RunAsync(() =>
    {
        Activate(Latest(profile.Id));
        return Task.CompletedTask;
    });

    internal Task<bool> SaveAsync(ServerProfile draft) => SaveAsync(draft, null);

    internal Task<(bool Present, string Fingerprint)> KeyInfoAsync(Guid id) =>
        storage.Profiles.Any(profile => profile.Id == id) ? ReadKeyInfoAsync(id) : Task.FromResult((false, ""));

    private async Task<(bool, string)> ReadKeyInfoAsync(Guid id) =>
        (await storage.ReadKeyAsync(id) is { Length: > 0 }, Preferences.Default.Get("public-key-" + id.ToString("N"), ""));

    internal async Task<bool> SaveAsync(ServerProfile draft, PrivateKeyImport? key)
    {
        bool completed = false;
        bool success = await RunAsync(async () =>
        {
            var previous = storage.Profiles.FirstOrDefault(item => item.Id == draft.Id);
            bool restart = previous is not null && connections.Find(draft.Id) is not null;
            bool active = connections.ActiveId == draft.Id;
            AppSecurity.Demand();
            if (key is not null && !await AuditRuntime.AuthorizeAsync(draft.Id, AuditAction.KeyReplace,
                UiText.Get("Подтвердите сохранение ключа SSH")))
                return;
            AppSecurity.Demand();
            var saved = key is null ? storage.Save(draft) : await storage.SaveWithKeyAsync(draft, key.Encode(), AppSecurity.Demand);
            if (key is not null)
            {
                Preferences.Default.Set("public-key-" + saved.Id.ToString("N"), key.Fingerprint);
                await AuditRuntime.RecordAsync(saved.Id, AuditAction.KeyReplace, AuditOutcome.Success);
            }
            await AuditRuntime.RecordAsync(saved.Id, AuditAction.ProfileSave, AuditOutcome.Success);
            if (restart)
                await CloseCoreAsync(saved.Id);
            if (active || connections.ActiveId is null && storage.ActiveId == saved.Id)
                Activate(saved);
            Report(UiText.Format("Профиль «{0}» сохранён.", saved.Name));
            completed = true;
        });
        return success && completed;
    }

    internal Task DuplicateAsync(ServerProfile source) => SaveAsync(source with
    {
        Id = Guid.NewGuid(),
        Name = source.Name[..Math.Min(source.Name.Length, 65)] + UiText.Get(" (копия)"),
        LastConnected = null,
        FingerprintTrusted = false
    });

    internal Task RemoveAsync(Guid id) => RunAsync(async () =>
    {
        if (!await AuditRuntime.AuthorizeAsync(id, AuditAction.ProfileDelete, UiText.Get("Подтвердите удаление профиля и ключа"))) return;
        bool active = connections.ActiveId == id;
        await CloseCoreAsync(id);
        AppSecurity.Demand();
        storage.Remove(id);
        Preferences.Default.Remove("public-key-" + id.ToString("N"));
        await AuditRuntime.RecordAsync(id, AuditAction.ProfileDelete, AuditOutcome.Success);
        if (active && storage.Profiles.FirstOrDefault(item => item.Id == storage.ActiveId) is { } next)
            Activate(next);
        Report(UiText.Get("Профиль и его ключ удалены."));
    });

    internal Task CloseAsync(Guid id) => RunAsync(async () =>
    {
        await CloseCoreAsync(id);
        Report(UiText.Get("Сеанс закрыт."));
    });

    internal Task ProbeAsync(ServerProfile profile) => RunAsync(async () =>
    {
        await ServerProbe.TcpAsync(Latest(profile.Id));
        Report(UiText.Format("TCP-порт «{0}» доступен.", profile.Name));
    });

    internal Task VerifyAsync(ServerProfile profile, Func<string, Task<bool>> confirm) => RunAsync(async () =>
    {
        var target = Latest(profile.Id);
        string observed = await ServerProbe.FingerprintAsync(target);
        if (!await confirm(observed) || !await AuditRuntime.AuthorizeAsync(target.Id, AuditAction.HostTrust, UiText.Get("Подтвердите изменение доверенного отпечатка")))
            return;
        bool active = connections.ActiveId == target.Id;
        await CloseCoreAsync(target.Id);
        AppSecurity.Demand();
        var trusted = storage.Trust(target.Id, target.Host, target.Port, observed);
        if (active)
            Activate(trusted);
        await AuditRuntime.RecordAsync(target.Id, AuditAction.HostTrust, AuditOutcome.Success);
        Report(UiText.Get("Доверенный отпечаток сохранён."));
    });

    internal Task ShowSessionAsync(ServerProfile profile, Func<ServerWorkspace, Task> show) => RunAsync(async () =>
    {
        var workspace = Open(Latest(profile.Id));
        await show(workspace);
    });

    internal Task ImportAsync(Func<Task<string?>> read) => RunAsync(async () =>
    {
        if (await read() is not { } json)
            return;
        AppSecurity.Demand();
        var existing = storage.Profiles.Select(item => item.Id).ToHashSet();
        int count = storage.Import(json);
        foreach (var imported in storage.Profiles.Where(item => !existing.Contains(item.Id)))
            await AuditRuntime.RecordAsync(imported.Id, AuditAction.ProfileImport, AuditOutcome.Success);
        if (connections.ActiveId is null && storage.Profiles.FirstOrDefault(p => p.Id == storage.ActiveId) is { } profile)
            Activate(profile);
        Report(UiText.Format("Импортировано: {0}. Подтвердите отпечаток каждого сервера.", count));
    });

    internal Task ExportAsync(Func<string, Task<bool>> write) => RunAsync(async () =>
    {
        if (await write(storage.Export()))
            Report(UiText.Get("JSON профилей сохранён."));
    });

    private ServerProfile Latest(Guid id) => storage.Profiles.FirstOrDefault(p => p.Id == id) ??
        throw new SshUserException(UiText.Get("Профиль больше не существует."));

    private ServerWorkspace Open(ServerProfile profile)
    {
        if (connections.Find(profile.Id) is { } existing)
            return existing;
        var workspace = connections.Open(profile);
        workspace.SetForeground(foreground());
        workspace.Dashboard.PropertyChanged += ConnectionChanged;
        workspace.Files.PropertyChanged += ConnectionChanged;
        return workspace;
    }

    private void Activate(ServerProfile profile)
    {
        var workspace = Open(profile);
        storage.Select(profile.Id);
        connections.Activate(profile);
        bindWorkspace(workspace);
        Report(UiText.Format("Активный сервер: {0}", profile.Name));
    }

    private async Task CloseCoreAsync(Guid id)
    {
        if (connections.ActiveId == id)
            bindWorkspace(null);
        if (connections.Find(id) is { } workspace)
        {
            workspace.Dashboard.PropertyChanged -= ConnectionChanged;
            workspace.Files.PropertyChanged -= ConnectionChanged;
        }
        await connections.CloseAsync(id);
    }

    private void ConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DashboardViewModel.ConnectionStatus) or nameof(FilesViewModel.Connected))
            Refresh();
    }

    private async Task<bool> RunAsync(Func<Task> work)
    {
        if (busy || !AppSecurity.CanInteract)
            return false;
        busy = true;
        Notify(nameof(Idle));
        try { await work(); return true; }
        catch (SshUserException error) { Report(error.Message); }
        catch (Exception) { Report(UiText.Get("Операция с профилем не выполнена. Проверьте доступ к файлу или защищённому хранилищу.")); }
        finally { busy = false; Notify(nameof(Idle)); Refresh(); }
        return false;
    }

    private void Report(string text) { status = text; Notify(nameof(Status)); }
    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
