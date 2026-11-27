namespace PocketAdmin;

internal sealed class MauiProfileStorage : IProfileStorage
{
    public string? Read(string name) => Preferences.Default.ContainsKey(name) ? Preferences.Default.Get(name, "") : null;
    public void Write(string name, string value) => Preferences.Default.Set(name, value);
    public Task<string?> ReadSecretAsync(string name) => SecureStorage.Default.GetAsync(name);
    public Task WriteSecretAsync(string name, string value) => SecureStorage.Default.SetAsync(name, value);
    public void RemoveSecret(string name) => SecureStorage.Default.Remove(name);
}
