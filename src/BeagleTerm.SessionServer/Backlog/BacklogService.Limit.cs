using BeagleTerm.Acp;
using BeagleTerm.SessionServer.Capabilities.AiUsage;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// How many agents may run at once (docs/design/backlog/DESIGN.md §4). A number the user set is that number. Without one, two always may, and
/// more while the machine says that it has room (<see cref="Capacity"/>) and the agent's own AI account lasts until it refills, never more
/// than <see cref="SafetyCeiling"/>.
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>The most without a set number, whatever the machine says: a provider that is wrong starts no more than these.</summary>
    internal const int SafetyCeiling = 16;
    private static readonly TimeSpan AccountsLookedAtEvery = TimeSpan.FromMinutes(1), AccountsAnswerWithin = TimeSpan.FromSeconds(10);

    private int? _limitSet;
    private DateTime _accountsLookedAt;
    /// <summary>The agents whose account would run out before it refills, as last told.</summary>
    private volatile IReadOnlySet<string> _shortAgents = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The most agents starting or running at once, items and chat threads together, whatever a provider says.</summary>
    public int MaxRunning
    {
        get => _limitSet ?? (RoomFor(ThreadRequest).State == BacklogRoom.Unknown ? DefaultMaxRunning : SafetyCeiling);
        set => _limitSet = Math.Max(1, value);
    }

    /// <summary>The user set <see cref="MaxRunning"/>; else room and accounts decide.</summary>
    public bool IsLimitSet => _limitSet is not null;

    /// <summary>Whether an agent's AI account would run out before it refills. Not known is no. Null: nothing here can tell.</summary>
    public Func<string, CancellationToken, Task<bool>>? IsAgentShort { get; set; }

    /// <summary>The accounts claude's agents start on. Null: nothing here can tell.</summary>
    public ClaudeAgentAccounts? Accounts { get; set; }

    /// <summary>Why no <paramref name="agent"/> at all may start, whatever the limit and the user's word; null: one may.</summary>
    private string? NoAccountFor(string agent) => agent == BacklogAgents.Claude ? Accounts?.NoneBecause : null;

    /// <summary>Why one more of <paramref name="agent"/> may not start beside <paramref name="taken"/> that run or go first; null: it may. Under <c>_gate</c>.</summary>
    private string? NoPlaceFor(string agent, int taken, int running, IReadOnlyList<BacklogItem> items) =>
        NoAccountFor(agent) is { } none ? none
        : taken >= MaxRunning ? RunningCapText(running, items)
        : !IsLimitSet && taken >= DefaultMaxRunning && _shortAgents.Contains(agent)
            ? $"{running} agents running, and the AI account of {agent} would run out before it refills, so no more of them start"
        : null;

    /// <summary>Whether an agent's program is found on this host, as a start would look for it. The first look asks the user's shell for its PATH.</summary>
    public Func<string, bool> HasAgent { get; set; } = agent => Path.IsPathRooted(AgentExecutableResolver.Resolve(BacklogAgents.Argv(agent, "").Command));

    internal const string NoAgentText = "No agent is installed on this host. Install claude or agy";

    /// <summary>The agents installed here, as last looked at.</summary>
    private volatile IReadOnlySet<string> _installed = new HashSet<string>(StringComparer.Ordinal);
    private DateTime _agentsLookedAt;

    private bool PicksAgents => _store.List().Any(i => i is { Agent: null, MayStart: true });

    /// <summary>
    /// The agent an item without one starts now: the first installed one whose AI account lasts until it refills, else one that has an account, else the first installed.
    /// Null: none is.
    /// </summary>
    private string? PickAgent()
    {
        var here = BacklogAgents.All.Where(_installed.Contains).ToList();
        var able = here.Where(a => NoAccountFor(a) is null).ToList();
        return able.FirstOrDefault(a => !_shortAgents.Contains(a)) ?? able.FirstOrDefault() ?? here.FirstOrDefault();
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
        if (IsAgentShort is not { } ask || Now - _accountsLookedAt < AccountsLookedAtEvery || (IsLimitSet || MaxRunning <= DefaultMaxRunning) && !PicksAgents) return;
        _accountsLookedAt = Now;
        var isShort = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in BacklogAgents.All)
        {
            try
            {
                if (await ask(agent, ct).WaitAsync(AccountsAnswerWithin, ct).ConfigureAwait(false)) isShort.Add(agent);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // What it said last still stands.
                if (_shortAgents.Contains(agent)) isShort.Add(agent);
                ServerLog.Log($"backlog: what the AI account of {agent} has left could not be asked ({ex.GetType().Name})");
            }
        }
        _shortAgents = isShort;
    }
}
