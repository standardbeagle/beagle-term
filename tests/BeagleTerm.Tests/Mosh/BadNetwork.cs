using System.Net;
using System.Net.Sockets;

namespace BeagleTerm.Tests.Mosh;

/// <summary>A relay between a client and a server on UDP that loses, holds up and repeats datagrams, and can move the client to another address.</summary>
internal sealed class BadNetwork : IDisposable
{
    private readonly IPEndPoint _server;
    private readonly Socket _near = Bound(IPAddress.Loopback);
    private readonly CancellationTokenSource _stop = new();
    private readonly Random _random = new(3);
    private Socket _far = Bound(IPAddress.Any);
    private EndPoint? _client;

    public BadNetwork(IPEndPoint server)
    {
        _server = server;
        _ = PumpAsync(_near, toServer: true);
        _ = PumpAsync(_far, toServer: false);
    }

    public IPEndPoint Address => (IPEndPoint)_near.LocalEndPoint!;
    public volatile int LossPercent;
    public volatile int DelayMs;
    public volatile bool ToServerBlocked, ToClientBlocked;
    public int ToServer, ToClient;

    /// <summary>From here on the server sees the client at another port, and what it sends to the old one is lost.</summary>
    public void MoveClient()
    {
        var old = _far;
        _far = Bound(IPAddress.Any);
        _ = PumpAsync(_far, toServer: false);
        old.Dispose();
    }

    private static Socket Bound(IPAddress address)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(address, 0));
        return socket;
    }

    private async Task PumpAsync(Socket from, bool toServer)
    {
        var buffer = new byte[65536];
        while (true)
        {
            SocketReceiveFromResult got;
            try { got = await from.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token); }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException) { return; }
            catch (SocketException) { if (_stop.IsCancellationRequested || !ReferenceEquals(from, _near) && !ReferenceEquals(from, _far)) return; continue; }
            if (toServer) { _client = got.RemoteEndPoint; Interlocked.Increment(ref ToServer); }
            else Interlocked.Increment(ref ToClient);
            if (toServer ? ToServerBlocked : ToClientBlocked) continue;
            bool lost, twice;
            int delay;
            lock (_random) (lost, twice, delay) = (_random.Next(100) < LossPercent, LossPercent > 0 && _random.Next(10) == 0, _random.Next(DelayMs + 1));
            if (lost) continue;
            var datagram = buffer.AsSpan(0, got.ReceivedBytes).ToArray();
            _ = DeliverAsync(datagram, toServer, delay);
            if (twice) _ = DeliverAsync(datagram, toServer, delay * 2);
        }
    }

    private async Task DeliverAsync(byte[] datagram, bool toServer, int delay)
    {
        try
        {
            if (delay > 0) await Task.Delay(delay, _stop.Token);
            if (toServer) _far.SendTo(datagram, _server);
            else if (_client is { } client) _near.SendTo(datagram, client);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _near.Dispose();
        _far.Dispose();
    }
}
