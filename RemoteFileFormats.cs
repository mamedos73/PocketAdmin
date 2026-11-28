using System.Text;

namespace PocketAdmin;

internal static class RemotePath
{
    internal static string Resolve(string directory, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Any(char.IsControl))
            throw new SshUserException(UiText.Get("Путь содержит управляющие символы."));
        var parts = new List<string>();
        string input = name.StartsWith('/') ? name : directory.TrimEnd('/') + "/" + name;
        foreach (string part in input.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
            }
            else
                parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    internal static string Parent(string path) => path[..Math.Max(0, path.LastIndexOf('/'))] is { Length: > 0 } parent ? parent : "/";

    internal static string Child(string directory, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Any(char.IsControl))
            throw new SshUserException(UiText.Get("Введите имя без «/» и управляющих символов."));
        return directory.TrimEnd('/') + "/" + name;
    }
}

internal static class LinuxPermissions
{
    internal static string Format(short mode, SftpEntryKind kind)
    {
        Span<char> value = stackalloc char[10];
        value[0] = kind switch { SftpEntryKind.Directory => 'd', SftpEntryKind.Link => 'l', SftpEntryKind.File => '-', _ => '?' };
        for (int i = 0; i < 9; i++)
            value[i + 1] = (mode & (1 << (8 - i))) == 0 ? '-' : "rwx"[i % 3];
        if ((mode & 2048) != 0) value[3] = value[3] == 'x' ? 's' : 'S';
        if ((mode & 1024) != 0) value[6] = value[6] == 'x' ? 's' : 'S';
        if ((mode & 512) != 0) value[9] = value[9] == 'x' ? 't' : 'T';
        return new string(value);
    }
}

internal static class RemoteTextFormat
{
    internal const int Limit = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Encoding[] Encodings =
    [
        Utf8, new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true),
        new UnicodeEncoding(true, true, true)
    ];

    internal static (string Text, TextEncodingKind Encoding) Decode(ReadOnlySpan<byte> bytes)
    {
        for (var i = Encodings.Length - 1; i >= 0; i--)
        {
            ReadOnlySpan<byte> prefix = Encodings[i].Preamble;
            if (!bytes.StartsWith(prefix))
                continue;
            try
            {
                string text = Encodings[i].GetString(bytes[prefix.Length..]);
                if (text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t' or '\f')))
                    break;
                return (text, (TextEncodingKind)i);
            }
            catch (DecoderFallbackException) { break; }
        }
        throw new SshUserException(UiText.Get("Для просмотра нужен текст UTF-8 или UTF-16 с BOM."));
    }

    internal static byte[] Encode(string text, TextEncodingKind kind)
    {
        var encoding = Encodings[(int)kind];
        int length = encoding.GetByteCount(text) + encoding.Preamble.Length;
        if (length > Limit)
            throw new SshUserException(UiText.Get("Текстовый редактор поддерживает файлы до 1 МиБ."));
        byte[] bytes = new byte[length];
        encoding.Preamble.CopyTo(bytes);
        encoding.GetBytes(text, bytes.AsSpan(encoding.Preamble.Length));
        return bytes;
    }
}
