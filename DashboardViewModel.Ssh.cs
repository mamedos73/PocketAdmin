using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace PocketAdmin;

public sealed partial class DashboardViewModel
{
    private const int MaximumKeySize = 64 * 1024;
    private readonly ISshService ssh;
    private readonly SshEndpoint endpoint;
    private readonly ServerProfile profile;
    private readonly IServerProfileService profiles;
    private bool retired;
    private bool profileActive;
    private Task? pending;
    public string ProfileName => profile.Name;
    internal bool Connected => ssh.IsConnected;
    private string connectionStatus = UiText.Get("Отключено");
    private string settingsStatus = "";
    private string connectionLog = "";
    private string passphrase = "";
    private string importPassphrase = "";
    private ServerInfo? serverInfo;
    private bool isBusy;
    private bool isConnecting;

    public string ServerAddress => $"{endpoint.User}@{endpoint.Host}:{endpoint.Port}";
    public string ConnectionStatus => UiText.Relabel(connectionStatus);
    public string ConnectionAction => IsConnecting ? UiText.Get("Подключение…") :
        serverInfo is null ? UiText.Get(IsRecovering ? "Переподключиться" : "Подключиться к серверу") : UiText.Get("Отключиться");
    public Color ConnectionColor => Color.FromArgb(ssh.IsConnected ? "#5EEAD4" : "#B8C7D9");
    public bool HasServerInfo => serverInfo is not null;
    public string ServerName => serverInfo?.HostName ?? "";
    public string ServerKernel => serverInfo is null ? "" : UiText.Format("Ядро Linux · {0}", serverInfo.Kernel);
    public string ServerUptime => (telemetry is null ? serverInfo?.Uptime : telemetry.Uptime) is TimeSpan uptime
        ? UiText.Format("Время работы · {0} д. {1} ч. {2} мин. {3} с.", uptime.Days, uptime.Hours, uptime.Minutes, uptime.Seconds)
        : UiText.Get("Время работы недоступно");
    public bool CanEnterPassphrase => !isBusy && !HasServerInfo;
    public string SettingsStatus => UiText.Relabel(settingsStatus);
    private string KeyMetadataName => "public-key-" + profile.Id.ToString("N");
    public string KeyDetails => Preferences.Default.Get(KeyMetadataName, UiText.Get("Для сохранённого ключа отпечаток появится после подключения."));
    internal Guid ProfileId => profile.Id;

    private void SaveKeyMetadata(Renci.SshNet.PrivateKeyFile key)
    {
        var algorithm = key.HostKeyAlgorithms.First(item => item.Name == "ssh-ed25519");
        string digest = Convert.ToBase64String(SHA256.HashData(algorithm.Data)).TrimEnd('=');
        Preferences.Default.Set(KeyMetadataName, "Ed25519 · SHA256:" + digest);
        Notify(nameof(KeyDetails));
    }
    public string ConnectionLog => connectionLog;
    public bool HasConnectionLog => connectionLog.Length > 0;
    public bool IsConnecting => isConnecting;

    public string Passphrase
    {
        get => passphrase;
        set { passphrase = value ?? ""; Notify(); }
    }

    public string ImportPassphrase
    {
        get => importPassphrase;
        set { importPassphrase = value ?? ""; Notify(); }
    }

    public Command ToggleConnectionCommand { get; }
    public Command ImportKeyCommand { get; }
    public Command RemoveKeyCommand { get; }

    public DashboardViewModel(ISshService ssh, ServerProfile profile, IServerProfileService profiles)
    {
        this.ssh = ssh;
        this.profile = profile;
        this.profiles = profiles;
        endpoint = profile.Endpoint;
        if (AppSecurity.SessionClosure(profile.Id) is { } cause) AddConnectionLog(cause);
        RefreshMetricsCommand = new Command(RequestRefresh, CanRefreshMetrics);
        ToggleConnectionLogCommand = new Command(ToggleConnectionLog);

        ToggleConnectionCommand = new Command(async () =>
        {
            if (profileActive)
                await RunAsync(ToggleConnectionAsync, ShowConnectionError);
        }, () => !isBusy && profileActive && !retired);
        StopRecoveryCommand = new Command(async () => await RunAsync(async () =>
        {
            await DisconnectAsync();
            if (CloseFileSession is not null) await CloseFileSession();
        }, ShowConnectionError), () => !isBusy && profileActive && !retired);
        ImportKeyCommand = new Command(async () => await RunAsync(ImportKeyAsync, SetSettingsStatus), () => !isBusy);
        RemoveKeyCommand = new Command(async () => await RunAsync(RemoveKeyAsync, SetSettingsStatus), () => !isBusy);
    }

    internal void RecordSessionClosure(string reason) => AddConnectionLog(reason);

    private async Task ToggleConnectionAsync()
    {
        string secret = Passphrase;
        Passphrase = "";
        if (serverInfo is not null)
        {
            await DisconnectAsync();
            AddConnectionLog(UiText.Get("SSH отключён пользователем."));
            return;
        }

        bool recovering = IsRecovering;
        if (tracking)
        {
            tracking = false;
            if (monitoringCancellation is { } pendingMonitor) await pendingMonitor.CancelAsync();
            await monitoringTask;
        }
        if (!recovering) connectionLog = "";
        SetConnectionStatus(UiText.Get("Подключение…"));
        isConnecting = true;
        Notify(nameof(IsConnecting));
        Notify(nameof(ConnectionAction));
        byte[]? bytes = null;
        try
        {
            AddConnectionLog(UiText.Get("Проверка настроек адреса, порта и пользователя."));
            ValidateEndpoint(endpoint.Host, endpoint.Port, endpoint.User);
            bool hasTrustedFingerprint = IsValidFingerprint(endpoint.Fingerprint);
            AddConnectionLog(hasTrustedFingerprint
                ? UiText.Get("Настройки и доверенный отпечаток найдены.")
                : UiText.Get("Доверенный отпечаток отсутствует или имеет неверный формат. Сетевое подключение заблокировано."));
            AddConnectionLog(UiText.Get("Загрузка приватного ключа из защищённого хранилища."));
            try
            {
                bytes = await LoadPrivateKeyAsync();
            }
            catch (SshUserException error) when (!hasTrustedFingerprint)
            {
                AddConnectionLog(UiText.Format("Ошибка хранилища: {0}", error.Message));
            }
            if (!hasTrustedFingerprint)
            {
                if (bytes is not null)
                    AddConnectionLog(UiText.Get("Ключ загружен из защищённого хранилища."));
                throw new SshUserException(UiText.Get("В настройках сохраните доверенный отпечаток ключа сервера Ed25519 (SHA256:…)."));
            }
            if (bytes is null)
                throw new SshUserException(UiText.Get("Не удалось загрузить приватный ключ из защищённого хранилища."));

            AddConnectionLog(UiText.Get("Ключ загружен. Проверяем формат и парольную фразу, если она нужна."));
            // Progress передаёт события SSH.NET в поток интерфейса.
            var progress = new Progress<string>(AddConnectionLog);
            AppSecurity.Demand();
            serverInfo = await ssh.ConnectAsync(endpoint, bytes, secret, progress);
            if (!AppSecurity.CanInteract)
            {
                await DisconnectAsync();
                throw new OperationCanceledException();
            }
            if (!Preferences.Default.ContainsKey(KeyMetadataName))
            {
                using var publicKey = await Task.Run(() => SshService.ReadKey(bytes, secret));
                SaveKeyMetadata(publicKey);
            }
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshConnect, AuditOutcome.Success);
            SetConnectionStatus(UiText.Get("Подключено по SSH"));
            RecordConnection();
            AddConnectionLog(UiText.Get("Результат: соединение установлено, сведения о сервере получены."));
            RefreshSession();
            AppSecurity.ClearSessionClosure(profile.Id);
            reconnectAllowed = string.IsNullOrEmpty(secret);
            ClearRecovery();
            tracking = true;
            WatchNetwork(true);
            _ = OnMonitoringSshAuthorizedAsync(userInitiated: !recovering);
            StartMonitoring();
            RequestRefresh();
        }
        catch (SshLoginException)
        {
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.Authentication, AuditOutcome.Failed);
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshConnect, AuditOutcome.Denied);
            throw;
        }
        catch (OperationCanceledException)
        {
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshConnect, AuditOutcome.Cancelled);
            throw;
        }
        catch (Exception)
        {
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshConnect, AuditOutcome.Failed);
            throw;
        }
        finally
        {
            if (bytes is not null)
                CryptographicOperations.ZeroMemory(bytes);
            if (recovering && !retired && !Connected && AppSecurity.AllowsBackgroundTransport)
            {
                tracking = true;
                StartMonitoring();
            }
            isConnecting = false;
            Notify(nameof(IsConnecting));
            Notify(nameof(ConnectionAction));
        }
    }

    private static void ValidateEndpoint(string? host, int port, string? user)
    {
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown && !IPAddress.TryParse(host, out _))
            throw new SshUserException(UiText.Get("Введите IP-адрес или DNS-имя сервера в настройках."));
        if (port is < 1 or > 65535)
            throw new SshUserException(UiText.Get("Введите порт от 1 до 65535 в настройках."));
        if (string.IsNullOrEmpty(user) || user.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new SshUserException(UiText.Get("Введите имя пользователя Ubuntu в настройках."));
    }

    private async Task<byte[]> LoadPrivateKeyAsync()
    {
        string? encoded;
        try
        {
            encoded = await profiles.ReadKeyAsync(profile.Id);
        }
        catch (Exception)
        {
            throw new SshUserException(UiText.Get("Не удалось открыть защищённое хранилище Android. Импортируйте ключ заново в настройках."));
        }

        if (string.IsNullOrEmpty(encoded))
            throw new SshUserException(UiText.Get("Ключ в защищённом хранилище отсутствует. Импортируйте приватный ключ Ed25519 в настройках."));

        try
        {
            byte[] bytes = Convert.FromBase64String(encoded);
            if (bytes.Length is > 0 and <= MaximumKeySize)
                return bytes;
            CryptographicOperations.ZeroMemory(bytes);
        }
        catch (FormatException)
        {
            // Содержимое защищённого хранилища не попадает в сообщение.
        }
        throw new SshUserException(UiText.Get("Сохранённый ключ не удалось прочитать. Импортируйте его заново в настройках."));
    }

    internal Func<Task>? CloseFileSession { get; set; }

    internal async Task ConnectSftpAsync(ISftpService service, string? phrase, CancellationToken token)
    {
        AppSecurity.Demand();
        if (retired) throw new SshUserException(UiText.Get("Сеанс закрыт."));
        var saved = endpoint;
        ValidateEndpoint(saved.Host, saved.Port, saved.User);
        if (!IsValidFingerprint(saved.Fingerprint))
            throw new SshUserException(UiText.Get("Сохраните доверенный отпечаток SSH в настройках."));
        byte[] key = await LoadPrivateKeyAsync();
        try
        {
            AppSecurity.Demand();
            await service.ConnectAsync(saved, key, phrase, token);
            token.ThrowIfCancellationRequested();
            RecordConnection();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private async Task ImportKeyAsync()
    {
        string secret = ImportPassphrase;
        ImportPassphrase = "";
        await using var input = await OpenPrivateKeyAsync();
        if (input is null)
            return;

        byte[] buffer = new byte[MaximumKeySize + 1];
        byte[]? key = null;
        try
        {
            int size = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
            if (size == 0 || size > MaximumKeySize)
                throw new SshUserException(UiText.Get("Выберите непустой файл SSH-ключа размером до 64 КБ."));

            key = buffer[..size];
            using var parsed = await Task.Run(() => SshService.ReadKey(key, secret));

            if (!await AuditRuntime.AuthorizeAsync(profile.Id, AuditAction.KeyReplace, UiText.Get("Подтвердите сохранение ключа SSH")))
                return;
            // Храним исходный файл ключа в SecureStorage, включая его шифрование, если оно было.
            await DisconnectAsync();
            if (CloseFileSession is not null) await CloseFileSession();
            AppSecurity.Demand();
            await AuditRuntime.TrackAsync(profile.Id, AuditAction.KeyReplace,
                () => profiles.WriteKeyAsync(profile.Id, Convert.ToBase64String(key)));
            SaveKeyMetadata(parsed);
            SetSettingsStatus(UiText.Get("Приватный ключ Ed25519 сохранён."));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task<Stream?> OpenPrivateKeyAsync()
    {
#if ANDROID
        var activity = Platform.CurrentActivity as MainActivity
            ?? throw new SshUserException(UiText.Get("Откройте приложение, чтобы выбрать файл ключа."));
        return await activity.OpenPrivateKeyAsync();
#else
        var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Выберите приватный ключ Ed25519" });
        return file is null ? null : await file.OpenReadAsync();
#endif
    }

    private async Task RemoveKeyAsync()
    {
        if (!await AuditRuntime.AuthorizeAsync(profile.Id, AuditAction.KeyDelete, UiText.Get("Подтвердите удаление ключа SSH")))
            return;
        ImportPassphrase = "";
        Passphrase = "";
        await DisconnectAsync();
        if (CloseFileSession is not null) await CloseFileSession();
        AppSecurity.Demand();
        profiles.RemoveKey(profile.Id);
        Preferences.Default.Remove(KeyMetadataName);
        Notify(nameof(KeyDetails));
        await AuditRuntime.RecordAsync(profile.Id, AuditAction.KeyDelete, AuditOutcome.Success);
        SetSettingsStatus(UiText.Get("Приватный ключ удалён из приложения."));
    }

    private async Task DisconnectAsync()
    {
        bool wasConnected = ssh.IsConnected;
        tracking = false;
        reconnectAllowed = false;
        WatchNetwork(false);
        MonitoringSessionClosed?.Invoke();
        ClearRecovery();
        serverInfo = null;
        if (monitoringCancellation is { } cancellation)
            await cancellation.CancelAsync();
        await monitoringTask;
        alertService.Reset();
#if ANDROID
        AndroidMonitoringService.ClearConnectionNotices(profile.Id);
#endif
        await ssh.DisconnectAsync();
        if (wasConnected) await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshDisconnect, AuditOutcome.Success);
        ResetTelemetry(UiText.Get("Подключитесь к серверу, чтобы получить показатели."));
        SetConnectionStatus(UiText.Get("Отключено"));
        RefreshSession();
    }

    // Все команды выполняются по очереди. Технические исключения и секреты в интерфейс и журналы не выводятся.
    private Task RunAsync(Func<Task> action, Action<string> setStatus)
    {
        if (isBusy || retired || !AppSecurity.CanInteract)
            return Task.CompletedTask;
        SetBusy(true);
        return pending = RunCoreAsync(action, setStatus);
    }

    private async Task RunCoreAsync(Func<Task> action, Action<string> setStatus)
    {
        await Task.Yield();
        try
        {
            AppSecurity.Demand();
            await action();
        }
        catch (OperationCanceledException) { }
        catch (SshUserException error)
        {
            setStatus(error.Message);
        }
        catch (Exception)
        {
            setStatus(UiText.Get("Операцию выполнить не удалось. Проверьте настройки подключения или доступ к файлу ключа."));
        }
        finally
        {
            pending = null;
            SetBusy(false);
        }
    }

    private static bool IsValidFingerprint(string? value) => ServerProfileService.IsFingerprint(value);

    internal void ClearCredentials()
    {
        Passphrase = "";
        ImportPassphrase = "";
    }

    internal void SetProfileActive(bool value)
    {
        profileActive = value;
        if (!value)
            ClearCredentials();
        ToggleConnectionCommand.ChangeCanExecute();
        StopRecoveryCommand.ChangeCanExecute();
    }

    internal async Task RetireAsync()
    {
        retired = true;
        ClearCredentials();
        SetForeground(false);
        if (pending is { } operation)
            await operation;
        pending = null;
        await DisconnectAsync();
    }

    private void RecordConnection()
    {
        try { profiles.MarkConnected(profile.Id, endpoint); }
        catch (Exception) { AddConnectionLog(UiText.Get("Время подключения не удалось сохранить.")); }
    }

    internal Task TestSshAsync(string? phrase) => RunAsync(async () =>
    {
        if (Connected)
        {
            await ssh.ReadTelemetryAsync(CancellationToken.None);
            AddConnectionLog(UiText.Get("Действующий SSH-сеанс отвечает."));
        }
        else
        {
            if (serverInfo is not null)
                await DisconnectAsync();
            Passphrase = phrase ?? "";
            await ToggleConnectionAsync();
        }
    }, ShowConnectionError);

    private void SetBusy(bool value)
    {
        isBusy = value;
        ToggleConnectionCommand.ChangeCanExecute();
        StopRecoveryCommand.ChangeCanExecute();
        ImportKeyCommand.ChangeCanExecute();
        RemoveKeyCommand.ChangeCanExecute();
        Notify(nameof(CanEnterPassphrase));
    }

    private void RefreshSession()
    {
        Notify(nameof(ConnectionAction));
        Notify(nameof(ConnectionColor));
        Notify(nameof(HasServerInfo));
        Notify(nameof(CanEnterPassphrase));
        Notify(nameof(ServerName));
        Notify(nameof(ServerKernel));
        Notify(nameof(ServerUptime));
    }

    private void SetConnectionStatus(string value)
    {
        connectionStatus = value;
        Notify(nameof(ConnectionStatus));
    }

    private void SetSettingsStatus(string value)
    {
        settingsStatus = value;
        Notify(nameof(SettingsStatus));
    }

    private void ShowConnectionError(string message)
    {
        SetConnectionStatus(message);
        AddConnectionLog(UiText.Format("Ошибка: {0}", message));
        if (!IsConnectionLogExpanded)
            ToggleConnectionLog();
    }

    private void AddConnectionLog(string message)
    {
        string line = FormattableString.Invariant($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}  {message}");
        connectionLog = connectionLog.Length == 0 ? line : connectionLog + Environment.NewLine + line;
        Notify(nameof(ConnectionLog));
        Notify(nameof(HasConnectionLog));
    }

    private void Notify([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(property));
}
