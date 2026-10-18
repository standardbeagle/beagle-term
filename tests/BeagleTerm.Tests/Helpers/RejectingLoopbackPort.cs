using System.Net;
using System.Net.Sockets;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A loopback port that fails an SSH connect at once: it accepts every connection and resets it
/// before the version exchange. For tests that only need to learn WHERE a connect went (the
/// host and port on Tmds.Ssh's <c>ConnectFailedException.ConnectionInfo</c>).
///
/// <para>
/// A closed port says the same thing, but on Windows a refused loopback SYN is retried — about
/// two seconds per connect — and those tests run in a serial collection, so every one of them
/// was two seconds of the gate's serial tail. A reset after accept also proves a little more: the
/// connect really reached this port, it did not merely fail to resolve or route.
/// </para>
/// </summary>
public sealed class RejectingLoopbackPort : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public RejectingLoopbackPort()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port { get; }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                using var socket = await _listener.AcceptSocketAsync(_cts.Token);
                socket.LingerState = new LingerOption(true, 0); // close = RST, not a graceful FIN
                socket.Close();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(5)); } catch { /* best effort */ }
        _cts.Dispose();
    }
}
