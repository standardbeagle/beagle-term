using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Mosh;

namespace BeagleTerm.Tests.Mosh;

/// <summary>
/// A <see cref="PretendMoshHost"/> on a UDP socket of 127.0.0.1, with the network and the program in the test's hand: while it is
/// <see cref="Away"/>, no datagram is taken or sent. It answers each datagram with what it has to say.
/// </summary>
internal sealed class LoopbackMoshHost : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop = new();
    private readonly PretendMoshHost _host;
    private readonly object _lock = new();
    private EndPoint? _client;
    private bool _away, _ended;
    private int _heard;
    private int? _typedAtEnd;

    public LoopbackMoshHost()
    {
        _host = new PretendMoshHost(Key);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _ = RunAsync();
    }

    public byte[] Key { get; } = RandomNumberGenerator.GetBytes(16);
    public IPEndPoint Address => (IPEndPoint)_socket.LocalEndPoint!;

    /// <summary>What a window would hand over for it: with a key of its own, since that one is wiped.</summary>
    public MoshStart Start() => new([Address], [.. Key]);

    public bool Away { get { lock (_lock) return _away; } set { lock (_lock) _away = value; } }

    /// <summary>The program has ended: by itself, or because the client left.</summary>
    public bool Ended { get { lock (_lock) return _ended; } }

    /// <summary>Datagrams of the client that arrived.</summary>
    public int Heard { get { lock (_lock) return _heard; } }

    /// <summary>What reached the program: nothing more once it has ended.</summary>
    public string Typed { get { lock (_lock) return Encoding.UTF8.GetString([.. _host.Typed.Take(_typedAtEnd ?? int.MaxValue)]); } }
    public (int Cols, int Rows) Size { get { lock (_lock) return _host.Sizes[^1]; } }

    public void Print(string output)
    {
        lock (_lock)
        {
            _host.Print(Encoding.UTF8.GetBytes(output));
            Say();
        }
    }

    public void EndProgram()
    {
        lock (_lock)
        {
            _ended = true;
            _typedAtEnd ??= _host.Typed.Count;
            Say();
        }
    }

    private async Task RunAsync()
    {
        var buffer = new byte[4096];
        while (true)
        {
            SocketReceiveFromResult got;
            try { got = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            lock (_lock)
            {
                if (_away) continue;
                _heard++;
                _client = got.RemoteEndPoint;
                _host.Take(buffer.AsSpan(0, got.ReceivedBytes).ToArray());
                _ended |= _host.ClientLeft;
                Say();
            }
        }
    }

    /// <summary>The caller holds the lock.</summary>
    private void Say()
    {
        if (_away || _client is null) return;
        var datagrams = _host.ClientLeft
            ? _host.Seal(new MoshInstruction(_host.Confirmed, _host.Confirmed, MoshInstruction.Shutdown, _host.Confirmed, []))
            : _ended ? _host.SayBye() : _host.Send();
        try { foreach (var datagram in datagrams) _socket.SendTo(datagram, _client); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } // that client's socket is closed
    }

    public void Dispose()
    {
        _stop.Cancel();
        _socket.Dispose();
        lock (_lock) _host.Dispose();
    }
}
