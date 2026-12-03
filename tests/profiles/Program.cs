using System.Text;
using System.Text.Json;
using PocketAdmin;

const string trusted = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
var storage = new MemoryStorage();
storage.Data[ServerProfileService.LegacyEndpointKey] = JsonSerializer.Serialize(new SshEndpoint("host.example.ts.net", 2022, "legacy", trusted));
storage.Secrets[ServerProfileService.LegacyKey] = "LEGACY-KEY-SENTINEL";
var profiles = new ServerProfileService(storage);
var prior = profiles.Profiles.Single();
Check(prior.FingerprintTrusted && prior.Fingerprint == trusted && prior.Port == 2022 && prior.Id == profiles.ActiveId, "legacy metadata");
Check(await profiles.ReadKeyAsync(prior.Id) == "LEGACY-KEY-SENTINEL", "legacy secure key preserved");
Check(new ServerProfileService(storage).Profiles.Single().Id == prior.Id, "idempotent migration");

var ipv6 = profiles.Save(new ServerProfile(Guid.NewGuid(), "IPv6", "[2001:0db8::1]", 22, "admin", trusted, true));
Check(ipv6.Host == "2001:db8::1" && !ipv6.FingerprintTrusted && ipv6.Address == "[2001:db8::1]:22", "IPv6 and new trust gate");
await profiles.WriteKeyAsync(ipv6.Id, "ISOLATED-KEY-SENTINEL");
var edited = profiles.Save(prior with { Port = 22 });
Check(!edited.FingerprintTrusted && edited.Endpoint.Fingerprint == "", "new port clears trust");
await Denied(() => Task.FromResult(profiles.Trust(edited.Id, edited.Host, 2022, trusted)));
edited = profiles.Trust(edited.Id, edited.Host, edited.Port, trusted);
Check(edited.FingerprintTrusted && await profiles.ReadKeyAsync(edited.Id) == "LEGACY-KEY-SENTINEL", "independent trust and key");
string json = profiles.Export();
Check(!json.Contains("SENTINEL") && !json.Contains("Password") && !storage.Data.Values.Any(value => value.Contains("SENTINEL")), "neither export nor preferences hold key contents");
var importedStore = new ServerProfileService(new MemoryStorage());
Check(importedStore.Import(json) == 2 && importedStore.Profiles.All(p => !p.FingerprintTrusted && p.LastConnected is null),
    "import allocates untrusted profiles");
Check(importedStore.Profiles.All(p => p.Id != prior.Id && p.Id != ipv6.Id), "import identities are new");
Check(await importedStore.ReadKeyAsync(importedStore.Profiles[0].Id) is null, "import has no key");
profiles.Remove(prior.Id);
Check(await profiles.ReadKeyAsync(ipv6.Id) == "ISOLATED-KEY-SENTINEL" &&
    !storage.Secrets.ContainsKey(ServerProfileService.LegacyKey), "removal touches only the selected key");
Console.WriteLine("Migration, trust changes, key namespaces and JSON checks passed.");

await DockerChecks.RunAsync();
var draft = ipv6 with { Id = Guid.NewGuid(), Name = "Draft" };
int keyCount = storage.Secrets.Count;
await Denied(() => profiles.SaveWithKeyAsync(draft with { Port = 0 }, "DRAFT-SENTINEL", () => { }));
Check(storage.Secrets.Count == keyCount && profiles.Profiles.All(p => p.Id != draft.Id), "invalid draft leaves no key");
int authorization = 0;
try
{
    await profiles.SaveWithKeyAsync(draft, "DRAFT-SENTINEL", () =>
    {
        if (++authorization == 2) throw new OperationCanceledException();
    });
    throw new Exception("Expected cancellation");
}
catch (OperationCanceledException) { }
Check(storage.Secrets.Count == keyCount && profiles.Profiles.All(p => p.Id != draft.Id), "cancelled save rolls back key");
var created = await profiles.SaveWithKeyAsync(draft, "DRAFT-SENTINEL", () => { });
Check(await profiles.ReadKeyAsync(created.Id) == "DRAFT-SENTINEL" && !created.FingerprintTrusted &&
    !profiles.Export().Contains("DRAFT-SENTINEL"), "profile and key saved with independent trust");
Console.WriteLine("Profile draft validation, cancellation rollback and secure key isolation passed.");

if (args.Length == 0)
    return;
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
var token = deadline.Token;
using var progress = new DummyProgress();
var profileA = Fixture("alpha", args[0], args[1]);
var profileB = Fixture("beta", args[3], args[4]);
var keyA = await File.ReadAllBytesAsync(args[2], token);
var keyB = await File.ReadAllBytesAsync(args[5], token);
var registry = new ConnectionManager<TestSession>(p => new TestSession(p), limit: 2);
var a = registry.Activate(profileA);
var b = registry.Open(profileB);
try
{
    using (var stream = new MemoryStream(keyA))
    using (var importedKey = await PrivateKeyImport.ReadAsync(stream, null))
        Check(importedKey.Fingerprint == "Ed25519 · " + profileA.Fingerprint &&
            importedKey.Encode() == Convert.ToBase64String(keyA), "private key import fingerprint");
    await ServerProbe.TcpAsync(profileA);
    Check(await ServerProbe.FingerprintAsync(profileA) == profileA.Fingerprint, "fingerprint probe");
    await Denied(() => new SshService().ConnectAsync(profileA.Endpoint with { Fingerprint = profileB.Fingerprint }, keyA, null, new Progress<string>()));
    await Denied(() => new SshService().ConnectAsync(profileA.Endpoint, keyB, null, new Progress<string>()));
    await Task.WhenAll(a.ConnectAsync(keyA, token), b.ConnectAsync(keyB, token));
    Check(a.Ssh.IsConnected && b.Ssh.IsConnected && a.Sftp.IsConnected && b.Sftp.IsConnected, "both servers connected");
    await Denied(() => Task.FromResult(registry.Open(profileA with { Id = Guid.NewGuid() })));

    var shell = await a.Ssh.OpenTerminalAsync(80, 24);
    using var shellA = shell.Stream;
    shellA.Write("ping");
    var bytes = new byte["alpha:ping".Length];
    await Task.Run(() => shellA.ReadExactly(bytes), token).WaitAsync(TimeSpan.FromSeconds(5), token);
    Check(Encoding.ASCII.GetString(bytes) == "alpha:ping", "terminal belongs to alpha");

    string aPath = RemotePath.Child(a.Sftp.Home, "isolation.txt");
    string bPath = RemotePath.Child(b.Sftp.Home, "isolation.txt");
    using var paused = new PausedStream(Encoding.UTF8.GetBytes("alpha-data"));
    var transfer = a.Sftp.UploadAsync(aPath, paused, 10, null, progress, token);
    await paused.Reached.Task.WaitAsync(token);
    Check(registry.Activate(profileB) == b && registry.Find(profileA.Id) == a, "switch preserves original context");
    var dockerA = new DockerService(a.Ssh.OpenCommandSession);
    var dockerB = new DockerService(b.Ssh.OpenCommandSession);
    var docker = await Task.WhenAll(dockerA.ReadAsync(token), dockerB.ReadAsync(token));
    Check(docker[0].Containers.Single().Name == "alpha-container" &&
        docker[1].Containers.Single().Name == "beta-container", "Docker results stay on their authenticated server");
    using var bData = new MemoryStream(Encoding.ASCII.GetBytes("beta-data"));
    await b.Sftp.UploadAsync(bPath, bData, 9, null, progress, token);
    paused.Continue.TrySetResult();
    await transfer;
    Check((await a.Sftp.ReadTextAsync((await a.Sftp.FindAsync(aPath, token))!, token)).Text == "alpha-data" &&
          (await b.Sftp.ReadTextAsync((await b.Sftp.FindAsync(bPath, token))!, token)).Text == "beta-data",
          "two identical remote filenames remain isolated across switch");

    var telemetry = await Task.WhenAll(a.Ssh.ReadTelemetryAsync(token), b.Ssh.ReadTelemetryAsync(token));
    Check(telemetry[0].Cpu is not null && telemetry[1].Cpu is not null &&
        telemetry[0].Cpu != telemetry[1].Cpu, "independent telemetry");
    var units = await Task.WhenAll(a.Systemd.ListAsync(token), b.Systemd.ListAsync(token));
    Check(units[0].Single().Name == "alpha.service" && units[1].Single().Name == "beta.service", "systemd pinned to each host");
    a.Systemd.ReadOnly = false;
    Check(b.Systemd.ReadOnly, "systemd mode is per server");
    await Denied(() => a.Systemd.ApplyAsync("ssh.service", SystemdAction.Stop, true, token));
    await Denied(() => b.Systemd.ApplyAsync("tailscaled.service", SystemdAction.Restart, true, token));

    shellA.Dispose();
    await DisconnectAndRecover(a, b, keyA, token);
    await DisconnectAndRecover(b, a, keyB, token);
    for (int i = 0; i < 30; i++)
        registry.Activate((i & 1) == 0 ? profileA : profileB);
    Check(registry.SessionIds.Count == 2, "switching does not allocate new contexts");
}
finally
{
    await Task.WhenAll(registry.SessionIds.Select(registry.CloseAsync));
    Check(registry.SessionIds.Count == 0, "all manager contexts released");
}
Console.WriteLine("Two-server auth, PTY, transfer, telemetry, systemd, recovery and disposal checks passed.");

static async Task DisconnectAndRecover(TestSession dropped, TestSession other, byte[] key, CancellationToken token)
{
    await dropped.Ssh.OpenCommandSession().ExecuteAsync("fixture-drop", TimeSpan.FromSeconds(4), 100, token);
    for (int i = 0; i < 60 && dropped.Ssh.IsConnected; i++)
        await Task.Delay(50, token);
    Check(!dropped.Ssh.IsConnected && other.Ssh.IsConnected && other.Sftp.IsConnected, "independent SSH failure");
    await dropped.ReconnectSshAsync(key, token);
    await dropped.Sftp.SuspendTransportAsync();
    await dropped.Sftp.ResumeTransportAsync(token);
    Check(dropped.Sftp.IsConnected && other.Sftp.IsConnected, "restored only the dropped SFTP transport");
    Check(dropped.Ssh.IsConnected, "pinned SSH reconnect with key and no passphrase");
    Check((await dropped.Ssh.ReadTelemetryAsync(token)).Cpu is not null, "reconnected after single-server failure");
}
static ServerProfile Fixture(string name, string port, string fingerprint) =>
    new(Guid.NewGuid(), name, "127.0.0.1", int.Parse(port), "fixture", fingerprint, true);
static void Check(bool value, string message)
{
    if (!value) throw new Exception("Failed: " + message);
}
static async Task Denied(Func<Task> action)
{
    try { await action(); throw new Exception("Expected refusal."); }
    catch (SshUserException) { }
}

sealed class MemoryStorage : IProfileStorage
{
    internal Dictionary<string,string> Data { get; } = new();
    internal Dictionary<string,string> Secrets { get; } = new();
    public string? Read(string name) => Data.GetValueOrDefault(name);
    public void Write(string name, string value) => Data[name] = value;
    public Task<string?> ReadSecretAsync(string name) => Task.FromResult(Secrets.GetValueOrDefault(name));
    public Task WriteSecretAsync(string name, string value) { Secrets[name] = value; return Task.CompletedTask; }
    public void RemoveSecret(string name) => Secrets.Remove(name);
}

sealed class TestSession : IAsyncDisposable
{
    private readonly ServerProfile profile;
    internal SshService Ssh { get; } = new();
    internal SftpService Sftp { get; } = new();
    internal SystemdService Systemd { get; }
    internal TestSession(ServerProfile profile)
    {
        this.profile = profile;
        Systemd = new SystemdService(Ssh.OpenCommandSession, () => Ssh.IsConnected);
    }
    internal Task ReconnectSshAsync(byte[] key, CancellationToken token) =>
        Ssh.ReconnectAsync(profile.Endpoint, key, new Progress<string>(), token);
    internal Task ConnectAsync(byte[] key, CancellationToken token) => Task.WhenAll(
        Ssh.ConnectAsync(profile.Endpoint, key, null, new Progress<string>()),
        Sftp.ConnectAsync(profile.Endpoint, key, null, token));
    public async ValueTask DisposeAsync() => await Task.WhenAll(Sftp.DisconnectAsync(), Ssh.DisconnectAsync());
}
sealed class DummyProgress : IProgress<SftpTransfer>, IDisposable
{
    public void Report(SftpTransfer value) { }
    public void Dispose() { }
}
sealed class PausedStream(byte[] bytes) : MemoryStream(bytes)
{
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Reached.TrySetResult();
        await Continue.Task.WaitAsync(cancellationToken);
        return await base.ReadAsync(buffer, cancellationToken);
    }
}
