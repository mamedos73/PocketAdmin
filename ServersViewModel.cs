using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PocketAdmin;

internal sealed record ServerCard(ServerProfile Profile, string State, bool Active)
{
    public string Name => Active ? "● " + Profile.Name : Profile.Name;
    public string Address => $"{Profile.User}@{Profile.Address}";
    public string Details => $"{State} · {(Profile.FingerprintTrusted ? "Отпечаток подтверждён" : "Требуется проверка отпечатка")}\n" +
        $"Последнее подключение: {(Profile.LastConnected is { } last ? last.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "—")}";
}

internal sealed class ServersViewModel(ServerProfileService storage, ConnectionManager<ServerWorkspace> connections,
    Action<ServerWorkspace?> bindWorkspace, Func<bool> foreground) : INotifyPropertyChanged
{
    private string status = "Выберите сервер.";
    private bool busy;
    private IReadOnlyList<ServerCard> cards = [];
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<ServerCard> Cards => cards;
    public string Status => status;
    public string SessionCount => $"Открытые сеансы: {connections.SessionIds.Count} / {connections.Limit}";
    public bool Idle => !busy;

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
            string connection = workspace is null ? "Сеанс закрыт." : $"{workspace.Dashboard.ConnectionStatus} · " +
                (workspace.Files.Connected ? "SFTP подключён" : "SFTP отключён");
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

    internal Task<bool> SaveAsync(ServerProfile draft) => RunAsync(async () =>
    {
        var previous = storage.Profiles.FirstOrDefault(item => item.Id == draft.Id);
        bool restart = previous is not null && connections.Find(draft.Id) is not null;
        bool active = connections.ActiveId == draft.Id;
        var saved = storage.Save(draft);
        if (restart)
            await CloseCoreAsync(saved.Id);
        if (active || connections.ActiveId is null && storage.ActiveId == saved.Id)
            Activate(saved);
        Report($"Профиль «{saved.Name}» сохранён.");
    });

    internal Task DuplicateAsync(ServerProfile source) => SaveAsync(source with
    {
        Id = Guid.NewGuid(),
        Name = source.Name[..Math.Min(source.Name.Length, 65)] + " (копия)",
        LastConnected = null,
        FingerprintTrusted = false
    });

    internal Task RemoveAsync(Guid id) => RunAsync(async () =>
    {
        bool active = connections.ActiveId == id;
        await CloseCoreAsync(id);
        storage.Remove(id);
        if (active && storage.Profiles.FirstOrDefault(item => item.Id == storage.ActiveId) is { } next)
            Activate(next);
        Report("Профиль и его ключ удалены.");
    });

    internal Task CloseAsync(Guid id) => RunAsync(async () =>
    {
        await CloseCoreAsync(id);
        Report("Сеанс закрыт.");
    });

    internal Task ProbeAsync(ServerProfile profile) => RunAsync(async () =>
    {
        await ServerProbe.TcpAsync(Latest(profile.Id));
        Report($"TCP-порт «{profile.Name}» доступен.");
    });

    internal Task VerifyAsync(ServerProfile profile, Func<string, Task<bool>> confirm) => RunAsync(async () =>
    {
        var target = Latest(profile.Id);
        string observed = await ServerProbe.FingerprintAsync(target);
        if (!await confirm(observed))
            return;
        bool active = connections.ActiveId == target.Id;
        await CloseCoreAsync(target.Id);
        var trusted = storage.Trust(target.Id, target.Host, target.Port, observed);
        if (active)
            Activate(trusted);
        Report("Доверенный отпечаток сохранён.");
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
        int count = storage.Import(json);
        if (connections.ActiveId is null && storage.Profiles.FirstOrDefault(p => p.Id == storage.ActiveId) is { } profile)
            Activate(profile);
        Report($"Импортировано: {count}. Подтвердите отпечаток каждого сервера.");
    });

    internal Task ExportAsync(Func<string, Task<bool>> write) => RunAsync(async () =>
    {
        if (await write(storage.Export()))
            Report("JSON профилей сохранён.");
    });

    private ServerProfile Latest(Guid id) => storage.Profiles.FirstOrDefault(p => p.Id == id) ??
        throw new SshUserException("Профиль больше не существует.");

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
        Report($"Активный сервер: {profile.Name}");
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
        if (busy)
            return false;
        busy = true;
        Notify(nameof(Idle));
        try { await work(); return true; }
        catch (SshUserException error) { Report(error.Message); }
        catch (Exception) { Report("Операция с профилем не выполнена. Проверьте доступ к файлу или защищённому хранилищу."); }
        finally { busy = false; Notify(nameof(Idle)); Refresh(); }
        return false;
    }

    private void Report(string text) { status = text; Notify(nameof(Status)); }
    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
