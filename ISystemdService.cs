namespace PocketAdmin;

public enum SystemdAction { Start, Stop, Restart, Enable, Disable }

public sealed record SystemdUnit(string Name, string Description, string ActiveState, string SubState,
    string LoadState, string UnitFileState)
{
    public string StateLine => $"ActiveState: {ActiveState} · SubState: {SubState}";
    public string PolicyLine => $"LoadState: {LoadState} · UnitFileState: {UnitFileState}";
}

public sealed record SystemdDetails(SystemdUnit Unit, long? Pid, string? Started, ulong? CpuNanoseconds,
    ulong? MemoryBytes, ulong? Tasks, string? ProtectedReason);

public interface ISystemdService
{
    bool IsConnected { get; }
    bool ReadOnly { get; set; }
    Task<IReadOnlyList<SystemdUnit>> ListAsync(CancellationToken token);
    Task<SystemdDetails> ReadDetailsAsync(string name, CancellationToken token);
    Task<string> ReadJournalAsync(string name, CancellationToken token);
    Task ApplyAsync(string name, SystemdAction action, bool confirmed, CancellationToken token);
}
