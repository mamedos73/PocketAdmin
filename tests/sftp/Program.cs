using System.Security.Cryptography;
using System.Text;
using PocketAdmin;
using Renci.SshNet.Common;

Check(RemotePath.Resolve("/home/admin", "../tmp/./x") == "/home/tmp/x", "Linux relative path");
Check(RemotePath.Resolve("/home/admin", "/../../tmp") == "/tmp", "Linux root bounds");
Check(LinuxPermissions.Format(493, SftpEntryKind.Directory) == "drwxr-xr-x", "directory mode");
Check(LinuxPermissions.Format(420, SftpEntryKind.File) == "-rw-r--r--", "file mode");
Check(LinuxPermissions.Format(2541, SftpEntryKind.File) == "-rwsr-xr-x", "setuid mode");
Check(SystemdService.ValidUnit(@"podman@some\x2dname.service"), "systemd escaped instance name");
foreach (string bad in new[] { "-x.service", "x.service; id", "$(id).service", "a\nb.service", "a/b.service", "x.socket", "x*.service" })
    Check(!SystemdService.ValidUnit(bad), "reject unsafe unit name");
foreach (string protectedName in new[] { "ssh.service", "sshd@worker.service", "tailscaled.service",
    "NetworkManager.service", "systemd-networkd-wait-online.service", "ufw.service", @"s\x73h.service" })
    Check(SystemdService.IsProtected(protectedName), "critical unit recognition");
foreach (TextEncodingKind kind in Enum.GetValues<TextEncodingKind>())
    Check(RemoteTextFormat.Decode(RemoteTextFormat.Encode("Привет\r\n🙂\n", kind)) == ("Привет\r\n🙂\n", kind),
        "text encoding and line ending round-trip");
try
{
    RemoteTextFormat.Decode([1, 0, 255]);
    throw new Exception("Binary was accepted as text");
}
catch (SshUserException) { }
if (args.Length == 0)
{
    Console.WriteLine("Path, Linux modes and text format checks passed.");
    return;
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
var token = deadline.Token;
var endpoint = new SshEndpoint("127.0.0.1", int.Parse(args[0]), "fixture", args[1]);
byte[] key = await File.ReadAllBytesAsync(args[2], token);
var sftp = new SftpService();
var ssh = new SshService();
var progress = new RecordedProgress();

try
{
    try
    {
        await sftp.ConnectAsync(endpoint with { Fingerprint = "SHA256:wrong" }, key, null, token);
        throw new Exception("SFTP accepted a foreign host key.");
    }
    catch (SshTrustException) { }

    await Task.WhenAll(sftp.ConnectAsync(endpoint, key, null, token),
        ssh.ConnectAsync(endpoint, key, null, new Progress<string>()));
    var channel = await ssh.OpenTerminalAsync(80, 24);
    await using var pty = channel.Stream;
    var marker = Encoding.UTF8.GetBytes("PTY-PARALLEL");
    pty.Write(marker);
    pty.Flush();

    string root = sftp.Home.TrimEnd('/');
    Check(root.EndsWith(args[3], StringComparison.OrdinalIgnoreCase), "isolated SFTP home");
    string sourcePath = RemotePath.Child(root, "проверка.txt");
    string hiddenPath = RemotePath.Child(root, ".скрытый");
    string folder = RemotePath.Child(root, "test-folder");
    byte[] original = RemoteTextFormat.Encode("Исходный текст\n", TextEncodingKind.Utf8Bom);
    using var bytes = new MemoryStream(original);
    await sftp.UploadAsync(sourcePath, bytes, original.Length, null, progress, token);
    await sftp.CreateDirectoryAsync(folder, token);
    using var hidden = new MemoryStream([7]);
    await sftp.UploadAsync(hiddenPath, hidden, 1, null, progress, token);

    var directory = await sftp.ListAsync(root, token);
    Check(directory.Single(x => x.Path == folder).Directory, "create and list directory");
    Check(directory.Single(x => x.Path == hiddenPath).Hidden, "hidden file");
    var entry = directory.Single(x => x.Path == sourcePath);
    Check(entry.Name == "проверка.txt" && entry.Regular && entry.Size == original.Length &&
        entry.ModifiedUtc.Year >= 2020 && entry.Details.Contains("UID") && entry.Details.Contains("GID"),
        "metadata and Cyrillic name");
    var firstSample = await ssh.ReadTelemetryAsync(token);
    Check(firstSample.Cpu is not null, "telemetry during initial SFTP session");
    for (int i = 0; i < 40 && sftp.IsConnected; i++)
        await Task.Delay(50, token);
    Check(!sftp.IsConnected && sftp.HasSession && ssh.IsConnected, "in-memory session survives only the SFTP disconnect");
    await sftp.SuspendTransportAsync();
    await sftp.ResumeTransportAsync(token);
    Check(sftp.IsConnected && sftp.HasSession, "explicit SFTP transport recovery");
    var link = entry with { Kind = SftpEntryKind.Link };
    foreach (Func<Task> unsafeLinkOperation in new Func<Task>[]
    {
        () => sftp.DownloadAsync(link, Stream.Null, progress, token),
        () => sftp.DeleteAsync(link, token),
        () => sftp.MoveAsync(link, RemotePath.Child(root, "bad-link"), token)
    })
    {
        try
        {
            await unsafeLinkOperation();
            throw new Exception("Operation followed a symbolic link.");
        }
        catch (SshUserException) { }
    }

    using var download = new MemoryStream();
    await sftp.DownloadAsync(entry, download, progress, token);
    Check(download.ToArray().SequenceEqual(original) && progress.Last?.Fraction == 1, "download bytes and progress");

    try
    {
        await sftp.UploadAsync(sourcePath, new MemoryStream([99]), 1, null, progress, token);
        throw new Exception("Upload overwrote without confirmation.");
    }
    catch (SshUserException) { }
    var text = await sftp.ReadTextAsync(entry, token);
    Check(text.Text == "Исходный текст\n", "existing file was preserved");
    var updated = await sftp.SaveTextAsync(text, "Изменённый текст 🙂\n", progress, token);
    var edited = await sftp.ReadTextAsync(updated.Entry, token);
    Check(edited.Text == updated.Text && edited.Encoding == TextEncodingKind.Utf8Bom, "save text preserving BOM");
    try
    {
        await sftp.SaveTextAsync(text, "Устаревший черновик", progress, token);
        throw new Exception("Stale editor save was accepted.");
    }
    catch (SshUserException) { }

    var movedPath = RemotePath.Child(folder, "renamed.txt");
    await sftp.MoveAsync(edited.Entry, movedPath, token);
    Check(await sftp.FindAsync(sourcePath, token) is null, "source moved");
    var moved = await sftp.FindAsync(movedPath, token);
    Check(moved?.Regular == true, "destination renamed");
    try
    {
        await sftp.DeleteAsync((await sftp.FindAsync(folder, token))!, token);
        throw new Exception("Non-empty directory was recursively removed.");
    }
    catch (SshException) { }

    using var cancelSource = new CancellationTokenSource();
    using var cancelled = new CancelOnRead(cancelSource);
    try
    {
        await sftp.UploadAsync(RemotePath.Child(root, "interrupt.bin"), cancelled, null, null, progress, cancelSource.Token);
        throw new Exception("Cancellation did not stop transfer.");
    }
    catch (OperationCanceledException) { }
    Check(!(await sftp.ListAsync(root, token)).Any(item => item.Name == "interrupt.bin" || item.Name.EndsWith(".part")),
        "cancelled upload left no result or temporary file");

    var sample = await ssh.ReadTelemetryAsync(token);
    Check(sample.Cpu is not null && ssh.IsConnected && sftp.IsConnected, "telemetry while SFTP and PTY are open");
    byte[] echo = new byte[marker.Length];
    await Task.Run(() => pty.ReadExactly(echo), token);
    Check(echo.SequenceEqual(marker), "PTY remained responsive");
    Check(sftp.HasSession, "SFTP reconnected using the in-memory key");

    var systemd = new SystemdService(ssh.OpenCommandSession, () => ssh.IsConnected);
    const string testUnit = "pocketadmin-fixture.service";
    var snapshot = await systemd.ListAsync(token);
    Check(snapshot.Single(x => x.Name == testUnit) is
        { ActiveState: "inactive", SubState: "dead", LoadState: "loaded", UnitFileState: "disabled" }, "systemd state fields");
    Check(snapshot.Any(x => x.Name == "installed-only.service" && x.UnitFileState == "static"), "unloaded units are listed");
    await Refused(() => systemd.ApplyAsync(testUnit, SystemdAction.Start, true, token), "default read-only mode");
    systemd.ReadOnly = false;
    await Refused(() => systemd.ApplyAsync(testUnit, SystemdAction.Start, false, token), "confirmation required");
    await Refused(() => systemd.ApplyAsync("ssh.service", SystemdAction.Stop, true, token), "blocked SSH");
    await Refused(() => systemd.ApplyAsync("tailscaled.service", SystemdAction.Restart, true, token), "blocked Tailscale");
    await Refused(() => systemd.ApplyAsync("remote-access.service", SystemdAction.Stop, true, token), "blocked critical alias");
    await Refused(() => systemd.ApplyAsync("linked.service", SystemdAction.Stop, true, token), "blocked critical dependency");
    await Refused(() => systemd.ApplyAsync("install-links.service", SystemdAction.Enable, true, token), "blocked linked install directives");
    await Refused(() => systemd.ApplyAsync("unauthorized.service", SystemdAction.Start, true, token), "denied polkit authorization");
    await Refused(() => systemd.ApplyAsync("x.service; id", SystemdAction.Start, true, token), "unsafe action name");
    await Refused(() => systemd.ReadJournalAsync("x.service' --unit '*", token), "unsafe journal name");

    await systemd.ApplyAsync(testUnit, SystemdAction.Start, true, token);
    var running = await systemd.ReadDetailsAsync(testUnit, token);
    Check(running.Unit.ActiveState == "active" && running.Pid == 735 &&
        running.CpuNanoseconds == 850000 && running.MemoryBytes == 4096 && running.Tasks == 1 &&
        running.Started?.Contains("2026") == true, "unit PID, start time and resource details");
    await systemd.ApplyAsync(testUnit, SystemdAction.Restart, true, token);
    await systemd.ApplyAsync(testUnit, SystemdAction.Enable, true, token);
    Check((await systemd.ReadDetailsAsync(testUnit, token)).Unit.UnitFileState == "enabled", "enabled on isolated fixture");
    await systemd.ApplyAsync(testUnit, SystemdAction.Disable, true, token);
    await systemd.ApplyAsync(testUnit, SystemdAction.Stop, true, token);
    Check((await systemd.ReadDetailsAsync(testUnit, token)).Unit is
        { ActiveState: "inactive", UnitFileState: "disabled" }, "returned fixture to original state");
    Check((await systemd.ReadJournalAsync(testUnit, token)).Contains("fixture journal"), "journal query and output");
    Check((await systemd.ReadJournalAsync("bulk-journal.service", token)).EndsWith(UiText.Get("\n[Вывод ограничен приложением]"), StringComparison.Ordinal),
        "bounded journal");
    try
    {
        await ssh.OpenCommandSession().ExecuteAsync("pocketadmin-fixture-timeout", TimeSpan.FromMilliseconds(250), 1024, token);
        throw new Exception("Slow command completed without a timeout.");
    }
    catch (SshOperationTimeoutException) { }
    Check((await ssh.ReadTelemetryAsync(token)).Cpu is not null && sftp.IsConnected, "telemetry and SFTP after systemd requests");

    await sftp.DeleteAsync(moved!, token);
    await sftp.DeleteAsync((await sftp.FindAsync(folder, token))!, token);
    await sftp.DeleteAsync((await sftp.FindAsync(hiddenPath, token))!, token);
    Check((await sftp.ListAsync(root, token)).Count == 0, "cleaned only the isolated fixture");
    Console.WriteLine("SFTP, telemetry, PTY and isolated systemd integration checks passed.");
}
finally
{
    CryptographicOperations.ZeroMemory(key);
    await sftp.DisconnectAsync();
    await ssh.DisconnectAsync();
}

static void Check(bool value, string name)
{
    if (!value)
        throw new Exception("Failed: " + name);
}

static async Task Refused(Func<Task> operation, string name)
{
    try
    {
        await operation();
        throw new Exception("Failed protection: " + name);
    }
    catch (SshUserException) { }
}

sealed class RecordedProgress : IProgress<SftpTransfer>
{
    public SftpTransfer? Last { get; private set; }
    public void Report(SftpTransfer value) => Last = value;
}

sealed class CancelOnRead(CancellationTokenSource cancellation) : MemoryStream(new byte[130000])
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellation.Cancel();
        return base.ReadAsync(buffer, cancellationToken);
    }
}
