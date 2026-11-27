namespace PocketAdmin;

internal sealed record SecurityOptions(bool Enabled, int DelaySeconds, bool LockOnScreenOff, bool SecureScreens, bool Disconnect)
{
    internal bool AllowsTransport(bool locked) => !locked || !Disconnect;
    internal static IReadOnlyList<int> Delays { get; } = [0, 30, 60, 300, 900];
}

internal sealed class SecurityPolicy(bool locked)
{
    private long? backgroundSince;
    private bool suspended;
    private bool locked = locked;
    private long generation;
    internal bool Locked => locked;
    internal bool CanInteract => !locked && !suspended;
    internal long Generation => generation;

    internal void Suspend(long now)
    {
        suspended = true;
        backgroundSince ??= now;
    }

    internal bool Evaluate(SecurityOptions options, long now, bool screenOff = false)
    {
        if (options.Enabled && ((screenOff && options.LockOnScreenOff) ||
            (backgroundSince is long since && now - since >= options.DelaySeconds * 1000L)))
            return Lock();
        return false;
    }

    internal void Resume()
    {
        suspended = false;
        backgroundSince = null;
    }

    internal bool Lock()
    {
        if (locked) return false;
        locked = true;
        generation++;
        return true;
    }

    internal bool CompleteAuthentication(long requestGeneration, bool success)
    {
        if (!success || suspended || requestGeneration != generation)
            return false;
        locked = false;
        generation++;
        return true;
    }
}
