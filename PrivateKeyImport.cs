using System.Security.Cryptography;

namespace PocketAdmin;

internal sealed class PrivateKeyImport(byte[] bytes, string fingerprint) : IDisposable
{
    internal string Fingerprint { get; } = fingerprint;
    internal string Encode() => Convert.ToBase64String(bytes);

    internal static string PublicFingerprint(Renci.SshNet.PrivateKeyFile key)
    {
        var algorithm = key.HostKeyAlgorithms.First(item => item.Name == "ssh-ed25519");
        return "Ed25519 · SHA256:" + Convert.ToBase64String(SHA256.HashData(algorithm.Data)).TrimEnd('=');
    }

    internal static async Task<PrivateKeyImport> ReadAsync(Stream input, string? passphrase)
    {
        const int limit = 64 * 1024;
        byte[] buffer = new byte[limit + 1];
        try
        {
            int size = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
            if (size == 0 || size > limit)
                throw new SshUserException(UiText.Get("Выберите непустой файл SSH-ключа размером до 64 КБ."));
            byte[] key = buffer[..size];
            try
            {
                using var parsed = await Task.Run(() => SshService.ReadKey(key, passphrase));
                return new PrivateKeyImport(key, PublicFingerprint(parsed));
            }
            catch
            {
                CryptographicOperations.ZeroMemory(key);
                throw;
            }
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(bytes);
}
