using System.Text;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Analyzes SSH private key files to detect whether they require a passphrase.
/// Supports OpenSSH format (openssh-key-v1) and legacy PEM format.
/// </summary>
internal static class SshKeyAnalyzer
{
    /// <summary>
    /// Checks if a private key file is encrypted (requires a passphrase to decrypt).
    /// Returns false for unencrypted keys, missing files, or unrecognized formats.
    /// </summary>
    public static bool IsPassphraseProtected(string keyPath)
    {
        if (!File.Exists(keyPath))
            return false;

        try
        {
            var lines = File.ReadLines(keyPath).Take(5).ToList();
            if (lines.Count == 0)
                return false;

            var firstLine = lines[0].Trim();

            // OpenSSH format: -----BEGIN OPENSSH PRIVATE KEY-----
            // The base64 payload starts with "openssh-key-v1\0" followed by the cipher name.
            // "none" = unencrypted, anything else = passphrase-protected.
            if (firstLine == "-----BEGIN OPENSSH PRIVATE KEY-----" && lines.Count > 1)
            {
                return IsOpenSshKeyEncrypted(lines);
            }

            // Legacy PEM format: Proc-Type: 4,ENCRYPTED in the header
            if (firstLine.StartsWith("-----BEGIN") && firstLine.Contains("PRIVATE KEY"))
            {
                return lines.Any(l => l.Trim().StartsWith("Proc-Type:") && l.Contains("ENCRYPTED"));
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Finds all passphrase-protected keys from a list of identity file paths.
    /// </summary>
    public static List<string> FindEncryptedKeys(IReadOnlyList<string>? identityFiles)
    {
        if (identityFiles is null or { Count: 0 })
            return [];

        return identityFiles.Where(IsPassphraseProtected).ToList();
    }

    private static bool IsOpenSshKeyEncrypted(List<string> lines)
    {
        // Collect base64 content (skip header/footer lines)
        var sb = new StringBuilder();
        foreach (var line in lines.Skip(1))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("-----"))
                break;
            sb.Append(trimmed);
            // We only need the first ~50 bytes of decoded content
            if (sb.Length > 80)
                break;
        }

        try
        {
            var decoded = Convert.FromBase64String(sb.ToString());

            // OpenSSH key format:
            // "openssh-key-v1\0" (15 bytes magic)
            // uint32 cipher_name_length
            // string cipher_name ("none" for unencrypted)
            const string magic = "openssh-key-v1\0";
            if (decoded.Length < magic.Length + 8)
                return false;

            var magicBytes = Encoding.ASCII.GetString(decoded, 0, magic.Length);
            if (magicBytes != magic)
                return false;

            // Read cipher name length (big-endian uint32)
            int offset = magic.Length;
            int cipherLen = (decoded[offset] << 24) | (decoded[offset + 1] << 16)
                          | (decoded[offset + 2] << 8) | decoded[offset + 3];
            offset += 4;

            if (cipherLen <= 0 || offset + cipherLen > decoded.Length)
                return false;

            var cipherName = Encoding.ASCII.GetString(decoded, offset, cipherLen);
            return cipherName != "none";
        }
        catch
        {
            return false;
        }
    }
}
