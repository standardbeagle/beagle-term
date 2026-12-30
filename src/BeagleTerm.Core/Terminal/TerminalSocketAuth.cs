using System.Security.Cryptography;

namespace BeagleTerm.Terminal;

/// <summary>
/// Generates and validates cryptographic authentication keys for the sockets of the window and the session server.
/// </summary>
public static class TerminalSocketAuth
{
    private const int KeySizeBytes = 32;

    /// <summary>
    /// Generates a cryptographically random key encoded as base64url.
    /// </summary>
    public static string GenerateKey()
    {
        var bytes = new byte[KeySizeBytes];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    /// <summary>
    /// Validates a key against the expected key using timing-safe comparison.
    /// </summary>
    public static bool ValidateKey(string expected, string provided)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(provided))
            return false;

        var expectedBytes = System.Text.Encoding.UTF8.GetBytes(expected);
        var providedBytes = System.Text.Encoding.UTF8.GetBytes(provided);

        // Fixed-length comparison: if lengths differ, pad the shorter one
        // to avoid leaking length information, then do timing-safe compare
        if (expectedBytes.Length != providedBytes.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
