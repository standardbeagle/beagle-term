using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>Why work that a server recorded is gone, as far as it can be proved.</summary>
internal static class LossCauses
{
    /// <summary>The computer (for WSL: its virtual machine) has started again since: nothing of the old one can run.</summary>
    public const string Machine = "machine";
    /// <summary>The computer has not started again since: the server went, or its terminals' host did.</summary>
    public const string Server = "server";
    /// <summary>Neither can be shown. Whatever may only happen after a machine restart must not happen.</summary>
    public const string Unknown = "unknown";
}

/// <summary>
/// Which start of this computer a server ran in: what tells a machine restart from a server that went, with proof and
/// never from a clock. Any part this host cannot say is null.
/// </summary>
/// <param name="Boot">The system's own name for this start (Linux <c>boot_id</c>, macOS <c>kern.bootsessionuuid</c>, Windows' boot count).</param>
/// <param name="Session">Windows: the sign-in the server ran in. Fast Startup resumes the kernel, so a computer shut down and
/// started again can keep its boot count; another sign-in is what shows that the same count proves nothing.</param>
/// <param name="At">When this start began, for a person to read. Never compared.</param>
internal sealed record BootIdentity(string? Boot, string? Session, DateTimeOffset? At)
{
    private static readonly Lazy<BootIdentity> s_current = new(Read);

    /// <summary>This process's. It cannot change while a process lives.</summary>
    internal static BootIdentity Current => s_current.Value;

    /// <summary>What ended the work of a server that ran in <paramref name="then"/>, seen from <paramref name="now"/>.</summary>
    internal static string CauseOf(BootIdentity? then, BootIdentity now)
    {
        if (then?.Boot is not { Length: > 0 } before || now.Boot is not { Length: > 0 } after) return LossCauses.Unknown;
        if (!string.Equals(before, after, StringComparison.Ordinal)) return LossCauses.Machine;
        return string.Equals(then.Session, now.Session, StringComparison.Ordinal) ? LossCauses.Server : LossCauses.Unknown;
    }

    /// <summary>
    /// The computer started again since, or the sign-in ended: whatever ran then ended with it, and the user comes back to it
    /// later, maybe somewhere else. A server that was only replaced or crashed is never this. False when nothing can be shown.
    /// </summary>
    internal static bool EndedEverything(BootIdentity? then, BootIdentity now) =>
        then?.Boot is { Length: > 0 } && now.Boot is { Length: > 0 } && CauseOf(then, now) != LossCauses.Server;

    private static BootIdentity Read()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return new(Clean(File.ReadAllText("/proc/sys/kernel/random/boot_id")), null, LinuxBootTime() ?? SinceTicks());
            // Without the sign-in the boot count alone would claim too much, so it is not claimed at all.
            if (OperatingSystem.IsWindows()) return WindowsSignIn() is { } signIn ? new(WindowsBootCount(), signIn, SinceTicks()) : new(null, null, SinceTicks());
            if (OperatingSystem.IsMacOS()) return new(Clean(MacBootSession()), null, SinceTicks());
        }
        catch (Exception ex) { ServerLog.Log($"restart-record: this start of the computer has no name ({ex.GetType().Name})"); }
        return new(null, null, null);
    }

    private static string? Clean(string? text) => text?.Trim() is { Length: > 0 and <= 128 } t ? t : null;

    private static DateTimeOffset SinceTicks() => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    private static DateTimeOffset? LinuxBootTime()
    {
        foreach (var line in File.ReadLines("/proc/stat"))
            if (line.StartsWith("btime ", StringComparison.Ordinal))
                return long.TryParse(line.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? DateTimeOffset.FromUnixTimeSeconds(s) : null;
        return null;
    }

    // ---- macOS -------------------------------------------------------------------------------------------------

    [DllImport("libc", EntryPoint = "sysctlbyname")]
    private static extern int SysctlByName([MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, ref nint length, nint newValue, nint newLength);

    private static string? MacBootSession()
    {
        var value = new byte[128];
        nint length = value.Length;
        if (SysctlByName("kern.bootsessionuuid", value, ref length, 0, 0) != 0 || length <= 1) return null;
        return System.Text.Encoding.ASCII.GetString(value, 0, (int)length).TrimEnd('\0');
    }

    // ---- Windows -----------------------------------------------------------------------------------------------

    private const uint RrfRtRegDword = 0x10;
    private const uint TokenQuery = 0x8;
    private const int TokenStatistics = 10;
    private const int TokenLinkedToken = 19;
    private static readonly nint LocalMachine = unchecked((nint)(int)0x80000002);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValueW(nint key, string subKey, string value, uint flags, nint type, out uint data, ref uint size);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out nint token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(nint token, int infoClass, byte[] info, int length, out int returned);

    /// <summary>How many times Windows has started, as it counts it for its own prefetcher. Readable by every user.</summary>
    [SupportedOSPlatform("windows")]
    private static string? WindowsBootCount()
    {
        uint size = sizeof(uint);
        return RegGetValueW(LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "BootId",
            RrfRtRegDword, 0, out var count, ref size) == 0 ? count.ToString(CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// The logon session this process belongs to (<c>TOKEN_STATISTICS.AuthenticationId</c>). An administrator's sign-in has
    /// two, one for what is started normally and one for "Run as administrator", linked to each other: the lower of the two
    /// names both, so a server started the other way is not taken for one of another sign-in.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static string? WindowsSignIn()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token)) return null;
        try
        {
            if (LogonOf(token) is not { } own) return null;
            var linked = new byte[IntPtr.Size];
            if (!GetTokenInformation(token, TokenLinkedToken, linked, linked.Length, out _)) return Hex(own);
            var other = IntPtr.Size == 8 ? (nint)BitConverter.ToInt64(linked) : BitConverter.ToInt32(linked);
            try { return Hex(LogonOf(other) is { } second ? Math.Min(own, second) : own); }
            finally { CloseHandle(other); }
        }
        finally { CloseHandle(token); }

        static string Hex(ulong id) => id.ToString("x", CultureInfo.InvariantCulture);
    }

    private static ulong? LogonOf(nint token)
    {
        var info = new byte[56];
        // TokenId (8 bytes), then AuthenticationId (8).
        return GetTokenInformation(token, TokenStatistics, info, info.Length, out var got) && got >= 16 ? BitConverter.ToUInt64(info, 8) : null;
    }
}
