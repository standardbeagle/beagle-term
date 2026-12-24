using BeagleTerm.Utilities;
using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>Where a host's port is reachable on this computer. <paramref name="Own"/>: the forward this call started; null when it was there.</summary>
internal readonly record struct ReachedPort(int LocalPort, bool Forwarded, object? Own);

/// <summary>The window's forwards, as <see cref="PortLeases"/> needs them (<see cref="PortForwardMessageHandler"/>).</summary>
internal interface IPortForwards
{
    /// <summary>Forwards a host's port here, or finds the forward it has; null when it cannot be. <paramref name="host"/> is a connection key.</summary>
    ReachedPort? Ensure(string? host, int remotePort);
    /// <summary>Stops the forward <paramref name="own"/> names, unless it is gone or the user has asked for that port since.</summary>
    void Stop(string? host, int remotePort, object own);
}

/// <summary>
/// A program's own port at the same number on this computer, for as long as it needs it: <c>window.call {domain:"window",
/// cmd:"forwardPort" | "releasePort"}</c>, <c>bctl port forward</c>. What a sign-in needs whose page returns to a fixed
/// <c>localhost</c> port, when somebody else opens the page.
///
/// <para>The rule is <c>bctl open</c>'s, which forwards a port by naming it in an address: a host's terminals may bring their OWN
/// host's loopback port here, which is where the call came from and never something it says. The same number or nothing:
/// a page that returns to another one is lost.</para>
///
/// <para>A lease lasts <see cref="Term"/> unless asked for again, and ends with <c>releasePort</c>. The forward stops with its
/// last lease, but only one a lease started: a forward the user already had stays theirs.</para>
/// </summary>
internal sealed class PortLeases(IPortForwards forwards, TimeProvider? time = null) : IDisposable
{
    internal static readonly TimeSpan Term = TimeSpan.FromMinutes(15);
    internal const int MaxLeases = 64;

    private sealed class Port(object? own)
    {
        /// <summary>The forward the first lease started; null when there was one already.</summary>
        public object? Own { get; } = own;
        public Dictionary<object, Lease> Holders { get; } = [];
    }

    /// <summary>One taking of a port. A renewal is a new one, so the timer of the one before it ends nothing.</summary>
    private sealed class Lease { public ITimer? Timer; }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly CallbackGuard _expiryGuard = new("port lease expiry", m => DiagnosticLog.Log(m), time);
    private readonly Dictionary<(string Host, int Port), Port> _ports = [];
    private bool _disposed;

    /// <summary>Takes (or renews) <paramref name="holder"/>'s lease. Null when it holds; else why not, for the user.</summary>
    public string? Take(string? host, int port, object holder)
    {
        lock (_lock)
        {
            if (_disposed) return "The window is closing";
            var key = (host ?? "", port);
            _ports.TryGetValue(key, out var held);
            if (held?.Holders.ContainsKey(holder) != true && _ports.Values.Sum(p => p.Holders.Count) >= MaxLeases) return "Too many ports are held";
            if (held is null)
            {
                if (forwards.Ensure(host, port) is not { } reached) return $"Port {port} could not be reached on that host";
                if (reached.LocalPort != port)
                {
                    if (reached.Own is { } other) forwards.Stop(host, port, other);
                    return $"Port {port} is in use on the window's computer";
                }
                _ports[key] = held = new Port(reached.Own);
            }
            else if (forwards.Ensure(host, port) is var now && (now is not { Own: null } || now.Value.LocalPort != port))
            {
                // It was there and is not any more: the user stopped it, or its connection went. A renewal does not undo that.
                if (now?.Own is { } anew) forwards.Stop(host, port, anew);
                foreach (var lease in held.Holders.Values) lease.Timer?.Dispose();
                _ports.Remove(key);
                return $"Port {port} was closed on the window's computer";
            }
            if (held.Holders.Remove(holder, out var before)) before.Timer?.Dispose();
            var taken = new Lease();
            held.Holders[holder] = taken;
            taken.Timer = _time.CreateTimer(_ => _expiryGuard.Invoke(() => Release(host, port, holder, taken)), null, Term, Timeout.InfiniteTimeSpan);
            return null;
        }
    }

    public void Release(string? host, int port, object holder) => Release(host, port, holder, null);

    private void Release(string? host, int port, object holder, Lease? only)
    {
        lock (_lock)
        {
            var key = (host ?? "", port);
            if (!_ports.TryGetValue(key, out var held) || !held.Holders.TryGetValue(holder, out var lease) || (only is not null && only != lease)) return;
            held.Holders.Remove(holder);
            lease.Timer?.Dispose();
            if (held.Holders.Count > 0) return;
            _ports.Remove(key);
            if (held.Own is { } own) forwards.Stop(host, port, own);
        }
    }

    /// <summary>The two window calls. <paramref name="host"/> is the host whose daemon asked.</summary>
    public WindowHub.Answer Answer(string cmd, string? host, JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("port", out var p) || p.ValueKind != JsonValueKind.Number
            || !p.TryGetInt32(out var port) || port is < 1 or > 65535)
            return new(false, null, "invalid", "'port' is a number from 1 to 65535");
        // Two programs may each hold the same port; a holder names itself so one's release is not the other's.
        var holder = "call:" + (a.TryGetProperty("holder", out var h) && h.ValueKind == JsonValueKind.String && h.GetString() is { Length: <= 64 } id ? id : "");
        if (cmd == "releasePort")
        {
            Release(host, port, holder);
            return new(true, JsonSerializer.SerializeToElement(new { released = true }), null, null);
        }
        return Take(host, port, holder) is { } why
            ? new(false, null, "failed", why)
            : new(true, JsonSerializer.SerializeToElement(new { port, seconds = (int)Term.TotalSeconds }), null, null);
    }

    /// <summary>The forwards end with the window's connections; only the timers have to stop.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var lease in _ports.Values.SelectMany(p => p.Holders.Values)) lease.Timer?.Dispose();
            _ports.Clear();
        }
    }
}
