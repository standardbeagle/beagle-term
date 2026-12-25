using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>One host and the switch: <see cref="Same"/>, <see cref="Waiting"/> or <see cref="Differs"/>.</summary>
internal sealed record SavedScreensHost(string Host, string State)
{
    /// <summary>It took what was chosen on this computer, or nobody chose and it has the default, or its session server is too old to save anything.</summary>
    internal const string Same = "same";
    /// <summary>It has not confirmed it yet. It is asked again.</summary>
    internal const string Waiting = "waiting";
    /// <summary>It keeps a newer choice, made on another computer.</summary>
    internal const string Differs = "differs";
}

/// <summary>
/// Settings > Privacy > Save the last lines of each terminal, on every host this window is connected to: each saves its own
/// terminals' lines, and the one switch is this computer's. What the user chose here is told to a host when the window is
/// connected to it, and to all of them when it changes (<c>savedScreens.changed</c> of this computer's daemon, also for another
/// window's change), until the host has confirmed it. With it goes when it was chosen: a host keeps the newest choice, so a
/// computer where it was turned on long ago does not undo an off (statewalk model saved-screens-on-hosts).
/// <para>
/// Where the user never chose, nothing is told: a host's own default is the same. It uses only connections that are up.
/// </para>
/// </summary>
internal sealed class SavedScreensOnHosts(TimeProvider? time = null) : IDisposable
{
    private const string Get = "savedScreens.get", Set = "savedScreens.set", Changed = "savedScreens.changed";
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, Host> _hosts = new(StringComparer.Ordinal);
    private HostLink? _local;
    private bool _disposed;

    private sealed class Host(HostLink link)
    {
        public readonly HostLink Link = link;
        public readonly CancellationTokenSource Gone = new();
        public string? State = SavedScreensHost.Waiting;
        public RetriedPass? Tell;
    }

    /// <summary>The window is connected to a host, or connected again.</summary>
    public void Linked(HostLink link)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (IsLocal(link))
            {
                if (_local is { } was) was.Bridge.NotificationReceived -= OnLocal;
                _local = link;
                link.Bridge.NotificationReceived += OnLocal;
            }
            else
            {
                if (_hosts.Remove(link.Id, out var was)) was.Gone.Cancel();
                var host = _hosts[link.Id] = new Host(link);
                host.Tell = new RetriedPass(ct => TellAsync(host, ct), _time, host.Gone.Token, run => _ = Task.Run(run), Log);
                host.Tell.Kick();
                return;
            }
        }
        TellAll();
    }

    /// <summary>The connection ended. One that was replaced already changes nothing.</summary>
    public void Unlinked(HostLink link)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_local?.Bridge, link.Bridge))
            {
                link.Bridge.NotificationReceived -= OnLocal;
                _local = null;
            }
            else if (_hosts.TryGetValue(link.Id, out var host) && ReferenceEquals(host.Link.Bridge, link.Bridge))
            {
                _hosts.Remove(link.Id);
                host.Gone.Cancel();
            }
        }
    }

    /// <summary>The choice changed: every host is asked again.</summary>
    public void TellAll()
    {
        lock (_gate)
            foreach (var host in _hosts.Values)
            {
                host.State = SavedScreensHost.Waiting;
                host.Tell!.Kick();
            }
    }

    /// <summary>The connected hosts by name. None is listed while this computer's own choice cannot be asked for.</summary>
    public IReadOnlyList<SavedScreensHost> Hosts
    {
        get
        {
            lock (_gate)
                return [.. _hosts.Values.Where(h => h.State is not null).Select(h => new SavedScreensHost(h.Link.Config.HostLabel, h.State!)).OrderBy(h => h.Host, StringComparer.Ordinal)];
        }
    }

    /// <summary><see cref="Hosts"/>, once each has answered or <paramref name="atMost"/> has passed.</summary>
    public async Task<IReadOnlyList<SavedScreensHost>> SettledAsync(TimeSpan atMost)
    {
        var since = _time.GetTimestamp();
        while (true)
        {
            var now = Hosts;
            if (now.All(h => h.State != SavedScreensHost.Waiting) || _time.GetElapsedTime(since) >= atMost) return now;
            await Task.Delay(TimeSpan.FromMilliseconds(50), _time).ConfigureAwait(false);
        }
    }

    /// <returns>False: it has to be told again.</returns>
    private async Task<bool> TellAsync(Host host, CancellationToken ct)
    {
        HostLink? local;
        lock (_gate) local = _local;
        // Its link asks again.
        if (local is null) return true;
        // Read for every host and every try: what is told is never older than the last change.
        var mine = await CallAsync(local.Bridge, Get, new { }, ct).ConfigureAwait(false);
        if (mine.IsError) return Settle(host, null, mine.Error!.Code == JsonRpcProtocol.MethodNotFound);
        if (ChoiceIn(mine) is not { } choice) return Settle(host, SavedScreensHost.Same, true);

        var reply = await CallAsync(host.Link.Bridge, Set, new { on = choice.On, at = choice.At }, ct).ConfigureAwait(false);
        if (reply.IsError)
            return reply.Error!.Code == JsonRpcProtocol.MethodNotFound ? Settle(host, SavedScreensHost.Same, true) : Settle(host, SavedScreensHost.Waiting, false);
        // It holds the choice in memory only, and would forget it when its session server ends.
        if (reply.Result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("kept", out var kept) && kept.ValueKind == JsonValueKind.False)
            return Settle(host, SavedScreensHost.Waiting, false);
        return Settle(host, ChoiceIn(reply) is { } theirs && theirs.On != choice.On ? SavedScreensHost.Differs : SavedScreensHost.Same, true);
    }

    private bool Settle(Host host, string? state, bool done)
    {
        lock (_gate) host.State = state;
        return done;
    }

    private static (bool On, long At)? ChoiceIn(JsonRpcResponse reply) =>
        reply.Result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("choice", out var c) && c.ValueKind == JsonValueKind.Object
            && c.TryGetProperty("on", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False
            && c.TryGetProperty("at", out var at) && at.TryGetInt64(out var ms) ? (on.GetBoolean(), ms) : null;

    private async Task<JsonRpcResponse> CallAsync(ISessionBridge bridge, string method, object args, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(CallBudget, _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        return await bridge.SendRequestAsync(method, args, both.Token).WaitAsync(both.Token).ConfigureAwait(false);
    }

    private void OnLocal(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Method == Changed) TellAll();
    }

    private static bool IsLocal(HostLink link) => link.Config.ServedByLocalDaemon || link.Config.ConnectionKey == TransportConfig.LocalConnectionKey;

    private static void Log(string line) => DiagnosticLog.Log($"[{nameof(SavedScreensOnHosts)}] {line}");

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_local is { } local) local.Bridge.NotificationReceived -= OnLocal;
            _local = null;
            foreach (var host in _hosts.Values) host.Gone.Cancel();
            _hosts.Clear();
        }
    }
}
