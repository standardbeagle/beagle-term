using System.Security.Cryptography;

namespace BeagleTerm.Utilities;

/// <summary>
/// Computes a version hash for the session server DLL.
/// Used by WSL and workspace connections to detect when the remote
/// server binary is stale and needs redeployment.
/// </summary>
internal static class ServerVersionHash
{
    public static string Compute(string dllPath)
    {
        var bytes = SHA256.HashData(File.ReadAllBytes(dllPath));
        return Convert.ToHexStringLower(bytes);
    }
}
