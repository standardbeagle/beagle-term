using System.Net;
using System.Net.Sockets;
using System.Reflection;
using BeagleTerm.App;
using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Opens the TCP connection of every SSH connect made from this computer, through whichever address
/// of the host answers: the addresses are tried in resolve order, each a short
/// <see cref="Stagger"/> after the one before it (at once when that one failed), and the first
/// connection that opens is kept.
///
/// <para>
/// Tmds.Ssh gives the name to one socket connect, which tries the addresses one after the other
/// under a single limit. A first address that swallows the connect (an IPv6 address over a VPN that
/// carries only IPv4; <c>localhost</c>, ::1 first on Windows, for a port forwarded on 127.0.0.1)
/// used the whole limit, and a host that answers was reported as not responding.
/// </para>
///
/// <para>
/// The library must still be given the name, not the address that answered: the name it is given is
/// the one the host key is checked and recorded under. No version up to 0.91.0 has a public way to
/// separate the two, so this replaces its private default connect (<see cref="EnsureInstalled"/>).
/// That delegate is only asked for connections dialled from here: a ProxyJump bastion is, the host
/// behind it is opened by the bastion and never resolved here. If an update of the library moves
/// the delegate, nothing is replaced and it dials as it always did;
/// <c>SshAddressDialTests</c> fails then.
/// </para>
/// </summary>
internal sealed class SshAddressDial(
    Func<string, CancellationToken, Task<IPAddress[]>> resolve,
    Func<IPEndPoint, CancellationToken, Task<Socket>> connect,
    TimeProvider? clock = null)
{
    /// <summary>How long an address may stay silent before the next one is tried beside it (RFC 8305's figure).</summary>
    internal static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(250);

    private static readonly SshAddressDial Direct = new(ResolveAsync, ConnectOneAsync);
    private static readonly AsyncLocal<SshAddressDial?> Override = new();
    private static readonly Lazy<bool> Installed = new(Install);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The dial in use. Tests set their own; it follows the async flow, so tests in parallel do not share it.</summary>
    internal static SshAddressDial Current
    {
        get => Override.Value ?? Direct;
        set => Override.Value = value;
    }

    /// <summary>An address and why it gave no connection; a cancellation means it had not answered when the race ended.</summary>
    internal readonly record struct Failure(IPAddress Address, Exception Error);

    /// <summary>
    /// The connection and the address it goes to, or neither and the failure to report: a refusal
    /// when there was one (that computer is there), else the first address's.
    /// </summary>
    internal readonly record struct Outcome(Socket? Socket, IPAddress? Address, Failure Failure);

    /// <summary>
    /// The host's addresses in resolve order; an address given as the host is its own. An IPv4 address
    /// in IPv6 form (<c>::ffff:10.0.0.7</c>) is given as the IPv4 one, which is how it is dialled.
    /// </summary>
    public async Task<IPAddress[]> AddressesAsync(string host, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, ct).ConfigureAwait(false);
        return addresses.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).Distinct().ToArray();
    }

    /// <summary>
    /// Tries the addresses until one answers, all have failed, or <paramref name="ct"/> ends the
    /// race. Does not throw for any of them. The caller owns the socket.
    /// </summary>
    public async Task<Outcome> RaceAsync(IReadOnlyList<IPAddress> addresses, int port, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfZero(addresses.Count);
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var errors = new Exception?[addresses.Count];
        var running = new List<Task<(int Index, Socket? Socket, Exception? Error)>>();
        var next = 0;
        try
        {
            while (true)
            {
                if (next < addresses.Count && !ct.IsCancellationRequested)
                {
                    running.Add(TryAsync(next, new IPEndPoint(addresses[next], port), race.Token));
                    next++;
                }
                if (running.Count == 0) break;

                var turn = next < addresses.Count && !ct.IsCancellationRequested
                    ? Task.Delay(Stagger, _clock, race.Token)
                    : null;
                var ended = await Task.WhenAny(turn is null ? running : running.Append(turn)).ConfigureAwait(false);
                if (ended == turn) continue;

                var attempt = (Task<(int Index, Socket? Socket, Exception? Error)>)ended;
                running.Remove(attempt);
                var (index, socket, error) = await attempt.ConfigureAwait(false);
                if (socket is not null) return new Outcome(socket, addresses[index], default);
                errors[index] = error;
            }
        }
        finally
        {
            race.Cancel();
            foreach (var loser in running) _ = CloseAsync(loser);
        }

        var failures = addresses
            .Select((address, i) => new Failure(address, errors[i] ?? new OperationCanceledException(ct)))
            .ToList();
        var refused = failures.FindIndex(f => f.Error is SocketException { SocketErrorCode: SocketError.ConnectionRefused });
        return new Outcome(null, null, failures[Math.Max(refused, 0)]);
    }

    private async Task<(int, Socket?, Exception?)> TryAsync(int index, IPEndPoint endPoint, CancellationToken ct)
    {
        try { return (index, await connect(endPoint, ct).ConfigureAwait(false), null); }
        catch (Exception ex) { return (index, null, ex); }
    }

    /// <summary>A connection that opened as the race ended is nobody's.</summary>
    private static async Task CloseAsync(Task<(int Index, Socket? Socket, Exception? Error)> loser)
        => (await loser.ConfigureAwait(false)).Socket?.Dispose();

    private static Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);

    private static async Task<Socket> ConnectOneAsync(IPEndPoint endPoint, CancellationToken ct)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endPoint, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // --- Tmds.Ssh's private default connect ---

    /// <summary>
    /// Makes Tmds.Ssh dial through this class, for the whole process. Called where a client is
    /// built. False when the library no longer has the members this needs, and it dials itself.
    /// </summary>
    public static bool EnsureInstalled() => Installed.Value;

    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    private static LibraryContext? _library;

    private static bool Install()
    {
        try
        {
            var library = typeof(SshClient).Assembly;
            var connect = library.GetType("Tmds.Ssh.Connect")?.GetField("_defaultConnect", Any);
            if (connect is not { IsStatic: true, IsInitOnly: false }
                || LibraryContext.Find(library) is not { } found)
            {
                DiagnosticLog.Log("[SshAddressDial] this Tmds.Ssh has no connect to replace; it tries a host's addresses itself");
                return false;
            }
            _library = found;
            connect.SetValue(null, Delegate.CreateDelegate(connect.FieldType,
                typeof(SshAddressDial).GetMethod(nameof(DialForLibraryAsync), Any)!));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or MemberAccessException or AmbiguousMatchException)
        {
            DiagnosticLog.Log($"[SshAddressDial] could not replace the connect of Tmds.Ssh; it tries a host's addresses itself: {ex}");
            return false;
        }
    }

    /// <summary>What the library's own connect does (its <c>Connect.TcpConnectAsync</c>), over the race.</summary>
    private static async ValueTask<Stream> DialForLibraryAsync(object context, CancellationToken ct)
    {
        var library = _library!;
        // First, as in the library: SshTcpConnectWatch times the resolve and the race from here.
        library.LogConnect(context);
        var (host, port, keepAlive) = library.Read(context);

        var dial = Current;
        var addresses = await dial.AddressesAsync(host, ct).ConfigureAwait(false);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);

        var outcome = await dial.RaceAsync(addresses, port, ct).ConfigureAwait(false);
        if (outcome.Socket is not { } socket)
        {
            DiagnosticLog.Log($"[SshAddressDial] {host}:{port}: no answer from {string.Join(", ", addresses.AsEnumerable())}" +
                              $" ({outcome.Failure.Address}: {outcome.Failure.Error.Message})");
            ct.ThrowIfCancellationRequested();
            throw outcome.Failure.Error;
        }
        if (!outcome.Address!.Equals(addresses[0]))
            DiagnosticLog.Log($"[SshAddressDial] {host}:{port}: connected to {outcome.Address}; {addresses[0]} did not answer first");

        try
        {
            library.SetHostAddress(context, outcome.Address);
            socket.NoDelay = true;
            if (keepAlive) socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The members of the library's internal <c>ConnectContext</c> its own connect uses.</summary>
    private sealed record LibraryContext(
        PropertyInfo EndPoint, PropertyInfo Host, PropertyInfo Port, PropertyInfo KeepAlive,
        MethodInfo Log, MethodInfo SetAddress)
    {
        public static LibraryContext? Find(Assembly library)
        {
            var context = library.GetType("Tmds.Ssh.ConnectContext");
            var endPoint = context?.GetProperty("EndPoint", Any);
            var host = endPoint?.PropertyType.GetProperty("Host", Any);
            var port = endPoint?.PropertyType.GetProperty("Port", Any);
            var keepAlive = context?.GetProperty("TcpKeepAlive", Any);
            var log = context?.GetMethod("LogConnect", Any, Type.EmptyTypes);
            var setAddress = context?.GetMethod("SetHostIPAddress", Any, [typeof(IPAddress)]);
            return host?.PropertyType == typeof(string) && port?.PropertyType == typeof(int)
                   && keepAlive?.PropertyType == typeof(bool) && log is not null && setAddress is not null
                ? new LibraryContext(endPoint!, host, port, keepAlive, log, setAddress)
                : null;
        }

        public (string Host, int Port, bool KeepAlive) Read(object context)
        {
            var endPoint = EndPoint.GetValue(context)!;
            return ((string)Host.GetValue(endPoint)!, (int)Port.GetValue(endPoint)!, (bool)KeepAlive.GetValue(context)!);
        }

        public void LogConnect(object context) => Log.Invoke(context, BindingFlags.DoNotWrapExceptions, null, null, null);

        public void SetHostAddress(object context, IPAddress address)
            => SetAddress.Invoke(context, BindingFlags.DoNotWrapExceptions, null, [address], null);
    }
}
