using System.Text.Json;
using BeagleTerm.PtyHost;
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

    /// <summary>Resizes a terminal, with its pixel size when the window's cell size is known.</summary>
    public static void Resize(IPtyConnection connection, int cols, int rows, CellPixelSize? cell)
    {
        var (x, y) = cell?.PixelsFor(cols, rows) ?? default;
        PtyWinsize.Apply(connection, cols, rows, x, y);
    }

    private static ushort ClampPixels(double value) =>
        (ushort)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, ushort.MaxValue);
}
