using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The end of a program in a terminal the window runs itself. A short command is over before the transport can listen for
/// its end, and on Windows its output never ends either, so the terminal stayed "running" for good.
/// </summary>
[Collection(PtyTransportOverrideCollection.Name)]
public sealed class LocalTerminalExitTests : IDisposable
{
    public void Dispose() => PtySession.TransportOverrideForTest = null;

    [Fact]
    public void AnExitBeforeTheTransportListened_IsToldOnce()
    {
        var pty = new OpenPty { Ended = true };
        using var transport = new LocalPtyTransport();
        var told = new List<int>();
        transport.ProcessExited += (_, code) => told.Add(code);

        transport.Listen(pty);
        pty.RaiseExited(); // the event comes as well

        Assert.Equal([4], told);
    }

    [Fact]
    public void AnExitWhileTheTransportListens_IsToldOnce()
    {
        var pty = new OpenPty();
        using var transport = new LocalPtyTransport();
        var told = new List<int>();
        transport.ProcessExited += (_, code) => told.Add(code);

        transport.Listen(pty);
        Assert.Empty(told);
        pty.RaiseExited();

        Assert.Equal([4], told);
    }

    /// <summary>The transport tells of the end while it is still starting: the session has no read to bound yet.</summary>
    [Fact]
    public async Task AnExitDuringTheStart_EndsTheSession_WhenTheOutputNeverEnds()
    {
        PtySession.TransportOverrideForTest = _ => new EndsWhileStarting();
        using var session = new PtySession("ends-while-starting");
        var exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += (_, e) => exited.TrySetResult(e.ExitCode);

        await session.StartAttachedAsync(new WorkspaceTransportConfig { Hostname = "test" }, "remote-1", 80, 24);

        Assert.Equal(4, await exited.Task.WaitAsync(TestTimeouts.Hang));
        Assert.False(session.IsRunning);
    }

    /// <summary>A local transport over a program that is over before the transport can listen.</summary>
    private sealed class EndsWhileStarting : IPtyTransport
    {
        private readonly LocalPtyTransport _inner = new();
        public int Pid => _inner.Pid;
        public Stream ReaderStream => _inner.ReaderStream;
        public Stream WriterStream => _inner.WriterStream;
        public string TransportKind => _inner.TransportKind;
        public string Host => _inner.Host;
        public event EventHandler<int>? ProcessExited { add => _inner.ProcessExited += value; remove => _inner.ProcessExited -= value; }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add => _inner.Disconnected += value; remove => _inner.Disconnected -= value; }

        public Task StartAsync(TransportStartOptions options, CancellationToken ct = default)
        {
            _inner.Listen(new OpenPty { Ended = true });
            return Task.CompletedTask;
        }

        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int timeoutMs) => _inner.WaitForExit(timeoutMs);
        public void Dispose() => _inner.Dispose();
    }

    /// <summary>A terminal whose output never ends; its program ends (code 4) when the test says so.</summary>
    private sealed class OpenPty : IPtyConnection
    {
        public volatile bool Ended;
        public Stream ReaderStream { get; } = new NeverEndingStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4247;
        public int ExitCode => 4;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => Ended;
        public void RaiseExited()
        {
            Ended = true;
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                binder: null, args: [4], culture: null)!);
        }
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }
}
