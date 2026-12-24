using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using BeagleTerm.Terminal;
using Porta.Pty;
using XTerm.Images;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The window's terminal cell size in CSS pixels — the exact <c>dimensions.css.cell</c> xterm.js
/// reports, which is what @xterm/addon-image divides an image's pixel size by. Optional on
/// <c>process.spawn</c> / <c>process.attach</c> / <c>process.resize</c> and <c>session.resize</c>
/// (<c>cellWidth</c>, <c>cellHeight</c>); a client that sends none keeps the old behaviour.
/// </summary>
/// <remarks>
/// It reaches two places: the daemon's screen (<see cref="PtyScreen.SetCellSize"/>), so an inline
/// image moves the cursor by as many rows as it does in the window; and, on Unix, the PTY's
/// <c>ws_xpixel</c> / <c>ws_ypixel</c> (<see cref="PtyWinsize"/>), which is how a program asks how
/// big a cell is before it sizes a picture (<c>TIOCGWINSZ</c>; chafa, timg, img2sixel, yazi).
/// </remarks>
internal readonly record struct CellPixelSize(double Width, double Height)
{
    /// <summary>
    /// Reads <c>cellWidth</c> / <c>cellHeight</c> from a request. Null when either is absent, not
    /// a number, or outside <see cref="TerminalImages.IsValidCellSize"/> — an optional hint that
    /// is wrong is ignored, never an error.
    /// </summary>
    public static CellPixelSize? FromRequest(JsonRpcRequest request)
    {
        if (request.GetParam("cellWidth") is not { ValueKind: JsonValueKind.Number } w
            || request.GetParam("cellHeight") is not { ValueKind: JsonValueKind.Number } h
            || !w.TryGetDouble(out var width) || !h.TryGetDouble(out var height))
            return null;
        return TerminalImages.IsValidCellSize(width, height) ? new CellPixelSize(width, height) : null;
    }

    /// <summary>The PTY's pixel size for this geometry: what <c>TIOCGWINSZ</c> answers.</summary>
    public (ushort X, ushort Y) PixelsFor(int cols, int rows) =>
        (ClampPixels(cols * Width), ClampPixels(rows * Height));

    private static ushort ClampPixels(double value) =>
        (ushort)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, ushort.MaxValue);
}

/// <summary>
/// Resizes a PTY, with its pixel size when one is known. On Unix a Porta.Pty connection is resized by
/// our own <c>TIOCSWINSZ</c> on its master (the single ioctl Porta issues, so the program still gets
/// exactly one SIGWINCH), for two reasons: Porta's <c>Resize(cols, rows)</c> sets the pixel fields to
/// zero, and up to 2.2.6 it uses the raw descriptor number even after the connection is disposed, so a
/// late resize lands on whatever terminal reused that number (it measured EBADF here, and resized the
/// next terminal upstream: tomlm/Porta.Pty#38, open). Ours runs only while holding a reference on
/// Porta's own descriptor (<see cref="PortaDescriptor"/>), which its close waits for, and throws
/// <see cref="ObjectDisposedException"/> once it is closed. Windows' ConPTY has no pixel size and owns
/// its handles: there it is Porta's resize, as before.
/// </summary>
internal static class PtyWinsize
{
    public static void Apply(IPtyConnection connection, int cols, int rows, CellPixelSize? cell)
    {
        if (OperatingSystem.IsLinux() && connection is CommandTerminal terminal)
        {
            if (cell is { } c)
            {
                var (x, y) = c.PixelsFor(cols, rows);
                try { if (terminal.Resize(cols, rows, x, y)) return; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
            connection.Resize(cols, rows);
            return;
        }

        if (OperatingSystem.IsLinux() && connection is LiveUpgrade.AdoptedPtyConnection adopted)
        {
            var (ax, ay) = cell is { } c2 ? c2.PixelsFor(cols, rows) : ((ushort)0, (ushort)0);
            var aws = new WinSize { Rows = ClampCells(rows), Cols = ClampCells(cols), XPixel = ax, YPixel = ay };
            if (!adopted.WithMaster(fd => SetWinSize(fd, ref aws) == 0))
                throw new InvalidOperationException($"Resizing terminal failed with error {Marshal.GetLastPInvokeError()}");
            return;
        }

        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && PortaDescriptor.Of(connection) is { } descriptor)
        {
            var (xpx, ypx) = cell is { } size ? size.PixelsFor(cols, rows) : ((ushort)0, (ushort)0);
            var ws = new WinSize { Rows = ClampCells(rows), Cols = ClampCells(cols), XPixel = xpx, YPixel = ypx };
            if (!descriptor.With(fd => SetWinSize(fd, ref ws) == 0))
                throw new InvalidOperationException($"Resizing terminal failed with error {Marshal.GetLastPInvokeError()}");
            return;
        }

        connection.Resize(cols, rows);
    }

    private static ushort ClampCells(int value) => (ushort)Math.Clamp(value, 1, ushort.MaxValue);

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinSize { public ushort Rows, Cols, XPixel, YPixel; }

    private const ulong TiocswinszLinux = 0x5414;
    private const ulong TiocswinszMac = 0x80087467;

    /// <summary>
    /// <c>ioctl(fd, TIOCSWINSZ, &amp;ws)</c>. ioctl is variadic, and on Apple arm64 variadic arguments
    /// go on the STACK while a P/Invoke's fixed ones go in registers: a plain three-argument
    /// declaration put the pointer in x2, the kernel read garbage from the stack, and the resize failed
    /// (EFAULT) or set a stranger's memory. Six padding arguments fill x2-x7 so the pointer is the
    /// first stack slot, exactly where the callee looks. Linux (x86_64, AAPCS64) and Intel macOS pass a
    /// variadic integer as a named one.
    /// </summary>
    internal static int SetWinSize(int fd, ref WinSize ws)
    {
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            return ioctl_darwin_arm64(fd, TiocswinszMac, 0, 0, 0, 0, 0, 0, ref ws);
        return ioctl(fd, OperatingSystem.IsMacOS() ? TiocswinszMac : TiocswinszLinux, ref ws);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, ref WinSize size);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_darwin_arm64(int fd, ulong request,
        nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, ref WinSize size);
}

/// <summary>
/// Porta.Pty's Unix controller descriptor (<c>Porta.Pty.Unix.PtyDescriptor</c>, internal): the
/// reference count its reads, writes and close already go through, so an operation holding a
/// reference can never run on a closed — and possibly reused — number. Reached by reflection because
/// Porta offers no pixel-size resize and no guarded fd; <c>PtyWinsizeTests</c> fails loudly if an
/// upgrade renames what this binds to, rather than letting resizes degrade silently.
/// </summary>
internal sealed class PortaDescriptor
{
    private static readonly FieldInfo? DescriptorField =
        typeof(IPtyConnection).Assembly.GetType("Porta.Pty.Unix.PtyConnection")
            ?.GetField("descriptor", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Type? DescriptorType = DescriptorField?.FieldType;
    private static readonly MethodInfo? TryAcquireMethod = DescriptorType?.GetMethod("TryAcquire", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? ReleaseMethod = DescriptorType?.GetMethod("Release", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? RawProperty = DescriptorType?.GetProperty("Raw", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Everything this binds to was found in the loaded Porta.Pty.</summary>
    internal static bool IsBound =>
        DescriptorField is not null && TryAcquireMethod is not null && ReleaseMethod is not null && RawProperty is not null;

    private readonly object _descriptor;

    private PortaDescriptor(object descriptor) => _descriptor = descriptor;

    /// <summary>The descriptor of a Porta.Pty Unix connection; null for anything else (or if unbound).</summary>
    public static PortaDescriptor? Of(IPtyConnection connection)
    {
        if (!IsBound || !DescriptorField!.DeclaringType!.IsInstanceOfType(connection)) return null;
        return DescriptorField.GetValue(connection) is { } d ? new PortaDescriptor(d) : null;
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the fd while holding a reference. Throws
    /// <see cref="ObjectDisposedException"/> once the descriptor is closed.
    /// </summary>
    public bool With(Func<int, bool> action)
    {
        if (TryAcquireMethod!.Invoke(_descriptor, null) is not true)
            throw new ObjectDisposedException(nameof(IPtyConnection), "the terminal's PTY master is closed");
        try
        {
            return action((int)RawProperty!.GetValue(_descriptor)!);
        }
        finally
        {
            ReleaseMethod!.Invoke(_descriptor, null);
        }
    }
}
