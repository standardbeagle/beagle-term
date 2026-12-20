using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.Messaging;

/// <summary>
/// How the phone service proves to a session server that it is the user's phone service, and may carry messages between hosts while no
/// BeagleTerm window is open (docs/features/process-messaging.md, "The phone service").
///
/// <para>
/// The window on the user's computer makes a random key, in a file there that only the user can read. To each host it is connected to it
/// tells what to expect (<see cref="Expected"/>), and the phone service, which runs on the same computer and reads the same file,
/// shows the host its <see cref="For"/>. So the phone service has its standing from the window, and only there. A proof is made
/// for one host: one that learns its own cannot use it on another. What a host keeps cannot be shown as a proof.
/// </para>
/// </summary>
public static class CourierProof
{
    public static string NewKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>What the holder of <paramref name="key"/> shows the host <paramref name="hostId"/>.</summary>
    public static string For(string key, string hostId) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.ASCII.GetBytes(key), Encoding.ASCII.GetBytes("beagleterm-courier:" + hostId)));

    /// <summary>What a host keeps, to know a proof by.</summary>
    public static string Expected(string proof) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(proof)));

    public static bool IsWellFormed(string? hex) => hex is { Length: 64 } && hex.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>The key in <paramref name="path"/>, or null when there is none.</summary>
    public static string? Read(string path)
    {
        try { return File.ReadAllText(path).Trim() is var key && IsWellFormed(key) ? key : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The key in <paramref name="path"/>, made when there is none; null when it can be neither read nor made.</summary>
    public static string? ReadOrMake(string path)
    {
        if (Read(path) is { } known) return known;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Utilities.OwnerOnlyFile.WriteAllText(temp, NewKey());
            // Of two windows that make one at once the first one's counts; a file that holds no key is replaced.
            try { File.Move(temp, path, overwrite: File.Exists(path) && Read(path) is null); }
            catch (IOException) when (File.Exists(path)) { }
            return Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
