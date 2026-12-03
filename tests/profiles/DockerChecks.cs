using PocketAdmin;

internal static class DockerChecks
{
    internal static async Task RunAsync()
    {
        var client = new RemoteCommandResult(0, "Docker version 29.0.0\n", "");
        Check((await Read(new(127, "", ""))).Availability == DockerAvailability.Missing, "missing");
        Check((await Read(client, new(1, "", "Cannot connect to the Docker daemon"))).Availability ==
            DockerAvailability.EngineUnavailable, "engine unavailable");
        Check((await Read(client, new(1, "", "permission denied while trying to connect"))).Availability ==
            DockerAvailability.PermissionDenied, "permission denied");
        var empty = await Read(client, new(0, "", ""));
        Check(empty.Availability == DockerAvailability.Ready && empty.Containers.Count == 0 && empty.Version.Contains("29.0.0"),
            "ready, empty and version");
        Check((await Read(client, new(0, "{invalid", ""))).Availability == DockerAvailability.Failed, "malformed JSON");
        Check((await Read(client, new(0, "", "", true))).Availability == DockerAvailability.Failed, "truncated output");
        string[] names = ["running", "exited", "created", "restarting", "paused", "dead", "error", "removing"];
        DockerState[] states = [DockerState.Running, DockerState.Stopped, DockerState.Created, DockerState.Restarting,
            DockerState.Paused, DockerState.Dead, DockerState.Error, DockerState.Other];
        string rows = string.Join("\n", names.Select(state => System.Text.Json.JsonSerializer.Serialize(new
        {
            ID = "0123456789abcdef", State = state, Names = state, Image = "example", Status = "Up 3 hours (unhealthy)",
            Ports = "8080/tcp, [::]:8000->80/tcp"
        })));
        var result = await Read(client, new(0, rows, ""));
        Check(result.Containers.Select(row => row.State).SequenceEqual(states) &&
            result.Containers.All(row => row.Id == "0123456789ab" && row.Health == "unhealthy" &&
                row.Status.Contains("3 hours") && row.Ports == "[::]:8000->80/tcp"), "states, age, health, ports and IDs");

        try
        {
            await new DockerService(() => throw new SshConnectionLostException()).ReadAsync(default);
            throw new Exception("SSH disconnect was not propagated");
        }
        catch (SshConnectionLostException) { }
        await CancelledAsync();
        var time = new DateTimeOffset(2026, 12, 4, 0, 15, 32, TimeSpan.FromHours(1)).AddMilliseconds(125);
        var entry = new ConnectionLogEntry(time, "event");
        Check(entry.Display == "2026-12-04 00:15:32  event" && entry.Timestamp.EqualsExact(time), "log display and precise stored timestamp");
        UiText.Select("en");
        Check(UiText.Get("Нет прав доступа к Docker Engine.") == "Permission to access Docker Engine is denied." &&
            UiText.Get("Ключ выбран для сохранения.") == "Key selected for saving.", "English UI");
        UiText.Select("ru");
        Check(UiText.DockerStatus("Up 3 hours") == "Работает 3 ч" &&
            UiText.Get("Нет прав доступа к Docker Engine.") == "Нет прав доступа к Docker Engine.", "Russian UI");
        UiText.Select("system");
        Console.WriteLine("Docker availability, inventory, SSH loss, cancellation, timestamp and localization passed.");
    }

    private static async Task CancelledAsync()
    {
        using var source = new CancellationTokenSource();
        var service = new DockerService(() => new Fixture(new(0, "", "")));
        source.Cancel();
        try { await service.ReadAsync(source.Token); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Cancellation was not propagated");
    }

    private static Task<DockerSnapshot> Read(RemoteCommandResult first, RemoteCommandResult? second = null) =>
        new DockerService(() => new Fixture(first, second)).ReadAsync(default);

    private sealed class Fixture(RemoteCommandResult first, RemoteCommandResult? second = null) : IRemoteCommandSession
    {
        private int index;
        public Task<RemoteCommandResult> ExecuteAsync(string command, TimeSpan timeout, int outputLimit, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(timeout > TimeSpan.Zero && outputLimit > 0, "bounded command");
            if (index++ == 0 && command.Contains("docker --version", StringComparison.Ordinal))
                return Task.FromResult(first);
            if (second is not null && command.Contains("docker container ls --all", StringComparison.Ordinal))
                return Task.FromResult(second);
            throw new Exception("Unexpected Docker command");
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("Docker check failed: " + name);
    }
}
