namespace PocketAdmin;

internal static class AppSecurity
{
    private static object? owner;
    private static Func<bool>? allowed;
    private static Func<bool>? isLocked;
    private static Func<string, Task<bool>>? authenticate;
    internal static bool CanInteract => allowed?.Invoke() ?? !OperatingSystem.IsAndroid();
    internal static bool IsLocked => isLocked?.Invoke() ?? OperatingSystem.IsAndroid();
    internal static bool AllowsBackgroundTransport => !IsLocked || ReadOptions(true).AllowsTransport(locked: true);
    internal static event Action? Locked;
    internal static event Action? Unlocked;
    internal static event Func<string, Task>? DisconnectRequested;
    private static readonly Dictionary<Guid, string> SessionClosures = new();
    internal static string? SessionClosure(Guid id) => SessionClosures.GetValueOrDefault(id);
    internal static void RecordSessionClosure(Guid id, string cause) => SessionClosures[id] = cause;
    internal static void ClearSessionClosure(Guid id) => SessionClosures.Remove(id);

    internal static void Attach(object caller, Func<bool> allow, Func<bool> locked, Func<string, Task<bool>> auth)
    {
        owner = caller;
        allowed = allow;
        isLocked = locked;
        authenticate = auth;
    }

    internal static void Detach(object caller)
    {
        if (!ReferenceEquals(owner, caller)) return;
        allowed = null;
        isLocked = null;
        authenticate = null;
        owner = null;
    }

    internal static void LockSessions() => Locked?.Invoke();
    internal static void UnlockSessions() => Unlocked?.Invoke();

    internal static Task DisconnectAllAsync() => DisconnectAllAsync(UiText.Get("Экстренное отключение по запросу пользователя."));

    internal static async Task DisconnectAllAsync(string reason)
    {
        if (DisconnectRequested is { } handlers)
            await Task.WhenAll(handlers.GetInvocationList().Cast<Func<string, Task>>().Select(handler => handler(reason)));
    }

    internal static async Task<bool> ConfirmAsync(string title) =>
        CanInteract && authenticate is not null && await authenticate(title) && CanInteract;

    internal static void Demand()
    {
        if (!CanInteract)
            throw new OperationCanceledException();
    }

    internal static SecurityOptions ReadOptions(bool defaultEnabled) => new(
        Preferences.Default.Get("secure-app", defaultEnabled),
        Preferences.Default.Get("secure-delay", 30),
        Preferences.Default.Get("secure-screen-off", true),
        Preferences.Default.Get("secure-capture", false),
        Preferences.Default.Get("secure-disconnect", true));

    internal static void SaveOptions(SecurityOptions options)
    {
        Preferences.Default.Set("secure-app", options.Enabled);
        Preferences.Default.Set("secure-delay", options.DelaySeconds);
        Preferences.Default.Set("secure-screen-off", options.LockOnScreenOff);
        Preferences.Default.Set("secure-capture", options.SecureScreens);
        Preferences.Default.Set("secure-disconnect", options.Disconnect);
    }
}
