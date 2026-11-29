using System.Runtime.InteropServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// Captures the BeagleTerm window — that window only, never the screen — as a bitmap, for the
/// diagnostic <c>window screenshot</c> verb (<see cref="WindowHub"/>). An interface so the hub's
/// routing, bounding and encoding are tested with a fake; the one real implementation is Windows'.
/// </summary>
internal interface IWindowCapturer
{
    /// <summary>The window's current pixels. Throws <see cref="WindowCaptureException"/> when it cannot.</summary>
    Task<PngImage> CaptureAsync(CancellationToken ct);
}

/// <summary>
/// A capture that could not be made. The message is one of this file's fixed sentences — it crosses
/// to the caller as a <c>failed</c> detail, so it never carries an OS error text.
/// </summary>
internal sealed class WindowCaptureException(string detail) : Exception(detail);

/// <summary>
/// The Windows capturer: <c>PrintWindow(hwnd, PW_RENDERFULLCONTENT)</c> into a top-down 32-bit DIB
/// section, cropped to the window's visible frame.
///
/// <para>
/// <b>Why PW_RENDERFULLCONTENT.</b> The page is a WebView2, which draws through DirectComposition, not
/// into the window's GDI surface. A plain <c>PrintWindow</c> (or <c>WM_PRINT</c>) therefore returns the
/// frame with a black client area. <c>PW_RENDERFULLCONTENT</c> (Windows 8.1+) has DWM render the
/// window's composed content — the same pixels it puts on screen — into the DC, and it works while the
/// window is covered by other windows, which a screen copy does not.
/// </para>
///
/// <para>
/// <b>Only this window.</b> The fallback, when PrintWindow fails or hands back an all-black picture, is
/// a copy of the screen at the window's rectangle — and the screen there shows whatever is on top. It
/// is used only while this window is the FOREGROUND window, so the rectangle is ours; otherwise the
/// capture fails rather than photograph another application.
/// </para>
///
/// <para>
/// <b>DPI.</b> The capture thread runs per-monitor-DPI-aware (v2) for its duration, so the rectangles
/// are physical pixels whatever the process's own awareness; the visible frame comes from
/// <c>DWMWA_EXTENDED_FRAME_BOUNDS</c> (GetWindowRect includes the invisible resize borders).
/// </para>
///
/// <para>
/// The native calls run on a thread of their own: PrintWindow sends the window a message and waits,
/// so against a hung UI thread it waits too. The caller's deadline abandons that thread, and while one
/// is still stuck a new capture is refused instead of parking another.
/// </para>
/// </summary>
internal sealed class WindowsWindowCapturer : IWindowCapturer
{
    /// <summary>Larger than any real monitor arrangement; a rectangle beyond it is not a window we draw.</summary>
    internal const int MaxSide = 16384;
    internal const long MaxPixels = 64L * 1024 * 1024;

    private readonly Func<nint> _hwnd;
    private int _inFlight;

    /// <param name="hwnd">The CACHED window handle (see <see cref="WindowAttention"/>): zero before the window exists.</param>
    public WindowsWindowCapturer(Func<nint> hwnd) => _hwnd = hwnd;

    public Task<PngImage> CaptureAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new WindowCaptureException("Window capture is only available on Windows");
        var hwnd = _hwnd();
        if (hwnd == 0) throw new WindowCaptureException("The window has not been created yet");
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            throw new WindowCaptureException("A previous capture is still waiting on the window");

        var tcs = new TaskCompletionSource<PngImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(Capture(hwnd)); }
            catch (WindowCaptureException ex) { tcs.TrySetException(ex); }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[WindowCapture] capture failed: {ex.GetType().Name}");
                tcs.TrySetException(new WindowCaptureException("The window could not be captured"));
            }
            finally { Interlocked.Exchange(ref _inFlight, 0); }
        })
        { IsBackground = true, Name = "window-capture" };
        thread.Start();
        return tcs.Task.WaitAsync(ct);
    }

    private static PngImage Capture(nint hwnd)
    {
        if (IsIconic(hwnd)) throw new WindowCaptureException("The window is minimized");

        var oldDpi = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try
        {
            if (!GetWindowRect(hwnd, out var wr)) throw new WindowCaptureException("The window's position could not be read");
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, Marshal.SizeOf<RECT>()) != 0)
                frame = wr;

            var w = wr.Right - wr.Left;
            var h = wr.Bottom - wr.Top;
            if (w <= 0 || h <= 0 || w > MaxSide || h > MaxSide || (long)w * h > MaxPixels)
                throw new WindowCaptureException("The window has no capturable size");

            var pixels = Grab(hwnd, wr, w, h);

            // Crop to the visible frame (drops the invisible resize borders).
            var ox = Math.Clamp(frame.Left - wr.Left, 0, w - 1);
            var oy = Math.Clamp(frame.Top - wr.Top, 0, h - 1);
            var cw = Math.Clamp(frame.Right - frame.Left, 1, w - ox);
            var ch = Math.Clamp(frame.Bottom - frame.Top, 1, h - oy);
            if (ox == 0 && oy == 0 && cw == w && ch == h) return new PngImage(pixels, w, h);
            var cropped = new byte[cw * ch * 4];
            for (var y = 0; y < ch; y++)
                Buffer.BlockCopy(pixels, ((oy + y) * w + ox) * 4, cropped, y * cw * 4, cw * 4);
            return new PngImage(cropped, cw, ch);
        }
        finally
        {
            if (oldDpi != 0) SetThreadDpiAwarenessContext(oldDpi);
        }
    }

    private static byte[] Grab(nint hwnd, RECT wr, int w, int h)
    {
        var screen = GetDC(0);
        if (screen == 0) throw new WindowCaptureException("The window could not be captured");
        nint bitmap = 0, old = 0;
        try
        {
            var memDc = CreateCompatibleDC(screen);
            if (memDc == 0) throw new WindowCaptureException("The window could not be captured");
            try
            {
                var bmi = new BITMAPINFO
                {
                    biSize = Marshal.SizeOf<BITMAPINFO>(),
                    biWidth = w,
                    biHeight = -h, // top-down rows
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0, // BI_RGB
                };
                bitmap = CreateDIBSection(memDc, ref bmi, 0, out var bits, 0, 0);
                if (bitmap == 0 || bits == 0) throw new WindowCaptureException("The window could not be captured");
                old = SelectObject(memDc, bitmap);

                var pixels = new byte[w * h * 4];
                var printed = PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT);
                if (printed)
                {
                    GdiFlush();
                    Marshal.Copy(bits, pixels, 0, pixels.Length);
                }
                if (!printed || AllBlack(pixels))
                {
                    // The screen at our rectangle is ours only while we are in front.
                    if (GetForegroundWindow() != hwnd)
                        throw new WindowCaptureException("The window could not be rendered off screen; bring it to the front and try again");
                    if (!BitBlt(memDc, 0, 0, w, h, screen, wr.Left, wr.Top, SRCCOPY))
                        throw new WindowCaptureException("The window could not be captured");
                    GdiFlush();
                    Marshal.Copy(bits, pixels, 0, pixels.Length);
                }
                return pixels;
            }
            finally
            {
                if (old != 0) SelectObject(memDc, old);
                if (bitmap != 0) DeleteObject(bitmap);
                DeleteDC(memDc);
            }
        }
        finally
        {
            ReleaseDC(0, screen);
        }
    }

    private static bool AllBlack(byte[] bgra)
    {
        for (var i = 0; i < bgra.Length; i += 4)
            if (bgra[i] != 0 || bgra[i + 1] != 0 || bgra[i + 2] != 0) return false;
        return true;
    }

    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint SRCCOPY = 0x00CC0020;
    private static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
        public int bmiColors; // one RGBQUAD, unused for BI_RGB 32bpp
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint hwnd, nint hdc, uint flags);
    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out RECT value, int size);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();
}
