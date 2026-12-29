using System.Net;
using System.Net.Sockets;

namespace BeagleTerm.Mosh;

/// <summary>Why a <see cref="MoshConnection"/> is over.</summary>
public enum MoshEnd
{
    /// <summary>The program on the host ended.</summary>
    Host,

    /// <summary>Closed from this side.</summary>
    Closed,

    /// <summary>Not one answer came: UDP does not get through, or the server there is gone already.</summary>
    NoAnswer,
}

/// <summary>
/// A <see cref="MoshSession"/> on a UDP socket. A changed network, a sleep and packet loss need nothing of the caller: the host
/// answers to wherever the newest sealed datagram came from, and after a silence a new socket is used, in case what lies
/// between has forgotten the old one. Silence never ends it, however long, because nobody can tell it from a network that is away.
/// </summary>
internal sealed class MoshConnection : IDisposable
{
    /// <summary>After this long without a word, and each time again, another socket (and with it another port).</summary>
    internal static readonly TimeSpan NewSocketAfter = TimeSpan.FromSeconds(10);

    /// <summary>How long to go on saying that we leave, and to go on confirming that the host has ended.</summary>
    internal static readonly TimeSpan LeaveWithin = TimeSpan.FromSeconds(3);

    private readonly IReadOnlyList<IPEndPoint> _hosts;
    private readonly Action<MoshHostChange> _changed;
    private readonly TimeProvider _time;
    private readonly long _start;
    private readonly object _lock = new();
    private readonly MoshSession _session;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Socket? _socket;
    private long _socketSince;
    private IPEndPoint? _host;
    private long? _leaveBy;
    private bool _closeAsked;
    private int _disposed;

    /// <param name="hosts">Every address the host may have. All are tried until one answers; that one is kept.</param>
    /// <param name="changed">Each change of the screen, in order, on one thread at a time.</param>
    public MoshConnection(ReadOnlySpan<byte> key, IReadOnlyList<IPEndPoint> hosts, int cols, int rows,
        Action<MoshHostChange> changed, TimeProvider? time = null)
    {
        if (hosts.Count == 0) throw new ArgumentException("No address", nameof(hosts));
        _hosts = hosts;
        _changed = changed;
        _time = time ?? TimeProvider.System;
        _start = _time.GetTimestamp();
        _session = new MoshSession(key, cols, rows);
    }

    /// <summary>When the host was last heard from (UTC); null before the first time.</summary>
    public DateTimeOffset? LastHeard { get; private set; }

    /// <summary>Completes with the host's first answer.</summary>
    public Task Answered => _answered.Task;

    public int? RoundTrip { get { lock (_lock) return _session.RoundTrip; } }

    /// <summary>Called for each datagram of the host, after <see cref="LastHeard"/> has moved.</summary>
    public Action? Heard { private get; init; }

    private long Now => (long)_time.GetElapsedTime(_start).TotalMilliseconds;

    public int Malformed { get { lock (_lock) return _session.Malformed; } }

    public long Unconfirmed { get { lock (_lock) return _session.Unconfirmed; } }

    public void Type(ReadOnlySpan<byte> keys) => TryType(keys);

    /// <summary>What was typed and not confirmed, at most. More than anyone types into a silent host; a large paste waits for it.</summary>
    public const int MaxUnconfirmed = 1024 * 1024;

    /// <summary>False, and nothing is taken, when too much waits for the host already.</summary>
    public bool TryType(ReadOnlySpan<byte> keys)
    {
        lock (_lock)
        {
            if (_session.Unconfirmed > 0 && _session.Unconfirmed + keys.Length > MaxUnconfirmed) return false;
            _session.Type(keys);
        }
        Wake();
        return true;
    }

    /// <summary>
    /// Whether the receiver has room. While it has none, datagrams are left as if they were lost, which the host is used to: it
    /// sends what the screen has become by then.
    /// </summary>
    public Func<bool> Accepts { private get; init; } = () => true;

    public void Resize(int cols, int rows)
    {
        lock (_lock) _session.Resize(cols, rows);
        Wake();
    }

    /// <summary>Asks the host to end the session; <see cref="RunAsync"/> returns when it has confirmed that, or after a moment.</summary>
    public void Close()
    {
        lock (_lock) { _closeAsked = true; _session.Close(); }
        Wake();
    }

    /// <summary>For a test: as if the computer had come to another network.</summary>
    internal void ChangeSocket() { lock (_lock) OpenSocket(); Wake(); }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException) { } // awake already, or over
    }

    /// <summary>Runs the session to its end. Call it once.</summary>
    /// <param name="firstAnswerWithin">How long to wait for the first answer; from then on, for ever.</param>
    public async Task<MoshEnd> RunAsync(TimeSpan firstAnswerWithin, CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        try
        {
            while (true)
            {
                TimeSpan wait;
                lock (_lock)
                {
                    stop.Token.ThrowIfCancellationRequested(); // under the lock: Dispose forgets the key there
                    var now = Now;
                    if (Over(now, firstAnswerWithin) is { } end) return end;
                    if (_socket is null || now - Math.Max(_session.LastHeard ?? 0, _socketSince) > NewSocketAfter.TotalMilliseconds)
                    {
                        OpenSocket();
                        _host = null; // another of its addresses may be the good one from where this computer is now
                    }
                    foreach (var datagram in _session.Due(now)) Send(datagram);
                    wait = TimeSpan.FromMilliseconds(Math.Clamp(_session.NextDue(now) - now, 1, 250));
                }
                await _wake.WaitAsync(wait, stop.Token).ConfigureAwait(false);
            }
        }
        finally { Dispose(); }
    }

    private MoshEnd? Over(long now, TimeSpan firstAnswerWithin)
    {
        if (_session.CloseConfirmed) return MoshEnd.Closed;
        if (_session.LastHeard is null && now > firstAnswerWithin.TotalMilliseconds) return _closeAsked ? MoshEnd.Closed : MoshEnd.NoAnswer;
        if (!_session.EndedByHost && !_closeAsked) return null;
        _leaveBy ??= now + (long)LeaveWithin.TotalMilliseconds;
        return now < _leaveBy ? null : _session.EndedByHost ? MoshEnd.Host : MoshEnd.Closed;
    }

    /// <summary>The caller holds the lock.</summary>
    private void OpenSocket()
    {
        _socketSince = Now;
        Socket socket;
        try
        {
            if (Socket.OSSupportsIPv6)
            {
                socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
                socket.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            }
            else
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            }
            // Windows otherwise makes the next receive fail when a host says "nobody listens here" (SIO_UDP_CONNRESET).
            if (OperatingSystem.IsWindows()) socket.IOControl(unchecked((int)0x9800000C), [0], null);
        }
        catch (SocketException) { return; } // no network at all: tried again after NewSocketAfter
        _socket?.Dispose();
        _socket = socket;
        _ = ReceiveAsync(socket);
    }

    /// <summary>The caller holds the lock. A network that is away shows as an error here; the session sends again by itself.</summary>
    private void Send(byte[] datagram)
    {
        foreach (var host in _host is { } one ? [one] : _hosts)
        {
            try { _socket?.SendTo(datagram, For(_socket, host)); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }
    }

    private static IPEndPoint For(Socket socket, IPEndPoint host) =>
        socket.AddressFamily == AddressFamily.InterNetworkV6 && host.AddressFamily == AddressFamily.InterNetwork
            ? new IPEndPoint(host.Address.MapToIPv6(), host.Port) : host;

    private async Task ReceiveAsync(Socket socket)
    {
        var buffer = new byte[MoshSealer.Overhead + 2048 + 1];
        var from = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (true)
        {
            SocketReceiveFromResult got;
            try { got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, from, _stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException) { return; }
            // Too large to be the host's (Windows says so, Linux cuts it): no reason to keep the host's own waiting.
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize) { continue; }
            catch (SocketException)
            {
                // The network went away: the socket itself may live on.
                try { await Task.Delay(100, _stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException) { return; }
                lock (_lock) if (!ReferenceEquals(_socket, socket)) return;
                continue;
            }
            Take(buffer.AsSpan(0, got.ReceivedBytes), (IPEndPoint)got.RemoteEndPoint);
        }
    }

    private void Take(ReadOnlySpan<byte> datagram, IPEndPoint from)
    {
        // mosh-server answers from the address it was started on. From any other the seal could be good only with the host's help, and
        // then every address would go on being sent to.
        if (_hosts.FirstOrDefault(h => h.Port == from.Port && Plain(h.Address).Equals(Plain(from.Address))) is not { } host) return;
        var heard = false;
        lock (_lock)
        {
            if (_disposed != 0 || !Accepts()) return;
            var before = _session.LastHeard;
            var change = _session.Take(datagram, Now);
            // The seal says who sent it; where it came from only says which of the addresses to keep.
            if (_session.LastHeard is not null && (before is null || _session.LastHeard >= before) && change is not null | _session.LastHeard != before)
            {
                heard = true;
                LastHeard = _time.GetUtcNow();
                _host ??= host;
            }
            // Under the lock: two sockets may receive at the same time, and the order is the order of the screen.
            if (change is not null) _changed(change);
        }
        if (!heard) return;
        _answered.TrySetResult();
        Heard?.Invoke();
        Wake();
    }

    /// <summary>To compare by: IPv4 as IPv4, and without the number of the network card, which only one side may know.</summary>
    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4()
        : address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0 ? new IPAddress(address.GetAddressBytes()) : address;

    /// <summary>Ends it at once, saying nothing to the host, and forgets the key.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            _stop.Cancel();
            _socket?.Dispose();
            _session.Dispose();
        }
        Wake();
    }
}
