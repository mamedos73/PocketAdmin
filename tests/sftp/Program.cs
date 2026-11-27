using System.Security.Cryptography;
using System.Text;
using PocketAdmin;
using Renci.SshNet.Common;

Check(RemotePath.Resolve("/home/admin", "../tmp/./x") == "/home/tmp/x", "Linux relative path");
Check(RemotePath.Resolve("/home/admin", "/../../tmp") == "/tmp", "Linux root bounds");
Check(LinuxPermissions.Format(493, SftpEntryKind.Directory) == "drwxr-xr-x", "directory mode");
Check(LinuxPermissions.Format(420, SftpEntryKind.File) == "-rw-r--r--", "file mode");
Check(LinuxPermissions.Format(2541, SftpEntryKind.File) == "-rwsr-xr-x", "setuid mode");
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
    catch (SshUserException failure) when (failure.Message.Contains("Отпечаток сервера SFTP")) { }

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

    await sftp.DeleteAsync(moved!, token);
    await sftp.DeleteAsync((await sftp.FindAsync(folder, token))!, token);
    await sftp.DeleteAsync((await sftp.FindAsync(hiddenPath, token))!, token);
    Check((await sftp.ListAsync(root, token)).Count == 0, "cleaned only the isolated fixture");
    Console.WriteLine("SFTP, telemetry and PTY integration checks passed.");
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
