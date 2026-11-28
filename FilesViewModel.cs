using System.ComponentModel;
using System.Runtime.CompilerServices;
using Renci.SshNet.Common;

namespace PocketAdmin;

internal sealed class FilesViewModel(ISftpService service, DashboardViewModel dashboard) : INotifyPropertyChanged
{
    private IReadOnlyList<RemoteEntry> entries = [];
    private IReadOnlyList<RemoteEntry> visibleEntries = [];
    private string path = "/";
    private string status = UiText.Get("Откройте отдельное соединение SFTP.");
    private string transferStatus = "";
    private double fraction;
    private bool hasTotal;
    private bool showHidden;
    private bool sortDescending;
    private int sortIndex;
    private CancellationTokenSource? cancellation;
    private Task<bool>? operation;
    private bool stopping;
    private bool recoveryPending;
    private long lastRecoveryAttempt;
    private bool retired;
    private bool profileActive;

    public event PropertyChangedEventHandler? PropertyChanged;
    public bool Connected => service.HasSession;
    public string ProfileName => dashboard.ProfileName;
    public bool Disconnected => !Connected;
    public bool Busy => cancellation is not null;
    public bool CanBrowse => Connected && !recoveryPending && !Busy && profileActive;
    public bool Idle => !Busy && profileActive;
    public bool CanGoUp => CanBrowse && Path != "/";
    public string Path => path;
    public string Status => UiText.Relabel(status);
    public string TransferStatus => transferStatus;
    public double Fraction => fraction;
    public bool HasProgressBar => Busy && hasTotal;
    public bool HasTransfer => transferStatus.Length > 0;
    public string ConnectionAction => Connected ? UiText.Get("Отключить") : UiText.Get("Подключить");
    public IReadOnlyList<RemoteEntry> Entries => visibleEntries;

    public bool ShowHidden
    {
        get => showHidden;
        set { if (showHidden != value) { showHidden = value; Notify(); ApplySort(); } }
    }

    public bool SortDescending
    {
        get => sortDescending;
        set { if (sortDescending != value) { sortDescending = value; Notify(); ApplySort(); } }
    }

    public int SortIndex
    {
        get => sortIndex;
        set { if (sortIndex != value) { sortIndex = value; Notify(); ApplySort(); } }
    }

    internal Task<bool> ToggleConnectionAsync(string? phrase) => RunAsync(async token =>
    {
        if (Connected)
        {
            recoveryPending = false;
            await service.DisconnectAsync();
            Reset();
            SetStatus(UiText.Get("SFTP отключён."));
            return;
        }

        await dashboard.ConnectSftpAsync(service, phrase, token);
        await NavigateCoreAsync(service.Home, token);
        SetStatus(UiText.Get("SFTP подключён."));
    }, Connected ? AuditAction.SftpDisconnect : AuditAction.SftpConnect, allowPending: true);

    internal Task<bool> NavigateAsync(string target) => RunAsync(token => NavigateCoreAsync(target, token));
    internal Task<bool> RefreshAsync() => NavigateAsync(path);

    internal Task<bool> CreateAsync(string name) => RunAsync(async token =>
    {
        await service.CreateDirectoryAsync(RemotePath.Child(path, name), token);
        await NavigateCoreAsync(path, token);
        SetStatus(UiText.Get("Каталог создан."));
    }, AuditAction.FileCreate);

    internal Task<bool> MoveAsync(RemoteEntry entry, string target) => RunAsync(async token =>
    {
        string destination = RemotePath.Resolve(path, target);
        if (destination == entry.Path)
            return;
        await service.MoveAsync(entry, destination, token);
        await NavigateCoreAsync(path, token);
        SetStatus(UiText.Get("Объект перемещён."));
    }, AuditAction.FileMove);

    internal Task<bool> DeleteAsync(RemoteEntry entry) => RunAsync(async token =>
    {
        await ConfirmChangeAsync( UiText.Get("Подтвердите удаление на сервере"), token);
        await service.DeleteAsync(entry, token);
        await NavigateCoreAsync(path, token);
        SetStatus(UiText.Get("Объект удалён."));
    }, AuditAction.FileDelete);

    internal async Task<RemoteText?> GetTextAsync(RemoteEntry entry)
    {
        RemoteText? document = null;
        await RunAsync(async token => document = await service.ReadTextAsync(entry, token), AuditAction.FileRead);
        return document;
    }

    internal async Task<RemoteText?> SaveAsync(RemoteText original, string text)
    {
        RemoteText? saved = null;
        await RunAsync(async token =>
        {
            await ConfirmChangeAsync( UiText.Get("Подтвердите перезапись файла"), token);
            saved = await service.SaveTextAsync(original, text, TransferProgress(), token);
            SetStatus(UiText.Get("Текст сохранён."));
        }, AuditAction.FileSave);
        return saved;
    }

    internal Task<bool> UploadAsync(string name, Stream source, long? length, Func<RemoteEntry, Task<bool>> confirm) =>
        RunAsync(async token =>
        {
            string target = RemotePath.Child(path, name);
            var existing = await service.FindAsync(target, token);
            if (existing is not null)
            {
                if (!existing.Regular)
                    throw new SshUserException(UiText.Get("По этому имени находится каталог, ссылка или специальный файл."));
                if (!await confirm(existing).WaitAsync(token))
                    throw new OperationCanceledException();
                await ConfirmChangeAsync( UiText.Get("Подтвердите перезапись при загрузке"), token);
            }
            AppSecurity.Demand();
            token.ThrowIfCancellationRequested();
            await service.UploadAsync(target, source, length, existing, TransferProgress(), token);
            await NavigateCoreAsync(path, token);
            SetStatus(UiText.Get("Файл загружен на Ubuntu."));
        }, AuditAction.FileUpload);

    internal Task<bool> DownloadAsync(RemoteEntry entry, Stream destination) => RunAsync(async token =>
    {
        await service.DownloadAsync(entry, destination, TransferProgress(), token);
        await destination.FlushAsync(token);
        SetStatus(UiText.Get("Файл скачан."));
    }, AuditAction.FileDownload);

    private static async Task ConfirmChangeAsync(string title, CancellationToken token)
    {
        if (!await AppSecurity.ConfirmAsync(title).WaitAsync(token))
            throw new AuditDeniedException();
        AppSecurity.Demand();
        token.ThrowIfCancellationRequested();
    }

    private sealed class AuditDeniedException : Exception;

    internal async Task SuspendTransportAsync()
    {
        if (!service.HasSession && !Busy) return;
        recoveryPending = true;
        lastRecoveryAttempt = 0;
        Cancel();
        if (operation is { } running) await running;
        if (service is SftpService transport) await transport.SuspendTransportAsync();
        if (!service.HasSession)
        {
            recoveryPending = false;
            return;
        }
        entries = [];
        ApplySort();
        SetStatus(UiText.Get("SFTP ожидает восстановления SSH."));
        NotifyState();
    }

    internal async Task RestoreTransportAsync()
    {
        if (!recoveryPending || !service.HasSession || Busy || stopping || retired || !AppSecurity.AllowsBackgroundTransport
            || service is not SftpService transport)
            return;
        if (lastRecoveryAttempt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(lastRecoveryAttempt).TotalSeconds < 30)
            return;
        lastRecoveryAttempt = System.Diagnostics.Stopwatch.GetTimestamp();
        await RunAsync(async token =>
        {
            await transport.ResumeTransportAsync(token);
            recoveryPending = false;
            SetStatus(UiText.Get("SFTP подключён."));
            // После обрыва читаем только каталог. Запись файлов никогда не повторяем.
            if (profileActive && AppSecurity.CanInteract) await NavigateCoreAsync(path, token);
        }, allowPending: true, backgroundRecovery: true);
    }

    internal void Cancel() => cancellation?.Cancel();

    internal void SetProfileActive(bool value)
    {
        profileActive = value;
        NotifyState();
    }

    internal async Task RetireAsync()
    {
        retired = true;
        await DisconnectAsync();
    }

    internal async Task DisconnectAsync()
    {
        stopping = true;
        recoveryPending = false;
        try
        {
            Cancel();
            if (operation is { } running)
                await running;
            bool connected = service.HasSession;
            await service.DisconnectAsync();
            if (connected) await AuditRuntime.RecordAsync(dashboard.ProfileId, AuditAction.SftpDisconnect, AuditOutcome.Success);
            Reset();
            SetStatus(UiText.Get("SFTP отключён."));
        }
        finally { stopping = false; }
    }

    internal void SetStatus(string message)
    {
        status = message;
        Notify(nameof(Status));
    }

    private Task<bool> RunAsync(Func<CancellationToken, Task> action, AuditAction? audit = null,
        bool allowPending = false, bool backgroundRecovery = false)
    {
        if (Busy || stopping || retired || (recoveryPending && !allowPending)
            || (backgroundRecovery ? !AppSecurity.AllowsBackgroundTransport : !profileActive || !AppSecurity.CanInteract))
            return Task.FromResult(false);
        var source = new CancellationTokenSource();
        cancellation = source;
        transferStatus = "";
        fraction = 0;
        hasTotal = false;
        NotifyState();
        operation = RunCoreAsync(action, source, audit, backgroundRecovery);
        return operation;
    }

    private async Task<bool> RunCoreAsync(Func<CancellationToken, Task> action, CancellationTokenSource source, AuditAction? audit, bool backgroundRecovery)
    {
        await Task.Yield();
        var outcome = AuditOutcome.Failed;
        try
        {
            if (backgroundRecovery)
            {
                if (!AppSecurity.AllowsBackgroundTransport) throw new OperationCanceledException();
            }
            else AppSecurity.Demand();
            source.Token.ThrowIfCancellationRequested();
            await action(source.Token);
            outcome = AuditOutcome.Success;
            return true;
        }
        catch (AuditDeniedException)
        {
            outcome = AuditOutcome.Denied;
            SetStatus(UiText.Get("Подтверждение не получено."));
        }
        catch (OperationCanceledException)
        {
            outcome = AuditOutcome.Cancelled;
            SetStatus(UiText.Get("Операция отменена."));
        }
        catch (Exception error)
        {
            if (error is SshAuthenticationException)
                await AuditRuntime.RecordAsync(dashboard.ProfileId, AuditAction.Authentication, AuditOutcome.Failed);
            // Тексты исключений сервера и секреты не выводим.
            SetStatus(error switch
            {
                SshUserException user => user.Message,
                SftpPermissionDeniedException => UiText.Get("Ubuntu отказала в доступе."),
                SftpPathNotFoundException => UiText.Get("Объект не найден. Обновите каталог."),
                SshAuthenticationException => UiText.Get("Сервер отклонил ключ или парольную фразу."),
                SshOperationTimeoutException => UiText.Get("Истекло время операции SFTP."),
                _ when !service.IsConnected => UiText.Get("Связь с SFTP недоступна. Подключитесь снова."),
                _ => UiText.Get("Операция SFTP не выполнена. Проверьте доступ и свойства объекта.")
            });
            if (error is SshTrustException or SshAuthenticationException || !service.HasSession)
            {
                await service.DisconnectAsync();
                Reset();
            }
            else if (!service.IsConnected)
                SetStatus(UiText.Get("Транспорт SFTP потерян. Следующая операция попробует восстановить сеанс."));
        }
        finally
        {
            if (audit is AuditAction kind) await AuditRuntime.RecordAsync(dashboard.ProfileId, kind, outcome);
            cancellation = null;
            operation = null;
            source.Dispose();
            NotifyState();
        }
        return false;
    }

    private async Task NavigateCoreAsync(string target, CancellationToken token)
    {
        var next = await service.ListAsync(target, token);
        path = target;
        entries = next;
        ApplySort();
        Notify(nameof(Path));
        Notify(nameof(CanGoUp));
    }

    private void Reset()
    {
        path = "/";
        entries = [];
        ApplySort();
        Notify(nameof(Path));
        NotifyState();
    }

    private IProgress<SftpTransfer> TransferProgress()
    {
        var source = cancellation;
        return new Progress<SftpTransfer>(change =>
        {
            if (source is null || cancellation != source)
                return;
            transferStatus = change.Caption;
            fraction = change.Fraction;
            hasTotal = change.Total is > 0;
            Notify(nameof(TransferStatus));
            Notify(nameof(HasTransfer));
            Notify(nameof(Fraction));
            Notify(nameof(HasProgressBar));
        });
    }

    private void ApplySort()
    {
        var files = entries.Where(item => showHidden || !item.Hidden).OrderByDescending(item => item.Directory);
        var sorted = (sortIndex, sortDescending) switch
        {
            (1, true) => files.ThenByDescending(item => item.Size),
            (1, false) => files.ThenBy(item => item.Size),
            (2, true) => files.ThenByDescending(item => item.ModifiedUtc),
            (2, false) => files.ThenBy(item => item.ModifiedUtc),
            (_, true) => files.ThenByDescending(item => item.Name, StringComparer.OrdinalIgnoreCase),
            _ => files.ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
        };
        visibleEntries = sorted.ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
        Notify(nameof(Entries));
    }

    private void NotifyState()
    {
        foreach (string property in new[] { nameof(Busy), nameof(Idle), nameof(Connected), nameof(Disconnected),
            nameof(CanBrowse), nameof(CanGoUp), nameof(ConnectionAction), nameof(HasTransfer),
            nameof(TransferStatus), nameof(Fraction), nameof(HasProgressBar) })
            Notify(property);
    }

    private void Notify([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
