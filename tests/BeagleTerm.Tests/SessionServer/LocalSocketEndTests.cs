using System.Net.Sockets;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The end of a local connection reaches whoever reads it, also when the read was posted at the moment the other side left
/// (<see cref="LocalSocketStream"/>; model <c>local-socket-end</c>). The first tests play the read that misses it; the last two use real
/// sockets, where only Windows misses any.
/// </summary>
public sealed class LocalSocketEndTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly byte[] _buffer = new byte[16];
    private int _reads;

    /// <summary>A read that ends only by its token.</summary>
    private static async ValueTask<int> UntilCancelled(CancellationToken stop)
    {
        await Task.Delay(Timeout.Infinite, stop);
        return -1;
    }

    [Fact]
    public async Task AnEndThatTheReadMissed_IsFoundByTheFirstLook()
    {
        using var reader = new MissedEndReader((_, stop) => ++_reads == 1 ? UntilCancelled(stop) : ValueTask.FromResult(0), () => true, _clock);
        var read = reader.ReadAsync(_buffer, CancellationToken.None).AsTask();
        Assert.False(read.IsCompleted);

        _clock.Advance(MissedEndReader.Looks[0]);

        Assert.Equal(0, await read.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(2, _reads);
    }

    [Fact]
    public async Task AnEndThatComesAndIsMissedLater_IsFoundByALaterLook()
    {
        var gone = false;
        using var reader = new MissedEndReader((_, stop) => ++_reads == 1 ? UntilCancelled(stop) : ValueTask.FromResult(0), () => gone, _clock);
        var read = reader.ReadAsync(_buffer, CancellationToken.None).AsTask();
        for (var i = 0; i < 60; i++) _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(read.IsCompleted);

        gone = true;
        _clock.Advance(MissedEndReader.Looks[^1]);

        Assert.Equal(0, await read.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task ASilentConnection_KeepsItsOneRead_AndGetsWhatComes()
    {
        var comes = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new MissedEndReader((_, stop) => { _reads++; return new ValueTask<int>(comes.Task.WaitAsync(stop)); }, () => false, _clock);
        var read = reader.ReadAsync(_buffer, CancellationToken.None).AsTask();
        for (var i = 0; i < 60; i++) _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(read.IsCompleted);

        comes.SetResult(7);

        Assert.Equal(7, await read.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(1, _reads);
    }

    /// <summary>The bytes came between the look and its cancel: the read has them and returns them. The next one is not cancelled by that look.</summary>
    [Fact]
    public async Task BytesThatCameWithTheLook_AreNotLost()
    {
        var comes = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new MissedEndReader((_, stop) => ++_reads == 1 ? new ValueTask<int>(comes.Task)
            : stop.IsCancellationRequested ? ValueTask.FromCanceled<int>(stop) : ValueTask.FromResult(3), () => true, _clock);
        var read = reader.ReadAsync(_buffer, CancellationToken.None).AsTask();
        _clock.Advance(MissedEndReader.Looks[0]);
        comes.SetResult(7);

        Assert.Equal(7, await read.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(3, await reader.ReadAsync(_buffer, CancellationToken.None).AsTask().WaitAsync(TestTimeouts.Hang));
        Assert.Equal(2, _reads);
    }

    [Fact]
    public async Task TheCallersCancel_EndsTheRead_AndStartsNoOther()
    {
        using var reader = new MissedEndReader((_, stop) => { _reads++; return UntilCancelled(stop); }, () => false, _clock);
        using var caller = new CancellationTokenSource();
        var read = reader.ReadAsync(_buffer, caller.Token).AsTask();

        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(1, _reads);
    }

    // Without the look Windows misses one end in some hundreds to thousands, so these rounds often catch a missing look, not always;
    // the tests above do every time. Elsewhere none is missed, and a few rounds do.
    private static readonly int Rounds = OperatingSystem.IsWindows() ? 3000 : 100;

    [Fact]
    public Task WhenTheServerLeaves_TheClientReadsTheEnd_EveryTime() => LeaveAsync(serverLeaves: true);

    [Fact]
    public Task WhenAProgramLeaves_TheServerReadsTheEnd_EveryTime() => LeaveAsync(serverLeaves: false);

    private static async Task LeaveAsync(bool serverLeaves)
    {
        using var dir = ShortSocketDir.Create("le");
        var at = new UnixDomainSocketEndPoint(Path.Combine(dir.Path, "s.sock"));
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(at);
        listener.Listen(4);
        var random = new Random(1);
        for (var i = 0; i < Rounds; i++)
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var accepting = listener.AcceptAsync();
            await socket.ConnectAsync(at).WaitAsync(TestTimeouts.Hang);
            await using var server = new ServerClient(await accepting.WaitAsync(TestTimeouts.Hang));
            await using var stream = LocalSocketStream.Over(socket, ownsSocket: false);
            using var client = new StreamReader(stream);

            var spin = random.Next(3000);
            var leaving = Task.Run(async () =>
            {
                Thread.SpinWait(spin);
                if (serverLeaves) await server.DisposeAsync();
                else socket.Dispose();
            });
            var line = serverLeaves ? client.ReadLineAsync() : server.ReadLineAsync();
            Assert.Null(await line.WaitAsync(TestTimeouts.Hang));
            await leaving.WaitAsync(TestTimeouts.Hang);
        }
    }
}
