using System.Text.Json;

namespace PocketAdmin;

internal enum DockerAvailability { Ready, Missing, EngineUnavailable, PermissionDenied, Failed }
internal enum DockerState { Running, Stopped, Created, Restarting, Paused, Error, Dead, Other }

internal sealed record DockerContainer(string Name, string Id, string Image, DockerState State,
    string Status, string Health, string Ports);

internal sealed record DockerSnapshot(DockerAvailability Availability, string Version,
    IReadOnlyList<DockerContainer> Containers);

internal interface IDockerService
{
    Task<DockerSnapshot> ReadAsync(CancellationToken token);
}

internal sealed class DockerService(Func<IRemoteCommandSession> openSession) : IDockerService
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private const string Locale = "export LC_ALL=C; ";
    private const string List = "docker container ls --all --no-trunc --format '{{json .}}'";

    public async Task<DockerSnapshot> ReadAsync(CancellationToken token)
    {
        var session = openSession();
        var client = await session.ExecuteAsync(Locale +
            "command -v docker >/dev/null 2>&1 || exit 127; docker --version", Timeout, 4096, token);
        if (client.ExitStatus == 127) return new(DockerAvailability.Missing, "", []);
        if (client.ExitStatus != 0 || client.Truncated) return new(Classify(client), "", []);

        string version = client.Output.Trim();
        var result = await session.ExecuteAsync(Locale + List, Timeout, 512 * 1024, token);
        if (result.ExitStatus != 0 || result.Truncated) return new(Classify(result), version, []);
        try
        {
            var containers = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Parse).ToArray();
            return new(DockerAvailability.Ready, version, containers);
        }
        catch (JsonException)
        {
            return new(DockerAvailability.Failed, version, []);
        }
    }

    private static DockerAvailability Classify(RemoteCommandResult result)
    {
        if (result.ExitStatus == 126 || result.Error.Contains("permission denied", StringComparison.OrdinalIgnoreCase) ||
            result.Error.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
            result.Error.Contains("authorization denied", StringComparison.OrdinalIgnoreCase))
            return DockerAvailability.PermissionDenied;
        if (result.Error.Contains("cannot connect", StringComparison.OrdinalIgnoreCase) ||
            result.Error.Contains("connection refused", StringComparison.OrdinalIgnoreCase) ||
            result.Error.Contains("error during connect", StringComparison.OrdinalIgnoreCase) ||
            result.Error.Contains("no such host", StringComparison.OrdinalIgnoreCase) ||
            result.Error.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase))
            return DockerAvailability.EngineUnavailable;
        return DockerAvailability.Failed;
    }

    private static DockerContainer Parse(string line)
    {
        using var json = JsonDocument.Parse(line);
        var item = json.RootElement;
        if (item.ValueKind != JsonValueKind.Object)
            throw new JsonException();
        string Field(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
        var id = Field("ID");
        if (id.Length == 0) throw new JsonException();
        var status = Field("Status");
        var health = Field("HealthStatus").ToLowerInvariant();
        if (health.Length == 0)
            health = new[] { "unhealthy", "healthy", "starting" }
                .FirstOrDefault(name => status.Contains($"({name})", StringComparison.OrdinalIgnoreCase) ||
                    status.Contains($"(health: {name})", StringComparison.OrdinalIgnoreCase)) ?? "";
        var state = Field("State").ToLowerInvariant() switch
        {
            "running" => DockerState.Running,
            "exited" => DockerState.Stopped,
            "created" => DockerState.Created,
            "restarting" => DockerState.Restarting,
            "paused" => DockerState.Paused,
            "dead" => DockerState.Dead,
            "error" => DockerState.Error,
            _ => DockerState.Other
        };
        var ports = Field("Ports").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(port => port.Contains("->", StringComparison.Ordinal));
        return new(Field("Names"), id[..Math.Min(id.Length, 12)], Field("Image"), state,
            status, health, string.Join(", ", ports));
    }
}
