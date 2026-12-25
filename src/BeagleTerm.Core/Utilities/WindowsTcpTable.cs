using System.Runtime.InteropServices;

namespace BeagleTerm.Utilities;

/// <summary>
/// One read of the kernel's TCP table (<c>GetExtendedTcpTable</c>) as the bytes it wrote. What the rows mean is the
/// caller's: the listening ports of each process, or whose connection one is (<see cref="LoopbackPeer"/>).
/// </summary>
internal static class WindowsTcpTable
{
    /// <summary>A table larger than this is not read, unless the caller names another bound.</summary>
    internal const int MaxBytes = 4 * 1024 * 1024;
    private const uint ErrorInsufficientBuffer = 122;

    /// <summary>The table of one address family, or null where it cannot be read.</summary>
    public static byte[]? Read(int family, int tableClass, int maxBytes = MaxBytes)
    {
        // Sized by asking; the table can grow between the two calls, so ask again (a few times) if it did.
        uint size = 0;
        if (GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, tableClass, 0) is var first
            && first != ErrorInsufficientBuffer && first != 0) return null;
        for (var attempt = 0; attempt < 4 && size > 0 && size <= maxBytes; attempt++)
        {
            // Room for the connections made between the two calls.
            var asked = (uint)Math.Min(maxBytes, size + Math.Max(size / 4, 16 * 1024u));
            size = asked;
            var native = Marshal.AllocHGlobal((int)asked);
            try
            {
                var result = GetExtendedTcpTable(native, ref size, false, family, tableClass, 0);
                if (result == 0)
                {
                    var buffer = new byte[asked];
                    Marshal.Copy(native, buffer, 0, buffer.Length);
                    return buffer;
                }
                if (result != ErrorInsufficientBuffer) return null;
            }
            finally { Marshal.FreeHGlobal(native); }
        }
        return null;
    }

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref uint size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int family, int tableClass, uint reserved);
}
