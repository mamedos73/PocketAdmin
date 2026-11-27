namespace PocketAdmin;

public enum SftpEntryKind { File, Directory, Link, Other }

public sealed record RemoteEntry(string Path, string Name, SftpEntryKind Kind, long Size,
    DateTime ModifiedUtc, int UserId, int GroupId, short Mode)
{
    public bool Hidden => Name.StartsWith('.');
    public bool Directory => Kind == SftpEntryKind.Directory;
    public bool Regular => Kind == SftpEntryKind.File;
    public string Icon => Kind switch { SftpEntryKind.Directory => "▸", SftpEntryKind.Link => "↗", _ => "·" };
    public string Details => $"{(Regular ? SftpTransfer.FormatBytes(Size) + " · " : "")}{ModifiedUtc.ToLocalTime():dd.MM.yyyy HH:mm} · UID {UserId} / GID {GroupId} · {LinuxPermissions.Format(Mode, Kind)}";
}

public sealed record RemoteText(RemoteEntry Entry, string Text, byte[] Digest, TextEncodingKind Encoding);

public enum TextEncodingKind { Utf8, Utf8Bom, Utf16Le, Utf16Be }

public sealed record SftpTransfer(long Bytes, long? Total, double BytesPerSecond)
{
    public double Fraction => Total is > 0 ? Math.Clamp((double)Bytes / Total.Value, 0, 1) : 0;
    public string Caption => $"{FormatBytes(Bytes)}{(Total is long total ? $" / {FormatBytes(total)}" : "")} · {FormatBytes((long)BytesPerSecond)}/с";
    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.##} ГиБ",
        >= 1048576 => $"{bytes / 1048576d:0.##} МиБ",
        >= 1024 => $"{bytes / 1024d:0.##} КиБ",
        _ => $"{bytes} Б"
    };
}

public interface ISftpService
{
    bool IsConnected { get; }
    bool HasSession { get; }
    string Home { get; }
    Task ConnectAsync(SshEndpoint endpoint, byte[] key, string? passphrase, CancellationToken token);
    Task DisconnectAsync();
    Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken token);
    Task<RemoteEntry?> FindAsync(string path, CancellationToken token);
    Task CreateDirectoryAsync(string path, CancellationToken token);
    Task MoveAsync(RemoteEntry source, string target, CancellationToken token);
    Task DeleteAsync(RemoteEntry entry, CancellationToken token);
    Task UploadAsync(string path, Stream source, long? length, RemoteEntry? overwrite,
        IProgress<SftpTransfer> progress, CancellationToken token);
    Task DownloadAsync(RemoteEntry entry, Stream destination, IProgress<SftpTransfer> progress, CancellationToken token);
    Task<RemoteText> ReadTextAsync(RemoteEntry entry, CancellationToken token);
    Task<RemoteText> SaveTextAsync(RemoteText original, string text, IProgress<SftpTransfer> progress, CancellationToken token);
}
