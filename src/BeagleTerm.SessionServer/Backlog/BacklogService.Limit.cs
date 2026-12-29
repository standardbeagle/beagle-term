using BeagleTerm.Acp;
using BeagleTerm.SessionServer.Capabilities.AccountOutlook;
using BeagleTerm.SessionServer.Capabilities.AiUsage;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// How many agents may run at once (docs/design/backlog/DESIGN.md §4). A number the user set is that number. Without one, two always may, and
/// more while the machine says that it has room (<see cref="Capacity"/>) and the agent's AI accounts here, together, last until one refills, never more
/// than <see cref="SafetyCeiling"/>.
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>The most without a set number, whatever the machine says: a provider that is wrong starts no more than these.</summary>
    internal const int SafetyCeiling = 16;
    private static readonly TimeSpan AccountsLookedAtEvery = TimeSpan.FromMinutes(1), AccountsAnswerWithin = TimeSpan.FromSeconds(10);

    private int? _limitSet;
    private DateTime _accountsLookedAt;
    /// <summary>The agents whose accounts would all run out before one refills, as last told.</summary>
    private volatile IReadOnlyDictionary<string, AccountShortage> _shortages = new Dictionary<string, AccountShortage>(StringComparer.Ordinal);

    /// <summary>The most agents starting or running at once, items and chat threads together, whatever a provider says.</summary>
    public int MaxRunning
    {
        get => _limitSet ?? (RoomFor(ThreadRequest).State == BacklogRoom.Unknown ? DefaultMaxRunning : SafetyCeiling);
        set => _limitSet = Math.Max(1, value);
    }

    /// <summary>The user set <see cref="MaxRunning"/>; else room and accounts decide.</summary>
    public bool IsLimitSet => _limitSet is not null;

    /// <summary>Asks whether an agent's AI accounts here would all run out before one refills; the answer null is no, or not known. Null: nothing here can tell.</summary>
    public Func<string, CancellationToken, Task<AccountShortage?>>? AskShortage { get; set; }

    /// <summary>The accounts claude's agents start on. Null: nothing here can tell.</summary>
    public ClaudeAgentAccounts? Accounts { get; set; }

    /// <summary>Why no <paramref name="agent"/> at all may start, whatever the limit and the user's word; null: one may.</summary>
    private string? NoAccountFor(string agent) => agent == BacklogAgents.Claude ? Accounts?.NoneBecause : null;

    /// <summary>Why one more of <paramref name="agent"/> may not start beside <paramref name="taken"/> that run or go first; null: it may. Under <c>_gate</c>.</summary>
    private string? NoPlaceFor(string agent, int taken, int running, IReadOnlyList<BacklogItem> items) =>
        NoAccountFor(agent) is { } none ? none
        : taken >= MaxRunning ? RunningCapText(running, items)
        : !IsLimitSet && taken >= DefaultMaxRunning && _shortages.TryGetValue(agent, out var shortage)
            ? $"{running} agents running. {ShortageText(agent, shortage)}"
        : null;

    /// <summary>The time is to the hour: the estimate moves a little with every reading, and the text is told anew whenever it changes.</summary>
    private string ShortageText(string agent, AccountShortage shortage)
    {
        string Clock(DateTimeOffset at) => Formats().DayClock(at, _time.GetUtcNow());
        var many = shortage.Names.Count > 1;
        var whose = $"The AI account{(many ? "s" : "")} of {agent} ({string.Join(", ", shortage.Names)})";
        var refill = shortage.RefillsAt is { } at ? Clock(at) : null;
        var why = shortage.LastsUntil is { } until
            ? $"{whose} {(many ? "together last" : "lasts")} until about {Clock(until.AddTicks(-(until.Ticks % TimeSpan.TicksPerHour)))}, and {(refill is null ? "when it refills is not known" : $"the {(many ? "first " : "")}refill is {refill}")}"
            : $"{whose} {(many ? "have" : "has")} nothing left{(refill is null ? "" : $" until {refill}")}";
        return $"{why}, so no more of them start. You can press Start now on a ready item, set how many run (bctl backlog limit), or sign in to another {agent} account on this host";
    }

    /// <summary>Whether an agent's program is found on this host, as a start would look for it. The first look asks the user's shell for its PATH.</summary>
    public Func<string, bool> HasAgent { get; set; } = agent => Path.IsPathRooted(AgentExecutableResolver.Resolve(BacklogAgents.Argv(agent, "").Command));

    internal const string NoAgentText = "No agent is installed on this host. Install claude or agy";

    /// <summary>The agents installed here, as last looked at.</summary>
    private volatile IReadOnlySet<string> _installed = new HashSet<string>(StringComparer.Ordinal);
    private DateTime _agentsLookedAt;

    private bool PicksAgents => _store.List().Any(i => i is { Agent: null, MayStart: true });

    /// <summary>
    /// The agent an item without one starts now: the first installed one whose AI accounts last until one refills, else one that has an account, else the first installed.
    /// Null: none is.
    /// </summary>
    private string? PickAgent()
    {
        var here = BacklogAgents.All.Where(_installed.Contains).ToList();
        var able = here.Where(a => NoAccountFor(a) is null).ToList();
        return able.FirstOrDefault(a => !_shortages.ContainsKey(a)) ?? able.FirstOrDefault() ?? here.FirstOrDefault();
    }

    /// <summary>Which agents are installed, looked at while an item waits that names none. Outside <c>_gate</c>.</summary>
    private async Task LookAtAgentsAsync(CancellationToken ct)
    {
        if (Now - _agentsLookedAt < AccountsLookedAtEvery || !PicksAgents) return;
        _agentsLookedAt = Now;
        try
        {
            _installed = await Task.Run(() => BacklogAgents.All.Where(HasAgent).ToHashSet(StringComparer.Ordinal), ct).WaitAsync(AccountsAnswerWithin, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServerLog.Log($"backlog: which agents are installed could not be told ({ex.GetType().Name})");
        }
    }

    /// <summary>What an account has left is asked only where the answer decides: which agent an item without one gets, or, without a set number, how many a machine that can tell its room runs.</summary>
    private async Task LookAtAccountsAsync(CancellationToken ct)
    {
        if (Accounts is { } accounts) await accounts.LookAsync(ct).ConfigureAwait(false);
        if (AskShortage is not { } ask || Now - _accountsLookedAt < AccountsLookedAtEvery || (IsLimitSet || MaxRunning <= DefaultMaxRunning) && !PicksAgents) return;
        _accountsLookedAt = Now;
        var shortages = new Dictionary<string, AccountShortage>(StringComparer.Ordinal);
        foreach (var agent in BacklogAgents.All)
        {
            try
            {
                if (await ask(agent, ct).WaitAsync(AccountsAnswerWithin, ct).ConfigureAwait(false) is { } shortage) shortages[agent] = shortage;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // What it said last still stands.
                if (_shortages.TryGetValue(agent, out var before)) shortages[agent] = before;
                ServerLog.Log($"backlog: what the AI accounts of {agent} have left could not be asked ({ex.GetType().Name})");
            }
        }
        _shortages = shortages;
    }
}
