using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>One host and the switch: <paramref name="State"/> is one of the names below.</summary>
internal sealed record SavedScreensHost(string Host, string State)
{
    /// <summary>It took what was chosen on this computer, or nobody chose and it has the default, or its session server is too old to save anything.</summary>
    internal const string Same = "same";
    /// <summary>It has not confirmed it yet. It is asked again.</summary>
    internal const string Waiting = "waiting";
    /// <summary>It keeps a newer choice, made on another computer.</summary>
    internal const string Differs = "differs";
    /// <summary>Its own administrator turned it off there.</summary>
    internal const string Organization = "organization";
}

/// <summary>
/// Settings > Privacy > Save the last lines of each terminal, on every host this window is connected to: each saves its own
/// terminals' lines, and the one switch is this computer's. What the user chose here is told to a host when the window is
/// connected to it, and to all of them when it changes (<c>savedScreens.changed</c> of this computer's daemon, also for another
/// window's change), until the host has confirmed it. With it goes how old it is: a host keeps the newest choice, so a
/// computer where it was turned on long ago does not undo an off (statewalk model saved-screens-on-hosts).
/// <para>
/// Where the user never chose, nothing is told, only asked: a host's own default is the same. It uses only connections that are up.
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
    private EventSubscriptionTracker? _localEvents;
    private bool _disposed;

    private sealed class Host(HostLink link)
    {
        public readonly HostLink Link = link;
        public readonly CancellationTokenSource Gone = new();
        public string? State = SavedScreensHost.Waiting;
        /// <summary>Raised by each change: what an earlier pass finds out says nothing any more.</summary>
        public int Change;
        public RetriedPass? Tell;
        public readonly EventSubscriptionTracker Events = new(Log);

        public void AskAgain()
        {
            State = SavedScreensHost.Waiting;
            Change++;
            Tell!.Kick();
        }

        public void Drop()
        {
            Events.Dispose();
            Gone.Cancel();
        }
    }

    /// <summary>The window is connected to a host, or connected again.</summary>
    public void Linked(HostLink link)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (IsLocal(link))
            {
                _localEvents?.Dispose();
                _local = link;
                _localEvents = new EventSubscriptionTracker(Log);
                _localEvents.Track(() => link.Bridge.NotificationReceived += OnLocal, () => link.Bridge.NotificationReceived -= OnLocal);
            }
            else
            {
                if (_hosts.Remove(link.Id, out var was)) was.Drop();
                var host = _hosts[link.Id] = new Host(link);
                host.Tell = new RetriedPass(ct => TellAsync(host, ct), _time, host.Gone.Token, run => _ = Task.Run(run), Log);
                // Its choice changed: another computer's window may have told it a newer one.
                EventHandler<WorkspaceNotificationEventArgs> heard = (_, e) =>
                {
                    if (e.Method != Changed) return;
                    lock (_gate)
                        if (_hosts.GetValueOrDefault(link.Id) == host) host.AskAgain();
                };
                host.Events.Track(() => link.Bridge.NotificationReceived += heard, () => link.Bridge.NotificationReceived -= heard);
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
                _localEvents?.Dispose();
                _local = null;
            }
            else if (_hosts.TryGetValue(link.Id, out var host) && ReferenceEquals(host.Link.Bridge, link.Bridge))
            {
                _hosts.Remove(link.Id);
                host.Drop();
            }
        }
    }

    /// <summary>The choice changed: every host is asked again.</summary>
    public void TellAll()
    {
        lock (_gate)
            foreach (var host in _hosts.Values) host.AskAgain();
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
        int change;
        lock (_gate) (local, change) = (_local, host.Change);
        // Its link asks again.
        if (local is null) return true;
        // Read for every host and every try: what is told is never older than the last change.
        var mine = await CallAsync(local.Bridge, Get, new { }, ct).ConfigureAwait(false);
        if (mine.IsError) return IsTooOld(mine) && Settle(null);
        // It may be an off.
        if (IsTrue(mine, "unreadable")) return false;
        var choice = Object(mine, "choice");
        var on = choice is not { } c || c.GetProperty("on").GetBoolean();

        var theirs = choice is { } told
            ? await CallAsync(host.Link.Bridge, Set, new { on, by = told.GetProperty("by").GetString(), at = told.GetProperty("at").GetInt64(), age = Age(told) }, ct).ConfigureAwait(false)
            : await CallAsync(host.Link.Bridge, Get, new { }, ct).ConfigureAwait(false);
        if (theirs.IsError) return IsTooOld(theirs) && Settle(SavedScreensHost.Same);
        // It could not keep the choice: it would forget it when its session server ends, or cannot read the one it has.
        if (theirs.Result is not { ValueKind: JsonValueKind.Object } r || r.TryGetProperty("kept", out var kept) && kept.ValueKind == JsonValueKind.False) return false;
        if (IsTrue(theirs, "unreadable")) return false;
        var theirOn = Object(theirs, "choice") is not { } t || t.GetProperty("on").GetBoolean();
        return Settle(theirOn == on ? SavedScreensHost.Same
            : r.TryGetProperty("why", out var why) && why.ValueKind == JsonValueKind.String && why.GetString() == "organization" ? SavedScreensHost.Organization
            : SavedScreensHost.Differs);

        bool Settle(string? state)
        {
            lock (_gate)
                if (host.Change == change) host.State = state;
            return true;
        }
    }

    /// <summary>Null when nobody knows it, as for an off written by hand: the server leaves the name out then.</summary>
    private static long? Age(JsonElement choice) =>
        choice.TryGetProperty("age", out var age) && age.ValueKind == JsonValueKind.Number ? age.GetInt64() : null;

    private static bool IsTooOld(JsonRpcResponse reply) => reply.Error?.Code == JsonRpcProtocol.MethodNotFound;

    private static bool IsTrue(JsonRpcResponse reply, string name) =>
        reply.Result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static JsonElement? Object(JsonRpcResponse reply, string name) =>
        reply.Result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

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
            _localEvents?.Dispose();
            _local = null;
            foreach (var host in _hosts.Values) host.Drop();
            _hosts.Clear();
        }
    }
}
