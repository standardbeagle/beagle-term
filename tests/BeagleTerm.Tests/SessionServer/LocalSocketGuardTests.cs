using System.Net.Sockets;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>Two servers on one socket: the second never takes it from a first that is alive, however the two interleave.</summary>
public sealed class LocalSocketGuardTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-guard-").FullName;
    private string SocketPath => Path.Combine(_dir, "s.sock");

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    /// <summary>A crash leaves the file. Servers starting together each find it dead; exactly one may end up serving.</summary>
    [Fact]
    public async Task OfManyStartingOverADeadSocket_OneServes_AndItsSocketStays()
    {
        using (var dead = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            dead.Bind(new UnixDomainSocketEndPoint(SocketPath));
            dead.Listen(1);
        }
        if (!File.Exists(SocketPath)) await File.WriteAllTextAsync(SocketPath, "");

        async Task<Socket?> StartAsync()
        {
            using var held = await LocalSocketGuard.LockForBindAsync(SocketPath, TestTimeouts.Hang, default);
            try { await LocalSocketGuard.ClearStaleOrThrowAsync(SocketPath, _ => { }, default); }
            catch (SocketInUseException) { return null; }
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(SocketPath));
            socket.Listen(LocalSocketGuard.Backlog);
            return socket;
        }

        var servers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(StartAsync)));
        try
        {
            Assert.Single(servers, s => s is not null);
            // It owns the socket and accepts nobody yet, as while it takes terminals over. It is still the one that serves.
            for (var i = 0; i < 20; i++) Assert.True(await LocalSocketGuard.IsAliveAsync(SocketPath, _ => { }, default));
        }
        finally { foreach (var s in servers) s?.Dispose(); }
    }

    [Fact]
    public async Task WhileAnotherIsBetweenItsProbeAndItsBind_OneIsRefused()
    {
        using var other = await LocalSocketGuard.LockForBindAsync(SocketPath, TestTimeouts.Hang, default);
        Assert.NotNull(other);
        await Assert.ThrowsAsync<SocketInUseException>(() => LocalSocketGuard.LockForBindAsync(SocketPath, TimeSpan.FromMilliseconds(100), default));
    }
}
