using System.Runtime.InteropServices;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's PTY resize (<see cref="PtyWinsize"/>): it sets the window's pixel size, which Porta.Pty's
/// own resize zeroes, and it never touches a master that is closed — Porta.Pty 2.2.4's resize uses the raw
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

        PtyWinsize.Apply(pty, 100, 30, new CellPixelSize(8.5, 17));

        var ws = ReadWinSize(pty);
        Assert.Equal((30, 100, 850, 510), (ws.Rows, ws.Cols, ws.XPixel, ws.YPixel));

        PtyWinsize.Apply(pty, 90, 20, null);
        ws = ReadWinSize(pty);
        Assert.Equal((20, 90, 0, 0), (ws.Rows, ws.Cols, ws.XPixel, ws.YPixel));
    }

    [SkippableFact]
    public async Task Resize_ClampsTheCells_BeforeTheUshortCast()
    {
        SkipUnlessUnix();
        using var pty = await Spawn("exec sleep 30");

        // 65536 would wrap to 0 and 70000 to 4464 in a bare (ushort) cast.
        PtyWinsize.Apply(pty, 70000, 65536, null);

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
            PtyWinsize.Apply(pty, 100, 30, withPixels ? new CellPixelSize(8, 16) : null));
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
