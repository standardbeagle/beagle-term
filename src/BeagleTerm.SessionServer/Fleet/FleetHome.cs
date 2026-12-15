namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// Which daemon owns the fleet's lease table (docs/features/fleet-leases.md, "One owner").
///
/// <para>
/// <b>The inventory's hub, when it names one.</b> <c>machines.kdl</c> (<see cref="FleetInventory"/>)
/// marks the always-on agent hub with <c>role "hub"</c>; the daemon running there owns the table,
/// whether or not a window is attached to it. The table used to live only in the daemon beside the
/// window, so when the window's computer slept every agent's lease, renewal and status failed with
/// <c>no-window</c> — the agents were on the hub the whole time, a socket away from their own daemon.
/// A daemon whose inventory names a hub ELSEWHERE owns nothing, the window's own daemon included: it
/// forwards through the window like any other host, and the window relays to the hub.
/// </para>
/// <para>
/// <b>Otherwise the daemon beside the window</b> (the <c>--local</c> daemon), as before: a user with no
/// fleet inventory keeps one table on their own computer.
/// </para>
/// <para>
/// Deciding "this entry is me" is by address (<see cref="FleetLocality"/>, <c>ssh -G</c> and a name
/// lookup), so it runs off the daemon's start: <see cref="Decided"/> completes when it is known, and a
/// request that arrives first waits for it.
/// </para>
/// </summary>
internal sealed class FleetHome
{
    /// <summary>The longest a request waits for the decision before it is taken as "not the owner".</summary>
    internal static readonly TimeSpan DecisionBudget = TimeSpan.FromSeconds(15);

    private readonly TaskCompletionSource<bool> _owns = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private FleetHome(bool mayOwn, bool declared, string? hub, IReadOnlyList<FleetResource> seeds)
    {
        MayOwn = mayOwn;
        Declared = declared;
        Hub = hub;
        Seeds = seeds;
    }

    /// <summary>Whether this daemon could own the table: it needs one (and its resource file) from the start.</summary>
    public bool MayOwn { get; }

    /// <summary>Whether ownership comes from the inventory naming a hub (rather than from being the window's daemon).</summary>
    public bool Declared { get; }

    /// <summary>The inventory's hub, when it names one.</summary>
    public string? Hub { get; }

    /// <summary>The turn-taking machines the inventory names (role <c>e2e</c> with a kind): the owner offers them as resources.</summary>
    public IReadOnlyList<FleetResource> Seeds { get; }

    /// <summary>Completes with whether this daemon owns the table.</summary>
    public Task<bool> Decided => _owns.Task;

    /// <summary>Whether it is decided that this daemon owns the table (false while undecided).</summary>
    public bool Owns => _owns.Task.IsCompletedSuccessfully && _owns.Task.Result;

    /// <summary>A fixed answer: tests, and a daemon that reads no inventory.</summary>
    public static FleetHome Fixed(bool owns, bool declared = false)
    {
        var home = new FleetHome(owns, declared, null, []);
        home._owns.SetResult(owns);
        return home;
    }

    /// <summary>
    /// Reads the inventory at <paramref name="inventoryPath"/> (null or missing: no hub) and decides.
    /// </summary>
    /// <param name="localMode">Whether this is the daemon beside the window.</param>
    /// <param name="isMe">Whether an ssh destination is this machine; by address when null.</param>
    /// <param name="background">Runs the address check; <see cref="Task.Run(Action)"/> when null (tests pass a synchronous one).</param>
    public static FleetHome FromInventory(bool localMode, string? inventoryPath, Func<string, bool>? isMe = null,
        Func<Action, Task>? background = null)
    {
        var name = FleetInventory.HostOfName(Environment.MachineName);
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        // Names only: which entries are hubs, and which say `local #true`. Addresses are asked below, for hubs alone.
        var (machines, problem) = FleetInventory.Load(inventoryPath ?? "", name, os, isMe: _ => false);
        if (problem is not null) ServerLog.Log($"fleet: {problem}; the lease table stays with the window's daemon");
        var hubs = machines.Where(m => m.Role == "hub").ToList();
        var seeds = machines.Where(m => m.Role == "e2e" && m.Kind is not null && FleetLeaseTable.IsName(m.Name) && FleetLeaseTable.IsName(m.Kind))
            .Select(m => new FleetResource(m.Name, m.Kind!)).ToList();

        if (hubs.Count == 0)
        {
            var home = new FleetHome(localMode, declared: false, null, seeds);
            home._owns.SetResult(localMode);
            return home;
        }

        var declared = new FleetHome(mayOwn: true, declared: true, hubs[0].Name, seeds);
        if (hubs.Any(h => h.Reach == "local"))
        {
            declared._owns.SetResult(true);
            return declared;
        }
        var targets = hubs.Where(h => h.Ssh is not null && h.Wsl is null).Select(h => h.Ssh!).ToList();
        void Decide()
        {
            try
            {
                var me = isMe ?? FleetLocality.ForThisMachine(name);
                declared._owns.TrySetResult(targets.Any(me));
            }
            catch (Exception ex)
            {
                ServerLog.Log($"fleet: could not tell whether this machine is the hub ({ex.GetType().Name}); not owning the lease table");
                declared._owns.TrySetResult(false);
            }
        }
        if (background is not null) _ = background(Decide);
        else _ = Task.Run(Decide);
        return declared;
    }

    /// <summary>Whether this daemon owns the table, waiting (bounded) for the decision.</summary>
    public async Task<bool> OwnsAsync(CancellationToken ct)
    {
        if (_owns.Task.IsCompleted) return _owns.Task.Result;
        try { return await _owns.Task.WaitAsync(DecisionBudget, ct).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
    }

    /// <summary>
    /// What <c>fleet.home</c> answers: every daemon says it, owner or not, without forwarding.
    /// <paramref name="aggregates"/> is the other plane's owner: whether this daemon aggregates the
    /// fleet's allocation (FleetAllocations.Aggregates) — the daemon a window sends forwarded
    /// reservations, snapshots, run history and over-use replies to, which is not the lease home when a
    /// hub is named.
    /// </summary>
    public object Wire(bool aggregates = false) =>
        new { owner = Owns, declared = Declared && Owns, decided = _owns.Task.IsCompleted, hub = Hub, aggregates };
}
