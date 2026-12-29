using System.Runtime.InteropServices;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's PTY resize (<see cref="PtyWinsize"/>): it sets the window's pixel size, which Porta.Pty's
/// own resize zeroes, and it never touches a master that is closed — Porta.Pty 2.2.6's resize uses the raw
/// number after dispose (tomlm/Porta.Pty#38), which reached EBADF here and another terminal upstream.
/// </summary>
public class PtyWinsizeTests
{
    private static readonly TimeSpan Budget = TestTimeouts.Hang;

    [Fact]
    public void ThePortaDescriptorBinding_IsFound_InTheLoadedPortaPty()
    {
        // A rename in a Porta.Pty upgrade must fail here, not quietly route every resize back to Porta's.
        Assert.True(PortaDescriptor.IsBound, "Porta.Pty.Unix.PtyConnection.descriptor / PtyDescriptor.TryAcquire|Release|Raw not found");
    }

    [SkippableFact]
    public async Task Resize_SetsTheCellsAndThePixels_TheProgramReads()
    {
        SkipUnlessUnix();
        using var pty = await Spawn("exec sleep 30");

        CellPixelSize.Resize(pty, 100, 30, new CellPixelSize(8.5, 17));

        var ws = ReadWinSize(pty);
        Assert.Equal((30, 100, 850, 510), (ws.Rows, ws.Cols, ws.XPixel, ws.YPixel));

        CellPixelSize.Resize(pty, 90, 20, null);
        ws = ReadWinSize(pty);
        Assert.Equal((20, 90, 0, 0), (ws.Rows, ws.Cols, ws.XPixel, ws.YPixel));
    }

    [SkippableFact]
    public async Task Resize_ClampsTheCells_BeforeTheUshortCast()
    {
        SkipUnlessUnix();
        using var pty = await Spawn("exec sleep 30");

        // 65536 would wrap to 0 and 70000 to 4464 in a bare (ushort) cast.
        CellPixelSize.Resize(pty, 70000, 65536, null);

        var ws = ReadWinSize(pty);
        Assert.Equal((ushort.MaxValue, ushort.MaxValue), (ws.Rows, ws.Cols));
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResizeAfterDispose_Refuses_RatherThanTouchAReusedNumber(bool withPixels)
    {
        SkipUnlessUnix();
        var pty = await Spawn("exit 0");
        pty.Dispose();
        Assert.Throws<ObjectDisposedException>(() =>
            CellPixelSize.Resize(pty, 100, 30, withPixels ? new CellPixelSize(8, 16) : null));
    }

    [SkippableFact]
    public async Task TheHolders_RefuseAResizeAfterDispose_BeforeReachingThePty()
    {
        SkipUnlessUnix();
        var pty = await Spawn("exec sleep 30");
        var session = new ManagedSession("s-resize", "t", "sh", AppContext.BaseDirectory, pty);
        session.StartReading();
        await Task.Run(session.Dispose).WaitAsync(Budget);

        Assert.ThrowsAny<InvalidOperationException>(() => session.Resize(100, 30));
    }

    [SkippableTheory]
    [InlineData(8.5, 17, 80, 24, "24 80 680 408")]
    [InlineData(0, 0, 80, 24, "24 80 0 0")]
    public async Task AProgram_FindsThePixels_InItsFirstLookAtItsTerminal(double cw, double ch, int cols, int rows, string expected)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "only Linux's Porta.Pty holds the program back until the size is set");
        Skip.IfNot(File.Exists("/usr/bin/python3"), "python3 reads the size");
        var (x, y) = new CellPixelSize(cw, ch).PixelsFor(cols, rows);

        // Many: before, the size came after the start, and a quick program lost that race only sometimes.
        for (var i = 0; i < 10; i++)
        {
            using var pty = await PortaPtySpawn.SpawnAsync(new SizedPtyOptions
            {
                App = "/usr/bin/python3",
                CommandLine = ["-ISc", "import fcntl, struct; print(*struct.unpack('4H', fcntl.ioctl(0, 0x5413, bytes(8))), 'end')"],
                Cols = cols,
                Rows = rows,
                XPixels = x,
                YPixels = y,
                Cwd = AppContext.BaseDirectory,
                Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" },
            }, CancellationToken.None).WaitAsync(Budget);
            Assert.Equal(expected, (await ReadUntilEnd(pty)).Trim());
        }
    }

    [SkippableFact]
    public async Task AProgramThatIsMissing_FailsTheSameWay_WithAPixelSize()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the held start is Linux's");
        static async Task<string> Start(ushort pixels)
        {
            try
            {
                using var pty = await PortaPtySpawn.SpawnAsync(new SizedPtyOptions
                {
                    App = "/nonexistent/program", CommandLine = [], Cols = 80, Rows = 24, XPixels = pixels, YPixels = pixels,
                    Cwd = AppContext.BaseDirectory, Environment = new Dictionary<string, string>(),
                }, CancellationToken.None).WaitAsync(Budget);
                Assert.True(await Task.Run(() => pty.WaitForExit((int)Budget.TotalMilliseconds)));
                return $"exit {pty.ExitCode}";
            }
            catch (Exception ex) when (ex is not TimeoutException) { return ex.GetType().Name; }
        }

        Assert.Equal(await Start(0), await Start(500));
    }

    private static Task<string> ReadUntilEnd(IPtyConnection pty) => Task.Run(() =>
    {
        var text = new System.Text.StringBuilder();
        var buffer = new byte[1024];
        while (!text.ToString().Contains("end"))
        {
            int n;
            try { n = pty.ReaderStream.Read(buffer, 0, buffer.Length); }
            catch (IOException) { break; }
            if (n <= 0) break;
            text.Append(System.Text.Encoding.UTF8.GetString(buffer, 0, n));
        }
        return text.ToString().Replace("end", "");
    }).WaitAsync(Budget);

    private static void SkipUnlessUnix() =>
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "the pixel size and the fd guard are Unix's");

    private static Task<IPtyConnection> Spawn(string script) =>
        PortaPtySpawn.SpawnAsync(new PtyOptions
        {
            App = "/bin/sh",
            CommandLine = ["-c", script],
            Cols = 80,
            Rows = 24,
            Cwd = AppContext.BaseDirectory,
            Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["TERM"] = "xterm-256color" },
        }, CancellationToken.None).WaitAsync(Budget);

    private static PtyWinsize.WinSize ReadWinSize(IPtyConnection pty)
    {
        var ws = default(PtyWinsize.WinSize);
        Assert.True(PortaDescriptor.Of(pty)!.With(fd => GetWinSize(fd, ref ws) == 0), $"TIOCGWINSZ failed: {Marshal.GetLastPInvokeError()}");
        return ws;
    }

    private static int GetWinSize(int fd, ref PtyWinsize.WinSize ws)
    {
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            return ioctl_darwin_arm64(fd, TiocgwinszMac, 0, 0, 0, 0, 0, 0, ref ws);
        return ioctl(fd, OperatingSystem.IsMacOS() ? TiocgwinszMac : TiocgwinszLinux, ref ws);
    }

    private const ulong TiocgwinszLinux = 0x5413;
    private const ulong TiocgwinszMac = 0x40087468;

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, ref PtyWinsize.WinSize size);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_darwin_arm64(int fd, ulong request,
        nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, ref PtyWinsize.WinSize size);
}
