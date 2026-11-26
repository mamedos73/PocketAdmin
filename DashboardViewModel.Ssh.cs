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
    private string passphrase = "";
    private string importPassphrase = "";
    private ServerInfo? serverInfo;
    private bool isBusy;

    public string Host { get; set; }
    public string Port { get; set; }
    public string User { get; set; }
    public string Fingerprint { get; set; }
    public string ServerAddress => $"{endpoint.User}@{endpoint.Host}:{endpoint.Port}";
    public string ConnectionStatus => connectionStatus;
    public string ConnectionAction => serverInfo is null ? "Подключиться к серверу" : "Отключиться";
    public Color ConnectionColor => Color.FromArgb(ssh.IsConnected ? "#6EE7D2" : "#B1BDD0");
    public bool HasServerInfo => serverInfo is not null;
    public string ServerName => serverInfo?.HostName ?? "";
    public string ServerKernel => serverInfo is null ? "" : $"Ядро Linux · {serverInfo.Kernel}";
    public string ServerUptime => serverInfo is null ? "" :
        $"Время работы · {serverInfo.Uptime.Days} д. {serverInfo.Uptime.Hours} ч. {serverInfo.Uptime.Minutes} мин.";
    public bool CanEnterPassphrase => !isBusy && !HasServerInfo;
    public string SettingsStatus => settingsStatus;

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

        ToggleConnectionCommand = new Command(async () => await RunAsync(ToggleConnectionAsync, SetConnectionStatus), () => !isBusy);
        SaveSettingsCommand = new Command(async () => await RunAsync(SaveSettingsAsync, SetSettingsStatus), () => !isBusy);
        ImportKeyCommand = new Command(async () => await RunAsync(ImportKeyAsync, SetSettingsStatus), () => !isBusy);
        RemoveKeyCommand = new Command(async () => await RunAsync(RemoveKeyAsync, SetSettingsStatus), () => !isBusy);
    }

    private async Task ToggleConnectionAsync()
    {
        string secret = Passphrase;
        Passphrase = "";
        if (ssh.IsConnected)
        {
            await DisconnectAsync();
            return;
        }

        serverInfo = null;
        RefreshSession();
        if (string.IsNullOrEmpty(endpoint.Fingerprint))
            throw new SshUserException("Сохраните проверенный отпечаток сервера в настройках.");

        SetConnectionStatus("Подключение…");
        string? encoded = await SecureStorage.Default.GetAsync(PrivateKeyStorageKey);
        if (encoded is null)
            throw new SshUserException("Импортируйте приватный ключ Ed25519 в настройках.");

        byte[] bytes = Convert.FromBase64String(encoded);
        try
        {
            serverInfo = await ssh.ConnectAsync(endpoint, bytes, secret);
            SetConnectionStatus("Подключено по SSH");
            RefreshSession();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task SaveSettingsAsync()
    {
        string host = Host.Trim();
        string user = User.Trim();
        string fingerprint = Fingerprint.Trim().TrimEnd('=');

        if (Uri.CheckHostName(host) == UriHostNameType.Unknown && !IPAddress.TryParse(host, out _))
            throw new SshUserException("Введите IP-адрес или DNS-имя сервера.");
        if (!int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new SshUserException("Введите порт от 1 до 65535.");
        if (string.IsNullOrEmpty(user) || user.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new SshUserException("Введите имя пользователя Ubuntu.");
        if (!IsValidFingerprint(fingerprint))
            throw new SshUserException("Введите отпечаток SSH в формате SHA256:…");

        var updated = new SshEndpoint(host, port, user, fingerprint);
        if (updated != endpoint && serverInfo is not null)
            await DisconnectAsync();

        Preferences.Default.Set(EndpointStorageKey, JsonSerializer.Serialize(updated));
        endpoint = updated;
        Notify(nameof(ServerAddress));
        SetSettingsStatus("Настройки сохранены.");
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
        SetSettingsStatus("Приватный ключ удалён из приложения.");
    }

    private async Task DisconnectAsync()
    {
        await ssh.DisconnectAsync();
        serverInfo = null;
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
                if (JsonSerializer.Deserialize<SshEndpoint>(saved) is { } settings)
                    return settings;
            }
            catch (JsonException)
            {
                // При повреждении локальной записи применяем начальные настройки.
            }
        }

        return new SshEndpoint("100.102.252.116", 22, "roman", "");
    }

    private static bool IsValidFingerprint(string value)
    {
        if (!value.StartsWith("SHA256:", StringComparison.Ordinal) || value.Length != 50)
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

    private void Notify([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(property));
}
