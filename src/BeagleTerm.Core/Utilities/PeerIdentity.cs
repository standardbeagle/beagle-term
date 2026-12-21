using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace BeagleTerm.Utilities;

/// <summary>
/// Who is on the other end of a local socket. On Windows the socket directory's ACL already keeps other users out
/// (<see cref="WindowsOwnerOnly"/>); this is the second check, on the connection itself: the peer's process id
/// (<c>SIO_AF_UNIX_GETPEERPID</c>), then that process's token user. Anything that cannot be shown to be this user is
/// refused, with the reason. On Unix the 0600 socket in a 0700 directory is the check, so this answers yes.
/// </summary>
public static class PeerIdentity
{
    /// <summary><c>_WSAIOR(IOC_VENDOR, 256)</c>: the peer's process id on a Windows AF_UNIX socket.</summary>
    private const int SioAfUnixGetPeerPid = 0x58000100;

    /// <summary>Whether <paramref name="peer"/> is a process of this user; <paramref name="why"/> says why not.</summary>
    public static bool IsThisUser(Socket peer, out string? why)
    {
        why = null;
        if (!OperatingSystem.IsWindows()) return true;
        return IsThisUserWindows(peer, out why);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsThisUserWindows(Socket peer, out string? why)
    {
        int pid;
        try
        {
            var buffer = new byte[4];
            if (peer.IOControl(SioAfUnixGetPeerPid, null, buffer) < 4) { why = "the peer's process id is unknown"; return false; }
            pid = BitConverter.ToInt32(buffer);
        }
        catch (SocketException ex) { why = $"the peer's process id is unknown ({ex.SocketErrorCode})"; return false; }

        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) { why = $"process {pid} cannot be opened ({new Win32Exception().Message})"; return false; }
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token))
            {
                why = $"process {pid}'s token cannot be read ({new Win32Exception().Message})";
                return false;
            }
            try
            {
                using var identity = new WindowsIdentity(token);
                var me = WindowsIdentity.GetCurrent().User;
                if (identity.User is { } user && me is not null && user.Equals(me)) { why = null; return true; }
                why = $"process {pid} runs as another account";
                return false;
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
