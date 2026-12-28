using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What became of a window's public key on this host (<see cref="WindowKeyFile.Offer"/>).</summary>
internal enum WindowKeyState
{
    /// <summary>No tman is set up for this account: there is nobody to check a signature.</summary>
    NoTman,
    /// <summary>The host had no key, and has this one now.</summary>
    Added,
    /// <summary>It is already one of the host's keys.</summary>
    Present,
    /// <summary>The host has another window's key and not this one. Nothing was changed.</summary>
    Other,
    /// <summary>Others may write the host's key file, so tman uses no key in it.</summary>
    NotPrivate,
    /// <summary>There is a key file, but no key in it that tman could use. Nothing was changed.</summary>
    Unusable,
}

/// <summary>
/// The public keys tman checks a window's grant with: <c>window-keys</c> in its store, one base64 SubjectPublicKeyInfo (ECDSA P-256) a
/// line, <c>#</c> starts a comment. The first window's key is taken where there is no file yet; a file that is there is never
/// changed, so no later key takes the place of the one the user's clicks are signed with, or is put beside it. That is done by hand.
/// </summary>
internal static class WindowKeyFile
{
    internal const string FileName = "window-keys";
    private const int MaxKeyChars = 256, MaxFileBytes = 64 * 1024, LinesTmanReads = 64, FileExists = 17;   // EEXIST, on Linux and macOS
    private const string NistP256 = "1.2.840.10045.3.1.7";

    /// <summary>tman's store for this account, as tman finds it.</summary>
    internal static string Store() =>
        Environment.GetEnvironmentVariable("TMAN_HOME") is { Length: > 0 } home ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tman");

    /// <summary>The key as the file holds it, or null when <paramref name="text"/> is not exactly one P-256 public key.</summary>
    internal static string? Canonical(string? text)
    {
        if (text is not { Length: > 0 and <= MaxKeyChars }) return null;
        try
        {
            var bytes = Convert.FromBase64String(text);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            return read == bytes.Length && key.ExportParameters(false).Curve.Oid?.Value == NistP256
                ? Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) : null;
        }
        // Windows refuses a point that is not on the curve with PlatformNotSupportedException.
        catch (Exception ex) when (ex is FormatException or CryptographicException or PlatformNotSupportedException) { return null; }
    }

    /// <summary>A short name for a key, for the log: the start of its SHA-256.</summary>
    internal static string Fingerprint(string canonical) =>
        Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(canonical)))[..16];

    /// <summary>
    /// Puts <paramref name="canonical"/> into <paramref name="store"/> when that has no key file. The file appears whole and under its
    /// name only if no other has it, so of two windows that offer at once one is added and the other told.
    /// </summary>
    internal static WindowKeyState Offer(string store, string canonical)
    {
        if (!Directory.Exists(store)) return WindowKeyState.NoTman;
        var path = Path.Combine(store, FileName);
        if (File.Exists(path)) return Compare(path, canonical);
        var temp = Path.Combine(store, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(Encoding.ASCII.GetBytes(canonical + "\n"));
                stream.Flush(flushToDisk: true);
            }
            return TryPublish(temp, path) ? WindowKeyState.Added : Compare(path, canonical);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>
    /// Gives the finished file its name, or answers false when anything has that name already. On Unix by a hard link, which the kernel
    /// refuses then: <see cref="File.Move(string, string, bool)"/> only looks first there, and replaces a file that comes in between.
    /// </summary>
    private static bool TryPublish(string temp, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try { File.Move(temp, path, overwrite: false); return true; }
            catch (IOException) when (File.Exists(path)) { return false; }
        }
        if (Link(temp, path) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        return error == FileExists ? false : throw new IOException($"link failed: {error}");
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    /// <summary>What tman makes of the file that is there: it uses none that others may write, and reads the first lines only.</summary>
    private static WindowKeyState Compare(string path, string canonical)
    {
        try
        {
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                return WindowKeyState.NotPrivate;
            if (new FileInfo(path).Length > MaxFileBytes) return WindowKeyState.Unusable;
            var keys = Lines(path).Take(LinesTmanReads).Select(line => Canonical(line.Split('#')[0].Trim())).OfType<string>().ToList();
            return keys.Count == 0 ? WindowKeyState.Unusable : keys.Contains(canonical) ? WindowKeyState.Present : WindowKeyState.Other;
        }
        // Not to be read, or a link to nowhere: tman has no key from it either.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return WindowKeyState.Unusable; }
    }

    /// <summary>
    /// The file's lines, read beside whoever has it open. On Windows the window that was first still holds the file for a moment after its
    /// rename, and <see cref="File.ReadLines(string)"/> is refused then: a good key file would be called unusable.
    /// </summary>
    private static IEnumerable<string> Lines(string path)
    {
        using var reader = new StreamReader(SharedFile.OpenRead(path));
        while (reader.ReadLine() is { } line) yield return line;
    }
}
