using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The <c>--attach</c> relay against a daemon that closes the connection at each point before it is
/// attached, as one that is stopping or being replaced does. It died there with an unhandled
/// "Broken pipe" and a core dump; it is a failed attach: the reason on stderr, exit code 1.
/// </summary>
public sealed class StdioBridgeAttachTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-at-").FullName;
    private readonly string _socketPath;
    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    public StdioBridgeAttachTests()
    {
        _socketPath = Path.Combine(_dir, "s.sock");
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _listener.Listen(4);
    }

    public void Dispose()
    {
        _listener.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private async Task<(int ExitCode, string Stderr, string Stdout)> AttachAsync(
        Func<Socket, Task> daemon, string key = "k", CancellationToken ct = default)
    {
        await File.WriteAllTextAsync(_socketPath + ".key", key);
        using var stderr = new StringWriter();
        using var stdout = new MemoryStream();
        var serving = ServeOneAsync(daemon);
        var exitCode = await StdioBridge.RunAsync(_socketPath, () => new NeverEndingStream(), () => stdout, stderr, ct)
            .WaitAsync(TestTimeouts.Hang);
        await serving.WaitAsync(TestTimeouts.Hang);
        return (exitCode, stderr.ToString(), Encoding.UTF8.GetString(stdout.ToArray()));
    }

    private async Task ServeOneAsync(Func<Socket, Task> daemon)
    {
        using var client = await _listener.AcceptAsync();
        await daemon(client);
    }

    private static async Task ReadRequestAsync(Socket client)
    {
        var one = new byte[1];
        while (await client.ReceiveAsync(one) == 1 && one[0] != (byte)'\n') { }
    }

    [Fact]
    public async Task ClosedBeforeTheRequest_IsAFailedAttach()
    {
        // More than a socket buffer holds, so the write is still going when the daemon closes.
        await File.WriteAllTextAsync(_socketPath + ".key", new string('k', 4 * 1024 * 1024));
        using var stderr = new StringWriter();
        var attach = StdioBridge.RunAsync(_socketPath, () => new NeverEndingStream(), () => new MemoryStream(), stderr, default);
        (await _listener.AcceptAsync().WaitAsync(TestTimeouts.Hang)).Dispose();

        Assert.Equal(1, await attach.WaitAsync(TestTimeouts.Hang));
        Assert.StartsWith("The daemon closed the connection during authentication", stderr.ToString());
    }

    [Fact]
    public async Task ClosedPartWayThroughTheRequest_IsAFailedAttach()
    {
        var (exitCode, stderr, _) = await AttachAsync(async client =>
        {
            Assert.True(await client.ReceiveAsync(new byte[1024]) > 0); // some of it; the rest is unread at the close
        }, key: new string('k', 4 * 1024 * 1024));

        Assert.Equal(1, exitCode);
        Assert.StartsWith("The daemon closed the connection during authentication", stderr);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,")]
    public async Task ClosedAfterTheRequest_BeforeAWholeReply_IsAFailedAttach(string partialReply)
    {
        var (exitCode, stderr, stdout) = await AttachAsync(async client =>
        {
            await ReadRequestAsync(client);
            if (partialReply.Length > 0) await client.SendAsync(Encoding.UTF8.GetBytes(partialReply));
        });

        Assert.Equal(1, exitCode);
        Assert.StartsWith("The daemon closed the connection during authentication", stderr);
        Assert.Empty(stdout); // nothing of it may reach the JSON-RPC channel
    }

    [Fact]
    public async Task ARefusedKey_SaysSo()
    {
        var (exitCode, stderr, _) = await AttachAsync(async client =>
        {
            await ReadRequestAsync(client);
            await client.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32001,\"message\":\"no\"}}\n"u8.ToArray());
        });

        Assert.Equal(1, exitCode);
        Assert.Equal("Authentication with daemon failed", stderr.Trim());
    }

    [Fact]
    public async Task ClosedAfterTheReply_EndsAnAttachThatWorked()
    {
        var (exitCode, stderr, stdout) = await AttachAsync(async client =>
        {
            await ReadRequestAsync(client);
            await client.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\nhello\n"u8.ToArray());
        });

        Assert.Equal(0, exitCode);
        Assert.Empty(stderr);
        Assert.Equal("hello\n", stdout);
    }

    /// <summary>Accepts the relay and waits until its auth request is sitting unread in the socket.</summary>
    private async Task<Socket> AcceptWithRequestPendingAsync(CancellationToken ct)
    {
        var accepted = await _listener.AcceptAsync(ct);
        while (accepted.Available == 0)
        {
            ct.ThrowIfCancellationRequested();
            accepted.Poll(TimeSpan.FromMilliseconds(100), SelectMode.SelectRead);
        }
        return accepted;
    }

    [Fact]
    public async Task ClosedWithTheWholeRequestUnread_IsAFailedAttach()
    {
        // From #658. Exact, not timed: closing the accepted end of a Unix stream socket while the relay's whole request
        // is still unread in it makes the relay's next read fail with ECONNRESET, not end at EOF.
        await File.WriteAllTextAsync(_socketPath + ".key", "k");
        using var cts = TestTimeouts.HangToken();
        using var stderr = new StringWriter();
        var attach = StdioBridge.RunAsync(_socketPath, () => new NeverEndingStream(), () => new MemoryStream(), stderr, cts.Token);
        (await AcceptWithRequestPendingAsync(cts.Token)).Dispose();

        Assert.Equal(1, await attach.WaitAsync(TestTimeouts.Hang));
        Assert.StartsWith("The daemon closed the connection during authentication", stderr.ToString());
    }

    [Fact]
    public async Task StoppedWhileWaitingForTheAuthAnswer_IsAFailedAttach()
    {
        // From #658: a daemon that never answers, and the relay is told to stop (its SIGTERM / SIGINT handler cancels
        // this token). An OperationCanceledException escaping here aborted the process.
        await File.WriteAllTextAsync(_socketPath + ".key", "k");
        using var hang = TestTimeouts.HangToken();
        using var stop = new CancellationTokenSource();
        using var stderr = new StringWriter();
        var attach = StdioBridge.RunAsync(_socketPath, () => new NeverEndingStream(), () => new MemoryStream(), stderr, stop.Token);
        using var accepted = await AcceptWithRequestPendingAsync(hang.Token);
        await stop.CancelAsync();

        Assert.Equal(1, await attach.WaitAsync(TestTimeouts.Hang));
        Assert.Equal("Stopped before it attached", stderr.ToString().Trim());
    }

    [SkippableFact]
    public async Task ARefusedKeyFile_IsReportedOnTheGivenStderr()
    {
        Skip.If(OperatingSystem.IsWindows(), "the key file's owner and type are checked this way on Unix");
        var real = Path.Combine(_dir, "real.key");
        await File.WriteAllTextAsync(real, "k");
        File.CreateSymbolicLink(_socketPath + ".key", real);
        using var stderr = new StringWriter();

        var exitCode = await StdioBridge.RunAsync(_socketPath, () => new NeverEndingStream(), () => new MemoryStream(), stderr, default)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, exitCode);
        Assert.StartsWith("Refusing to read", stderr.ToString());
    }

    [SkippableFact]
    public async Task AnUnsafeSocketDirectory_IsReportedOnTheGivenStderr()
    {
        Skip.If(OperatingSystem.IsWindows(), "the directory's mode is checked this way on Unix");
        await File.WriteAllTextAsync(_socketPath + ".key", "k");
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupWrite | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherWrite | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        using var stderr = new StringWriter();

        var exitCode = await StdioBridge.RunAsync(_socketPath, () => new NeverEndingStream(), () => new MemoryStream(), stderr, default)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, exitCode);
        Assert.StartsWith("Refusing to attach", stderr.ToString());
    }

    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");

    /// <summary>
    /// From #658: the same ending seen the way the host saw it. The real relay process exits by itself with 1, not with
    /// 134 (128 + SIGABRT) after an "Unhandled exception" on stderr.
    /// </summary>
    [SkippableFact]
    public async Task TheRelayProcess_ExitsWith1_WhenTheDaemonClosesDuringAuthentication()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the abort was seen on Linux hosts, where the relay runs");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");

        // The relay finds the socket where its instance's runtime directory puts it.
        var runtime = Directory.CreateTempSubdirectory("bt-rl-").FullName;
        try
        {
            var socketPath = Path.Combine(runtime, "session-server.sock");
            await File.WriteAllTextAsync(socketPath + ".key", "k");
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(1);

            var home = Directory.CreateDirectory(Path.Combine(runtime, "home")).FullName;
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
            psi.Environment["BEAGLE_RUNTIME_DIR"] = runtime;
            psi.Environment["BEAGLE_SERVER_LOG"] = Path.Combine(runtime, "server.log");
            psi.Environment.Remove("BEAGLETERM_INSTANCE");
            foreach (var xdg in new[] { "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
                psi.Environment.Remove(xdg);

            using var relay = Process.Start(psi)!;
            var stderr = relay.StandardError.ReadToEndAsync();
            _ = relay.StandardOutput.ReadToEndAsync();
            try
            {
                using var cts = TestTimeouts.HangToken();
                var accepted = await listener.AcceptAsync(cts.Token);
                while (accepted.Available == 0)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    accepted.Poll(TimeSpan.FromMilliseconds(100), SelectMode.SelectRead);
                }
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
        finally
        {
            try { Directory.Delete(runtime, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>A stdin nobody types into: it ends only when the relay cancels the read.</summary>
    private sealed class NeverEndingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
