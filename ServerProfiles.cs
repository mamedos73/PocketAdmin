using System.Net;
using System.Text.Json;

namespace PocketAdmin;

public sealed record ServerProfile(Guid Id, string Name, string Host, int Port, string User,
    string Fingerprint, bool FingerprintTrusted, DateTimeOffset? LastConnected = null)
{
    public string Address => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    internal SshEndpoint Endpoint => new(Host, Port, User, FingerprintTrusted ? Fingerprint : "");
}

public interface IServerProfileService
{
    IReadOnlyList<ServerProfile> Profiles { get; }
    Guid? ActiveId { get; }
    void Select(Guid id);
    ServerProfile Save(ServerProfile profile);
    void MarkConnected(Guid id, SshEndpoint endpoint);
    void Remove(Guid id);
    string Export();
    int Import(string json);
    Task<string?> ReadKeyAsync(Guid id);
    Task WriteKeyAsync(Guid id, string encodedKey);
    void RemoveKey(Guid id);
}

internal interface IProfileStorage
{
    string? Read(string name);
    void Write(string name, string value);
    Task<string?> ReadSecretAsync(string name);
    Task WriteSecretAsync(string name, string value);
    void RemoveSecret(string name);
}

internal sealed class ServerProfileService : IServerProfileService
{
    internal const string StoreKey = "server.profiles.v1";
    internal const string LegacyEndpointKey = "ssh.endpoint.v1";
    internal const string LegacyKey = "ssh.private-key.v1";
    internal static readonly Guid LegacyId = Guid.Parse("13f433bb-03fb-48ae-9d49-50d384ac8226");
    private const int Limit = 100;
    internal const int MaximumJsonLength = 256 * 1024;
    private readonly IProfileStorage storage;
    private State state;
    internal string? StorageError { get; }

    internal ServerProfileService(IProfileStorage storage)
    {
        this.storage = storage;
        var saved = storage.Read(StoreKey);
        if (saved is not null)
        {
            state = new State([], null);
            try
            {
                if (JsonSerializer.Deserialize<State>(saved) is { Profiles: not null } loaded &&
                    loaded.Profiles.All(p => p is not null && p.Id != Guid.Empty) &&
                    loaded.Profiles.Select(p => p.Id).Distinct().Count() == loaded.Profiles.Count)
                    state = loaded;
                else
                    StorageError = UiText.Get("Список профилей повреждён. Исходная запись сохранена.");
            }
            catch (JsonException) { StorageError = UiText.Get("Список профилей повреждён. Исходная запись сохранена."); }
            return;
        }
        state = new State([], null);
        if (storage.Read(LegacyEndpointKey) is not { Length: > 0 } legacy)
            return;
        try
        {
            if (JsonSerializer.Deserialize<SshEndpoint>(legacy) is { Host: not null, User: not null, Fingerprint: not null } endpoint)
            {
                // Первый профиль сразу ссылается на старый слот SecureStorage. Ключ не копируется в Preferences.
                var profile = new ServerProfile(LegacyId, "Ubuntu", endpoint.Host, endpoint.Port,
                    endpoint.User, endpoint.Fingerprint, IsFingerprint(endpoint.Fingerprint));
                Commit(new State([profile], profile.Id));
            }
        }
        catch (JsonException) { /* Повреждённая старая запись остаётся доступной для восстановления. */ }
    }

    public IReadOnlyList<ServerProfile> Profiles => state.Profiles.AsReadOnly();
    public Guid? ActiveId => state.Active;

    public void Select(Guid id)
    {
        Require(id);
        if (state.Active != id)
            Commit(state with { Active = id });
    }

    public ServerProfile Save(ServerProfile profile)
    {
        var checkedProfile = Validate(profile);
        var next = state.Profiles.ToList();
        int index = next.FindIndex(p => p.Id == checkedProfile.Id);
        if (index < 0)
        {
            if (next.Count >= Limit)
                throw new SshUserException(UiText.Format("Можно сохранять до {0} серверов.", Limit));
            checkedProfile = checkedProfile with { FingerprintTrusted = false, LastConnected = null };
            next.Add(checkedProfile);
        }
        else
        {
            var previous = next[index];
            bool sameTarget = SameTarget(previous, checkedProfile);
            // Любое новое значение отпечатка подтверждается отдельно после проверки сервера.
            checkedProfile = checkedProfile with
            {
                FingerprintTrusted = sameTarget && previous.FingerprintTrusted &&
                    previous.Fingerprint == checkedProfile.Fingerprint,
                LastConnected = sameTarget && previous.User == checkedProfile.User ? previous.LastConnected : null
            };
            next[index] = checkedProfile;
        }
        Commit(new State(next, state.Active ?? checkedProfile.Id));
        return checkedProfile;
    }

    internal async Task<ServerProfile> SaveWithKeyAsync(ServerProfile draft, string encodedKey, Action authorize)
    {
        var checkedProfile = Validate(draft);
        string name = KeyName(checkedProfile.Id);
        string? previous = await storage.ReadSecretAsync(name);
        authorize();
        try
        {
            await storage.WriteSecretAsync(name, encodedKey);
            authorize();
            return Save(checkedProfile);
        }
        catch
        {
            if (previous is null)
                storage.RemoveSecret(name);
            else
                await storage.WriteSecretAsync(name, previous);
            throw;
        }
    }

    internal ServerProfile Trust(Guid id, string host, int port, string fingerprint)
    {
        var profile = Require(id);
        if (!string.Equals(profile.Host, host, StringComparison.OrdinalIgnoreCase) ||
            profile.Port != port || !IsFingerprint(fingerprint))
            throw new SshUserException(UiText.Get("Адрес или порт изменился. Проверьте отпечаток заново."));
        var updated = profile with { Fingerprint = fingerprint, FingerprintTrusted = true };
        Commit(state with { Profiles = state.Profiles.Select(p => p.Id == id ? updated : p).ToList() });
        return updated;
    }

    public void MarkConnected(Guid id, SshEndpoint endpoint)
    {
        var profile = state.Profiles.FirstOrDefault(item => item.Id == id);
        if (profile is null || profile.Endpoint != endpoint)
            return;
        var updated = profile with { LastConnected = DateTimeOffset.UtcNow };
        Commit(state with { Profiles = state.Profiles.Select(p => p.Id == id ? updated : p).ToList() });
    }

    public void Remove(Guid id)
    {
        Require(id);
        // Сначала убираем ключ. Если защищённое хранилище недоступно, профиль остаётся.
        storage.RemoveSecret(KeyName(id));
        var next = state.Profiles.Where(p => p.Id != id).ToList();
        Commit(new State(next, state.Active == id ? next.FirstOrDefault()?.Id : state.Active));
    }

    public string Export() => JsonSerializer.Serialize(new Exchange(1, state.Profiles
        .Select(p => new ProfileRow(p.Name, p.Host, p.Port, p.User, p.Fingerprint)).ToList()),
        new JsonSerializerOptions { WriteIndented = true });

    public int Import(string json)
    {
        if (json.Length > MaximumJsonLength)
            throw new SshUserException(UiText.Get("JSON превышает допустимый размер."));
        Exchange? document;
        try { document = JsonSerializer.Deserialize<Exchange>(json); }
        catch (JsonException) { throw new SshUserException(UiText.Get("Не удалось прочитать JSON профилей.")); }
        if (document is not { Version: 1, Profiles: not null } || document.Profiles.Count > Limit - state.Profiles.Count)
            throw new SshUserException(UiText.Get("Версия файла не поддерживается или превышен лимит профилей."));
        var imported = document.Profiles.Select(row => row is null
            ? throw new SshUserException(UiText.Get("В JSON есть пустой профиль."))
            : Validate(new ServerProfile(Guid.NewGuid(), row.Name, row.Host, row.Port, row.User, row.Fingerprint, false))).ToList();
        var next = state.Profiles.Concat(imported).ToList();
        Commit(new State(next, state.Active ?? next.FirstOrDefault()?.Id));
        return imported.Count;
    }

    public Task<string?> ReadKeyAsync(Guid id) { Require(id); return storage.ReadSecretAsync(KeyName(id)); }
    public Task WriteKeyAsync(Guid id, string encodedKey) { Require(id); return storage.WriteSecretAsync(KeyName(id), encodedKey); }
    public void RemoveKey(Guid id) { Require(id); storage.RemoveSecret(KeyName(id)); }

    internal static bool SameTarget(ServerProfile left, ServerProfile right) =>
        string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;

    internal static bool IsFingerprint(string? value)
    {
        if (value is null || value.Length != 50 || !value.StartsWith("SHA256:", StringComparison.Ordinal))
            return false;
        Span<byte> hash = stackalloc byte[32];
        return Convert.TryFromBase64String(value[7..] + "=", hash, out int count) && count == hash.Length;
    }

    private static ServerProfile Validate(ServerProfile profile)
    {
        string host = profile.Host?.Trim() ?? "";
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];
        if (IPAddress.TryParse(host, out var ip))
            host = ip.ToString();
        else if (Uri.CheckHostName(host) != UriHostNameType.Dns || host.Length > 253)
            throw new SshUserException(UiText.Get("Укажите IPv4, IPv6 или DNS-имя сервера."));
        string name = profile.Name?.Trim() ?? "";
        string user = profile.User?.Trim() ?? "";
        string fingerprint = profile.Fingerprint?.Trim().TrimEnd('=') ?? "";
        if (profile.Id == Guid.Empty || name.Length is < 1 or > 80 || name.Any(char.IsControl))
            throw new SshUserException(UiText.Get("Укажите название сервера до 80 символов."));
        if (profile.Port is < 1 or > 65535)
            throw new SshUserException(UiText.Get("Укажите порт от 1 до 65535."));
        if (user.Length is < 1 or > 128 || user.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new SshUserException(UiText.Get("Укажите имя пользователя SSH без пробелов."));
        if (fingerprint.Length > 0 && !IsFingerprint(fingerprint))
            throw new SshUserException(UiText.Get("Укажите отпечаток Ed25519 в формате SHA256:… или оставьте поле пустым."));
        return profile with { Name = name, Host = host, User = user, Fingerprint = fingerprint };
    }

    private ServerProfile Require(Guid id) =>
        state.Profiles.FirstOrDefault(p => p.Id == id) ?? throw new SshUserException(UiText.Get("Профиль больше не существует."));

    private void Commit(State next)
    {
        if (StorageError is { } error)
            throw new SshUserException(error);
        storage.Write(StoreKey, JsonSerializer.Serialize(next));
        state = next;
    }

    private static string KeyName(Guid id) => id == LegacyId ? LegacyKey : $"server.key.{id:N}";
    private sealed record State(List<ServerProfile> Profiles, Guid? Active);
    private sealed record Exchange(int Version, List<ProfileRow> Profiles);
    private sealed record ProfileRow(string Name, string Host, int Port, string User, string Fingerprint);
}
