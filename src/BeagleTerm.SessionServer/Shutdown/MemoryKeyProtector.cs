using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Secrets;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// Linux: the key of the saved screens is kept in memory only, in the runtime folder of the signed-in user
/// (<c>$XDG_RUNTIME_DIR</c>), which the system empties when the computer goes down or the user's last session ends. So a new
/// session server opens what the one before it saved, and a copied or stolen disk holds only encrypted files. Anyone who can run
/// programs as this user can read the key, as with Windows' own protection. The system may move such memory to its swap space.
/// <para>Where that folder is not in memory, or is not the user's alone, there is no protection, and nothing is saved.</para>
/// </summary>
/// <param name="runtimeDirectory">The user's runtime folder; null when there is none.</param>
/// <param name="inMemory">Whether a folder is on a file system that is never written to a disk. Test seam.</param>
internal sealed class MemoryKeyProtector(string? runtimeDirectory, Func<string, bool>? inMemory = null) : ISecretKeyProtector
{
    internal const string FolderName = "beagle-term-keys";
    private readonly string? _folder = FolderIn(runtimeDirectory, inMemory ?? IsInMemory);
    private readonly Func<string, bool> _inMemory = inMemory ?? IsInMemory;

    public string Kind => "memory";
    public bool IsOsProtected => _folder is not null;

    internal static MemoryKeyProtector ForThisUser() => new(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"));

    public byte[] LoadOrCreateKey(string directory)
    {
        // Asked each time: a sign-out may have taken the folder away, and what stands there now may be on a disk.
        if (_folder is null || FolderIn(runtimeDirectory, _inMemory) is null) throw new CryptographicException("the key has no place in memory");
        var path = PathFor(directory);
        if (File.Exists(path)) return File.ReadAllBytes(path);
        var key = SecretKeyProtectors.NewKey();
        SecretKeyProtectors.WriteAtomically(path, key);
        return key;
    }

    public void DeleteKey(string directory)
    {
        if (_folder is null) return;
        try
        {
            File.Delete(PathFor(directory));
            File.Delete(PathFor(directory) + ".tmp");
        }
        catch (DirectoryNotFoundException) { /* it went with the session */ }
    }

    /// <summary>One key for each folder of screens: named instances share the runtime folder.</summary>
    internal string PathFor(string directory) =>
        Path.Combine(_folder!, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(directory))))[..32] + ".key");

    private static string? FolderIn(string? runtime, Func<string, bool> inMemory)
    {
        if (string.IsNullOrEmpty(runtime) || !Path.IsPathFullyQualified(runtime) || !Directory.Exists(runtime)) return null;
        try
        {
            var folder = Path.Combine(runtime, FolderName);
            return inMemory(runtime) && PrivateDirectory.TryEnsure(folder) && inMemory(folder) ? folder : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsInMemory(string path)
    {
        // The mounts name real paths, and the runtime folder may be reached over a link.
        var real = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        return IsInMemory(real, File.ReadAllText("/proc/self/mountinfo"));
    }

    /// <summary>Whether the mount <paramref name="path"/> lies in is tmpfs or ramfs. The last of two on the same place is the one in use.</summary>
    internal static bool IsInMemory(string path, string mountinfo)
    {
        string? type = null;
        var longest = -1;
        foreach (var line in mountinfo.Split('\n'))
        {
            var fields = line.Split(' ');
            var dash = Array.IndexOf(fields, "-");
            if (fields.Length < 6 || dash < 0 || dash + 1 >= fields.Length) continue;
            var at = fields[4].Replace("\\040", " ", StringComparison.Ordinal).Replace("\\011", "\t", StringComparison.Ordinal)
                .Replace("\\012", "\n", StringComparison.Ordinal).Replace("\\134", "\\", StringComparison.Ordinal);
            if (at.Length < longest || path != at && !path.StartsWith(at.TrimEnd('/') + "/", StringComparison.Ordinal)) continue;
            (type, longest) = (fields[dash + 1], at.Length);
        }
        return type is "tmpfs" or "ramfs";
    }
}
