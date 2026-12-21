using System.Diagnostics;
using System.Net.Sockets;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The <c>--attach</c> relay (<see cref="StdioBridge"/>) ends cleanly when the daemon, or the relay's own
/// stop signal, ends it before the bridge is up. An exception that escaped its connect or authentication
/// reached <c>Main</c> unhandled, and the runtime aborted: every such ending showed on the host as a
/// <c>beagle-attach: potentially unexpected fatal signal 6</c> (SIGABRT) — a crash — instead of exit 1
/// with a line on stderr.
///
/// <para>
/// The reset case is exact, not timed: on a Unix stream socket, closing the accepted end while the
/// relay's auth request is still unread in it makes the relay's next read fail with ECONNRESET. The
/// fake daemon waits until the request has arrived, then closes without reading it.
/// </para>
/// </summary>
public sealed class StdioBridgeTests : IDisposable
{
    // Short and in the bare temp directory: the socket path counts against sun_path's 108 bytes.
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-sb-").FullName;
    private string SocketPath => Path.Combine(_dir, "session-server.sock");

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private Socket Listen()
    {
        File.WriteAllText(SocketPath + ".key", "test-key");
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        listener.Listen(1);
        return listener;
    }

    /// <summary>Accepts the relay and waits until its auth request is sitting unread in the socket.</summary>
    private static async Task<Socket> AcceptWithRequestPendingAsync(Socket listener, CancellationToken ct)
    {
        var accepted = await listener.AcceptAsync(ct);
        while (accepted.Available == 0)
        {
            ct.ThrowIfCancellationRequested();
            accepted.Poll(TimeSpan.FromMilliseconds(100), SelectMode.SelectRead);
        }
        return accepted;
    }

    [Fact]
    public async Task DaemonClosesDuringAuthentication_WithTheRequestUnread_TheRelayReturns1()
    {
        using var listener = Listen();
        using var cts = TestTimeouts.HangToken();

        var relay = StdioBridge.RunAsync(SocketPath, cts.Token);
        var accepted = await AcceptWithRequestPendingAsync(listener, cts.Token);
        accepted.Dispose(); // the daemon goes away mid-handshake: a restart, an upgrade, a refusal

        Assert.Equal(1, await relay.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task DaemonClosesAfterReadingTheRequest_TheRelayReturns1()
    {
        using var listener = Listen();
        using var cts = TestTimeouts.HangToken();

        var relay = StdioBridge.RunAsync(SocketPath, cts.Token);
        using (var accepted = await AcceptWithRequestPendingAsync(listener, cts.Token))
        {
            var drain = new byte[accepted.Available];
            await accepted.ReceiveAsync(drain, SocketFlags.None, cts.Token);
        }

        Assert.Equal(1, await relay.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task StoppedWhileWaitingForTheAuthAnswer_TheRelayReturns1()
    {
        using var listener = Listen();
        using var hang = TestTimeouts.HangToken();
        using var stop = new CancellationTokenSource(); // what the relay's SIGTERM / SIGINT handler cancels

        var relay = StdioBridge.RunAsync(SocketPath, stop.Token);
        using var accepted = await AcceptWithRequestPendingAsync(listener, hang.Token);
        await stop.CancelAsync(); // a daemon that never answers, and the relay is told to stop

        Assert.Equal(1, await relay.WaitAsync(TestTimeouts.Hang));
    }

    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");

    /// <summary>
    /// The same ending, seen the way the host saw it: the real relay process exits by itself with 1, and
    /// not with 134 (128 + SIGABRT) after an "Unhandled exception" on stderr.
    /// </summary>
    [SkippableFact]
    public async Task TheRelayProcess_ExitsCleanly_WhenTheDaemonClosesDuringAuthentication()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the abort was seen on Linux hosts, where the relay runs");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");

        using var listener = Listen();
        var home = Directory.CreateDirectory(Path.Combine(_dir, "home")).FullName;
        var psi = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { ServerDll, "--attach" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var setting in BeagleTerm.Utilities.PathSettings.All)
            psi.Environment.Remove(setting.Variable);
        psi.Environment["HOME"] = home;
        psi.Environment["TMPDIR"] = home;
        psi.Environment["BEAGLE_RUNTIME_DIR"] = _dir;
        psi.Environment["BEAGLE_SERVER_LOG"] = Path.Combine(_dir, "server.log");
        psi.Environment.Remove("BEAGLETERM_INSTANCE");
        foreach (var xdg in new[] { "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            psi.Environment.Remove(xdg);

        using var relay = Process.Start(psi)!;
        var stderr = relay.StandardError.ReadToEndAsync();
        _ = relay.StandardOutput.ReadToEndAsync();
        try
        {
            using var cts = TestTimeouts.HangToken();
            var accepted = await AcceptWithRequestPendingAsync(listener, cts.Token);
            accepted.Dispose();

            await relay.WaitForExitAsync(cts.Token);
            var err = await stderr.WaitAsync(TestTimeouts.Hang);
            Assert.DoesNotContain("Unhandled exception", err);
            Assert.Equal(1, relay.ExitCode);
        }
        finally
        {
            try { if (!relay.HasExited) relay.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
    }
}
