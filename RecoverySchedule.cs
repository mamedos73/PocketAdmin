namespace PocketAdmin;

internal enum RecoveryStage { None, NetworkUnavailable, WaitingForServer, Reconnecting, AuthenticationRequired, Stopped }

internal static class RecoverySchedule
{
    internal static TimeSpan Delay(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(120, 5 << Math.Clamp(attempts - 1, 0, 5)));

    internal static bool IsOverlayAddress(string host)
    {
        if (host.TrimEnd('.').EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)) return true;
        if (!System.Net.IPAddress.TryParse(host, out var address)) return false;
        byte[] bytes = address.GetAddressBytes();
        return bytes.Length == 4 ? bytes[0] == 100 && (bytes[1] & 0xC0) == 64
            : bytes.AsSpan(0, 6).SequenceEqual(new byte[] { 0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0 });
    }
}
