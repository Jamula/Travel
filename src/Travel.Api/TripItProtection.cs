using System.Security.Cryptography;
using System.Text;

namespace Travel.Api;

internal static class TripItProtection
{
    internal static bool ValidKey(string? key)
    {
        try { return key is not null && Convert.FromBase64String(key).Length == 32; }
        catch (FormatException) { return false; }
    }

    internal static string Encrypt(string key, string plaintext, string context)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plaintext);
        var tag = new byte[16];
        var encrypted = new byte[data.Length];
        using var aes = new AesGcm(Convert.FromBase64String(key), 16);
        aes.Encrypt(nonce, data, encrypted, tag, Encoding.UTF8.GetBytes(context));
        return Convert.ToBase64String(nonce.Concat(tag).Concat(encrypted).ToArray());
    }

    internal static string? Decrypt(string key, string? ciphertext, string context)
    {
        if (ciphertext is null) return null;
        try
        {
            var data = Convert.FromBase64String(ciphertext);
            if (data.Length < 28) return null;
            var plaintext = new byte[data.Length - 28];
            using var aes = new AesGcm(Convert.FromBase64String(key), 16);
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plaintext, Encoding.UTF8.GetBytes(context));
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException) { return null; }
    }
}
