namespace PocketAdmin;

internal sealed class DockerViewModel(Guid profileId, string profileName, IDockerService service)
{
    internal Guid ProfileId { get; } = profileId;
    internal string ProfileName { get; } = profileName;
    internal bool Available { get; private set; }
    internal event Action? AvailabilityChanged;

    internal void SetAvailable(bool value)
    {
        if (Available == value) return;
        Available = value;
        AvailabilityChanged?.Invoke();
    }

    internal Task<DockerSnapshot> RefreshAsync(CancellationToken token) => service.ReadAsync(token);
}
