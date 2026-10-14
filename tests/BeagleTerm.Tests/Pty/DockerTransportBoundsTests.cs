using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The Docker transport's blocking calls are bounded. <c>WaitForExit</c> ignored its timeout and
/// blocked on an untokened inspect, and the stream adapter's synchronous Read/Write blocked on the
/// async call with <see cref="CancellationToken.None"/>: a Docker daemon that accepted the
/// connection and never answered held the caller forever, and nothing could release it.
/// </summary>
public sealed class DockerTransportBoundsTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>A call that never completes and ignores its token — the worst a daemon can do.</summary>
    private static Task<T> Never<T>() => new TaskCompletionSource<T>().Task;

    [Fact]
    public async Task WaitForExit_AgainstAnInspectThatNeverAnswers_GivesUpAtItsTimeout()
    {
        var exited = await Task.Run(() => DockerPtyTransport.WaitForExecExit(_ => Never<bool>(), timeoutMs: 200))
            .WaitAsync(Bound);

        Assert.False(exited); // not proven exited
    }

    [Fact]
    public async Task WaitForExit_PollsUntilTheExecHasExited()
    {
        var calls = 0;
        var exited = await Task.Run(() => DockerPtyTransport.WaitForExecExit(
            _ => Task.FromResult(Interlocked.Increment(ref calls) < 3), timeoutMs: 5_000)).WaitAsync(Bound);

        Assert.True(exited);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void WaitForExit_AnInspectThatFails_StillReadsAsExited()
        => Assert.True(DockerPtyTransport.WaitForExecExit(
            _ => Task.FromException<bool>(new InvalidOperationException("no such exec")), timeoutMs: 1_000));

    private sealed class Inner : IDisposable
    {
        public int Disposed;
        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    [Fact]
    public async Task AReadBlockedOnASilentDaemon_IsReleasedByClosingTheStream_AsEndOfStream()
    {
        var inner = new Inner();
        var adapter = new MultiplexedStreamAdapter(
            (_, _, _, _) => Never<int>(), (_, _, _, _) => Task.CompletedTask, inner);
        var buffer = new byte[16];

        var read = Task.Run(() => adapter.Read(buffer, 0, buffer.Length));
        await Task.Delay(50);
        Assert.False(read.IsCompleted); // a terminal with nothing to say is not broken
        adapter.Dispose();

        Assert.Equal(0, await read.WaitAsync(Bound));
        Assert.Equal(1, inner.Disposed);
    }

    [Fact]
    public async Task AWriteTheDaemonNeverAccepts_FailsAtTheWriteTimeout()
    {
        using var adapter = new MultiplexedStreamAdapter(
            (_, _, _, _) => Task.FromResult(0), (_, _, _, _) => Never<int>(), new Inner())
        {
            WriteTimeout = 100,
        };

        var write = Task.Run(() => adapter.Write(new byte[] { 1 }, 0, 1));

        await Assert.ThrowsAsync<IOException>(() => write.WaitAsync(Bound));
    }

    [Fact]
    public async Task AnAsyncRead_HonoursItsCallersToken()
    {
        using var adapter = new MultiplexedStreamAdapter(
            (_, _, _, _) => Never<int>(), (_, _, _, _) => Task.CompletedTask, new Inner());
        using var cts = new CancellationTokenSource();

        var read = adapter.ReadAsync(new byte[8], 0, 8, cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Bound));
    }
}
