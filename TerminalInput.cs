namespace PocketAdmin;

internal static class TerminalInput
{
    // Ограничиваем размер сообщения WebView. Принятые данные передаём без перекодирования.
    internal static byte[]? Decode(string value)
    {
        if (value.Length is 0 or > 1048576)
            return null;
        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
