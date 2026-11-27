namespace PocketAdmin;

internal static class AppSecurity
{
    private static object? owner;
    private static Func<bool>? allowed;
    private static Func<bool>? isLocked;
    private static Func<string, Task<bool>>? authenticate;
    internal static bool CanInteract => allowed?.Invoke() ?? !OperatingSystem.IsAndroid();
    internal static bool IsLocked => isLocked?.Invoke() == true;
    internal static event Action? Locked;
    internal static event Action? Unlocked;
    internal static event Func<Task>? DisconnectRequested;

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

    internal static async Task DisconnectAllAsync()
    {
        if (DisconnectRequested is { } handlers)
            await Task.WhenAll(handlers.GetInvocationList().Cast<Func<Task>>().Select(handler => handler()));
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
