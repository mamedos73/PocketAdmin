using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace PocketAdmin;

public sealed partial class DashboardViewModel
{
    private const string EndpointStorageKey = "ssh.endpoint.v1";
    private const string PrivateKeyStorageKey = "ssh.private-key.v1";
    private const int MaximumKeySize = 64 * 1024;
    private readonly ISshService ssh;
    private SshEndpoint endpoint;
    private string connectionStatus = "Отключено";
    private string settingsStatus = "";
    private string endpointStatus = "";
    private string connectionLog = "";
    private string passphrase = "";
    private string importPassphrase = "";
    private ServerInfo? serverInfo;
    private bool isBusy;
    private bool isConnecting;

    public string Host { get; set; }
    public string Port { get; set; }
    public string User { get; set; }
    public string Fingerprint { get; set; }
    public string ServerAddress => $"{endpoint.User}@{endpoint.Host}:{endpoint.Port}";
    public string ConnectionStatus => connectionStatus;
    public string ConnectionAction => IsConnecting ? "Подключение…" :
        serverInfo is null ? "Подключиться к серверу" : "Отключиться";
    public Color ConnectionColor => Color.FromArgb(ssh.IsConnected ? "#6EE7D2" : "#B1BDD0");
    public bool HasServerInfo => serverInfo is not null;
    public string ServerName => serverInfo?.HostName ?? "";
    public string ServerKernel => serverInfo is null ? "" : $"Ядро Linux · {serverInfo.Kernel}";
    public string ServerUptime => (telemetry is null ? serverInfo?.Uptime : telemetry.Uptime) is TimeSpan uptime
        ? $"Время работы · {uptime.Days} д. {uptime.Hours} ч. {uptime.Minutes} мин. {uptime.Seconds} с."
        : "Время работы недоступно";
    public bool CanEnterPassphrase => !isBusy && !HasServerInfo;
    public string SettingsStatus => settingsStatus;
    public string EndpointStatus => endpointStatus;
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
    public Command SaveSettingsCommand { get; }
    public Command ImportKeyCommand { get; }
    public Command RemoveKeyCommand { get; }

    public DashboardViewModel(ISshService ssh)
    {
        this.ssh = ssh;
        endpoint = LoadEndpoint();
        (Host, Port, User, Fingerprint) = (endpoint.Host, endpoint.Port.ToString(CultureInfo.InvariantCulture),
            endpoint.User, endpoint.Fingerprint);
        RefreshMetricsCommand = new Command(RequestRefresh, CanRefreshMetrics);
        ToggleConnectionLogCommand = new Command(ToggleConnectionLog);

        ToggleConnectionCommand = new Command(async () => await RunAsync(ToggleConnectionAsync, ShowConnectionError), () => !isBusy);
        SaveSettingsCommand = new Command(async () => await RunAsync(SaveSettingsAsync, SetEndpointStatus), () => !isBusy);
        ImportKeyCommand = new Command(async () => await RunAsync(ImportKeyAsync, SetSettingsStatus), () => !isBusy);
        RemoveKeyCommand = new Command(async () => await RunAsync(RemoveKeyAsync, SetSettingsStatus), () => !isBusy);
    }

    private async Task ToggleConnectionAsync()
    {
        string secret = Passphrase;
        Passphrase = "";
        if (serverInfo is not null)
        {
            await DisconnectAsync();
            AddConnectionLog("Результат: соединение закрыто.");
            return;
        }

        connectionLog = "";
        SetConnectionStatus("Подключение…");
        isConnecting = true;
        Notify(nameof(IsConnecting));
        Notify(nameof(ConnectionAction));
        byte[]? bytes = null;
        try
        {
            AddConnectionLog("Проверка настроек адреса, порта и пользователя.");
            ValidateEndpoint(endpoint.Host, endpoint.Port, endpoint.User);
            bool hasTrustedFingerprint = IsValidFingerprint(endpoint.Fingerprint);
            AddConnectionLog(hasTrustedFingerprint
                ? "Настройки и доверенный отпечаток найдены."
                : "Доверенный отпечаток отсутствует или имеет неверный формат. Сетевое подключение заблокировано.");
            AddConnectionLog("Загрузка приватного ключа из защищённого хранилища.");
            try
            {
                bytes = await LoadPrivateKeyAsync();
            }
            catch (SshUserException error) when (!hasTrustedFingerprint)
            {
                AddConnectionLog($"Ошибка хранилища: {error.Message}");
            }
            if (!hasTrustedFingerprint)
            {
                if (bytes is not null)
                    AddConnectionLog("Ключ загружен из защищённого хранилища.");
                throw new SshUserException("В настройках сохраните доверенный отпечаток ключа сервера Ed25519 (SHA256:…).");
            }
            if (bytes is null)
                throw new SshUserException("Не удалось загрузить приватный ключ из защищённого хранилища.");

            AddConnectionLog("Ключ загружен. Проверяем формат и парольную фразу, если она нужна.");
            // Progress передаёт события SSH.NET в поток интерфейса.
            var progress = new Progress<string>(AddConnectionLog);
            serverInfo = await ssh.ConnectAsync(endpoint, bytes, secret, progress);
            SetConnectionStatus("Подключено по SSH");
            AddConnectionLog("Результат: соединение установлено, сведения о сервере получены.");
            RefreshSession();
            StartMonitoring();
        }
        finally
        {
            if (bytes is not null)
                CryptographicOperations.ZeroMemory(bytes);
            isConnecting = false;
            Notify(nameof(IsConnecting));
            Notify(nameof(ConnectionAction));
        }
    }

    private async Task SaveSettingsAsync()
    {
        string host = Host?.Trim() ?? "";
        string user = User?.Trim() ?? "";
        string fingerprint = Fingerprint?.Trim().TrimEnd('=') ?? "";

        int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out int port);
        ValidateEndpoint(host, port, user);
        if (!IsValidFingerprint(fingerprint))
            throw new SshUserException("Введите отпечаток SSH в формате SHA256:…");

        var updated = new SshEndpoint(host, port, user, fingerprint);
        bool changed = updated != endpoint;
        if (updated != endpoint && serverInfo is not null)
            await DisconnectAsync();

        Preferences.Default.Set(EndpointStorageKey, JsonSerializer.Serialize(updated));
        endpoint = updated;
        if (changed)
            SftpProfileChanged?.Invoke();
        Notify(nameof(ServerAddress));
        SetEndpointStatus("Настройки сохранены.");
    }

    private static void ValidateEndpoint(string? host, int port, string? user)
    {
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown && !IPAddress.TryParse(host, out _))
            throw new SshUserException("Введите IP-адрес или DNS-имя сервера в настройках.");
        if (port is < 1 or > 65535)
            throw new SshUserException("Введите порт от 1 до 65535 в настройках.");
        if (string.IsNullOrEmpty(user) || user.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new SshUserException("Введите имя пользователя Ubuntu в настройках.");
    }

    private static async Task<byte[]> LoadPrivateKeyAsync()
    {
        string? encoded;
        try
        {
            encoded = await SecureStorage.Default.GetAsync(PrivateKeyStorageKey);
        }
        catch (Exception)
        {
            throw new SshUserException("Не удалось открыть защищённое хранилище Android. Импортируйте ключ заново в настройках.");
        }

        if (string.IsNullOrEmpty(encoded))
            throw new SshUserException("Ключ в защищённом хранилище отсутствует. Импортируйте приватный ключ Ed25519 в настройках.");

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
        throw new SshUserException("Сохранённый ключ не удалось прочитать. Импортируйте его заново в настройках.");
    }

    internal event Action? SftpProfileChanged;

    internal async Task ConnectSftpAsync(ISftpService service, string? phrase, CancellationToken token)
    {
        var saved = endpoint;
        ValidateEndpoint(saved.Host, saved.Port, saved.User);
        if (!IsValidFingerprint(saved.Fingerprint))
            throw new SshUserException("Сохраните доверенный отпечаток SSH в настройках.");
        byte[] key = await LoadPrivateKeyAsync();
        try
        {
            await service.ConnectAsync(saved, key, phrase, token);
            token.ThrowIfCancellationRequested();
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
                throw new SshUserException("Выберите непустой файл SSH-ключа размером до 64 КБ.");

            key = buffer[..size];
            using var parsed = await Task.Run(() => SshService.ReadKey(key, secret));

            // Храним исходный файл ключа в SecureStorage, включая его шифрование, если оно было.
            await SecureStorage.Default.SetAsync(PrivateKeyStorageKey, Convert.ToBase64String(key));
            SftpProfileChanged?.Invoke();
            SetSettingsStatus("Приватный ключ Ed25519 сохранён.");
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
            ?? throw new SshUserException("Откройте приложение, чтобы выбрать файл ключа.");
        return await activity.OpenPrivateKeyAsync();
#else
        var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Выберите приватный ключ Ed25519" });
        return file is null ? null : await file.OpenReadAsync();
#endif
    }

    private async Task RemoveKeyAsync()
    {
        ImportPassphrase = "";
        Passphrase = "";
        if (serverInfo is not null)
            await DisconnectAsync();
        SecureStorage.Default.Remove(PrivateKeyStorageKey);
        SftpProfileChanged?.Invoke();
        SetSettingsStatus("Приватный ключ удалён из приложения.");
    }

    private async Task DisconnectAsync()
    {
        serverInfo = null;
        if (monitoringCancellation is { } cancellation)
            await cancellation.CancelAsync();
        await monitoringTask;
        await ssh.DisconnectAsync();
        ResetTelemetry("Подключитесь к серверу, чтобы получить показатели.");
        SetConnectionStatus("Отключено");
        RefreshSession();
    }

    // Все команды выполняются по очереди. Технические исключения и секреты в интерфейс и журналы не выводятся.
    private async Task RunAsync(Func<Task> action, Action<string> setStatus)
    {
        if (isBusy)
            return;
        SetBusy(true);
        try
        {
            await action();
        }
        catch (SshUserException error)
        {
            setStatus(error.Message);
        }
        catch (Exception)
        {
            setStatus("Операцию выполнить не удалось. Проверьте настройки подключения или доступ к файлу ключа.");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static SshEndpoint LoadEndpoint()
    {
        string saved = Preferences.Default.Get(EndpointStorageKey, "");
        if (saved.Length > 0)
        {
            try
            {
                if (JsonSerializer.Deserialize<SshEndpoint>(saved) is { Host: not null, User: not null, Fingerprint: not null } settings)
                    return settings;
            }
            catch (JsonException)
            {
                // При повреждении локальной записи применяем начальные настройки.
            }
        }

        return new SshEndpoint("100.102.252.116", 22, "roman", "");
    }

    private static bool IsValidFingerprint(string? value)
    {
        if (value is null || !value.StartsWith("SHA256:", StringComparison.Ordinal) || value.Length != 50)
            return false;
        Span<byte> hash = stackalloc byte[32];
        return Convert.TryFromBase64String(value[7..] + "=", hash, out int length) && length == hash.Length;
    }

    private void SetBusy(bool value)
    {
        isBusy = value;
        ToggleConnectionCommand.ChangeCanExecute();
        SaveSettingsCommand.ChangeCanExecute();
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

    private void SetEndpointStatus(string value)
    {
        endpointStatus = value;
        Notify(nameof(EndpointStatus));
    }

    private void ShowConnectionError(string message)
    {
        SetConnectionStatus(message);
        AddConnectionLog($"Ошибка: {message}");
        if (!IsConnectionLogExpanded)
            ToggleConnectionLog();
    }

    private void AddConnectionLog(string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss}  {message}";
        connectionLog = connectionLog.Length == 0 ? line : connectionLog + Environment.NewLine + line;
        Notify(nameof(ConnectionLog));
        Notify(nameof(HasConnectionLog));
    }

    private void Notify([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(property));
}
