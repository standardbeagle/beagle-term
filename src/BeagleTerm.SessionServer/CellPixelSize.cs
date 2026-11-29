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
/// Resizes a PTY, with its pixel size when one is known. Porta.Pty's <c>Resize(cols, rows)</c>
/// sets the pixel fields to zero, so on Unix the size is set with our own <c>TIOCSWINSZ</c> on the
/// master descriptor (the same single ioctl Porta issues, so the program still gets exactly one
/// SIGWINCH). Windows' ConPTY has no pixel size: there it is Porta's resize, as before.
/// </summary>
internal static class PtyWinsize
{
    private static readonly FieldInfo? PortaController = FindPortaField("controller");
    private static readonly FieldInfo? PortaDisposed = FindPortaField("isDisposed");

    public static void Apply(IPtyConnection connection, int cols, int rows, CellPixelSize? cell)
    {
        if (cell is { } size && TryApplyWithPixels(connection, cols, rows, size))
            return;
        connection.Resize(cols, rows);
    }

    private static bool TryApplyWithPixels(IPtyConnection connection, int cols, int rows, CellPixelSize size)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return false;
        var (xpx, ypx) = size.PixelsFor(cols, rows);
        try
        {
            if (OperatingSystem.IsLinux() && connection is CommandTerminal terminal)
                return terminal.Resize(cols, rows, xpx, ypx);

            if (PortaController is null || !PortaController.DeclaringType!.IsInstanceOfType(connection))
                return false;
            if (PortaDisposed?.GetValue(connection) is true)
                return false;
            if (PortaController.GetValue(connection) is not int fd || fd < 0)
                return false;
            var ws = new WinSize { Rows = (ushort)rows, Cols = (ushort)cols, XPixel = xpx, YPixel = ypx };
            return ioctl(fd, OperatingSystem.IsMacOS() ? TiocswinszMac : TiocswinszLinux, ref ws) == 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static FieldInfo? FindPortaField(string name)
    {
        try
        {
            var type = typeof(IPtyConnection).Assembly.GetType("Porta.Pty.Unix.PtyConnection");
            return type?.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize { public ushort Rows, Cols, XPixel, YPixel; }

    private const ulong TiocswinszLinux = 0x5414;
    private const ulong TiocswinszMac = 0x80087467;

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, ref WinSize size);
}
