namespace PocketAdmin;

// Ручное выключение действует до нового процесса или успешного входа по SSH.
internal sealed class BackgroundRunPolicy
{
    internal bool Enabled { get; private set; } = true;
    internal void SetEnabled(bool enabled) => Enabled = enabled;
    internal bool CanStart(bool authenticated, bool interactive) => Enabled && authenticated && interactive;
}
