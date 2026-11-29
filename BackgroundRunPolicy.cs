namespace PocketAdmin;

// Пауза живёт только в процессе. Разрешение профиля по-прежнему хранится отдельно.
internal sealed class BackgroundRunPolicy
{
    internal bool Paused { get; private set; }
    internal void Pause() => Paused = true;
    internal void Resume() => Paused = false;
    internal bool CanStart(bool allowed, bool interactive, bool explicitResume = false) =>
        allowed && interactive && (!Paused || explicitResume);
}
