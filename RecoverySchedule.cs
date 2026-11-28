namespace PocketAdmin;

internal enum RecoveryStage { None, NetworkUnavailable, WaitingForServer, Reconnecting, AuthenticationRequired, Stopped }

internal static class RecoverySchedule
{
    internal static TimeSpan Delay(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(120, 5 << Math.Clamp(attempts - 1, 0, 5)));
}
