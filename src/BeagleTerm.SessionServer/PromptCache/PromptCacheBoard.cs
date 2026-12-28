using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.PromptCache;

/// <summary>
/// What each live agent of this host costs to answer. Agents are looked at every few seconds, off the activity tick; a
/// conversation's file is read again only when it changed. Whoever needs a status asks <see cref="Of"/>, which reads no file.
/// </summary>
internal sealed class PromptCacheBoard
{
    internal static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(5);
    /// <summary>How often a conversation whose file was not found is looked for again.</summary>
    private static readonly TimeSpan FindAgainAfter = TimeSpan.FromSeconds(30);

    /// <summary>A live agent. <paramref name="Working"/>: a turn runs and waits on nobody.</summary>
    /// <param name="Reported">Its facts, when it reports them itself.</param>
    /// <param name="Conversation">Else its Claude conversation, and the process whose environment says where that is kept.</param>
    internal sealed record Agent(string Id, bool Working, PromptCacheFacts? Reported = null, (string SessionId, int Pid)? Conversation = null);

    /// <summary>One agent as every surface is told of it.</summary>
    internal sealed record Entry(string AgentId, bool Working, PromptCacheStatus Status)
    {
        public object Wire() => new
        {
            agentId = AgentId,
            working = Working,
            state = Status.State,
            repliedAt = Ms(Status.RepliedAt),
            warmUntil = Status.WarmUntil is { } until ? Ms(until) : (long?)null,
            contextTokens = Status.ContextTokens,
            warns = Status.Warns,
        };

        private static long Ms(DateTime at) => new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
    }

    private sealed record Followed((string SessionId, int Pid) Conversation, string? Path, DateTime LookedFor, DateTime WrittenAt, long Length, PromptCacheFacts? Facts);

    private readonly Func<IEnumerable<Agent>> _agents;
    private readonly Func<int, string> _projectsRootOf;
    private readonly Func<long> _threshold;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Followed> _followed = new(StringComparer.Ordinal);
    private volatile IReadOnlyDictionary<string, (Agent Agent, PromptCacheFacts Facts)> _known = new Dictionary<string, (Agent, PromptCacheFacts)>();

    /// <param name="projectsRootOf">Where the Claude Code of a process keeps its conversations.</param>
    /// <param name="threshold">From how many context tokens an answer is worth a warning.</param>
    public PromptCacheBoard(Func<IEnumerable<Agent>> agents, Func<int, string> projectsRootOf, Func<long> threshold, TimeProvider clock) =>
        (_agents, _projectsRootOf, _threshold, _clock) = (agents, projectsRootOf, threshold, clock);

    /// <summary>This host's clock, in Unix milliseconds.</summary>
    public long NowMs => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Where <paramref name="agentId"/> stands now; null when nothing is known of its last reply.</summary>
    public Entry? Of(string agentId) => _known.TryGetValue(agentId, out var known) ? EntryOf(known.Agent, known.Facts) : null;

    /// <summary>The agents an answer to costs enough to say so, as of the last <see cref="Look"/>'s facts and the clock now.</summary>
    public IReadOnlyList<Entry> Warnings() =>
        [.. _known.Values.Select(k => EntryOf(k.Agent, k.Facts)).Where(e => e.Status.Warns).OrderBy(e => e.AgentId, StringComparer.Ordinal)];

    /// <summary>Takes up what the agents did since the last look. One at a time (its caller's timer).</summary>
    public void Look()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var known = new Dictionary<string, (Agent, PromptCacheFacts)>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in _agents())
        {
            seen.Add(agent.Id);
            var facts = agent.Reported ?? (agent.Conversation is { } conversation ? Follow(agent.Id, conversation, now) : null);
            if (facts is not null) known[agent.Id] = (agent, facts);
        }
        foreach (var gone in _followed.Keys.Where(id => !seen.Contains(id)).ToList()) _followed.Remove(gone);
        _known = known;
    }

    private Entry EntryOf(Agent agent, PromptCacheFacts facts) =>
        new(agent.Id, agent.Working, PromptCacheStatus.Of(facts, _threshold(), _clock.GetUtcNow().UtcDateTime));

    private PromptCacheFacts? Follow(string agentId, (string SessionId, int Pid) conversation, DateTime now)
    {
        if (!_followed.TryGetValue(agentId, out var was) || was.Conversation != conversation)
            was = new(conversation, null, DateTime.MinValue, default, -1, null);
        var next = was;
        try
        {
            if (was.Path is null)
            {
                if (now - was.LookedFor < FindAgainAfter) return null;
                next = was = was with
                {
                    LookedFor = now,
                    Path = ClaudeSessionDirectory.Find(_projectsRootOf(conversation.Pid), conversation.SessionId)?.FullName,
                };
            }
            if (was.Path is not null)
            {
                var file = new FileInfo(was.Path);
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) next = was with { Path = null, Facts = null, Length = -1 };
                else if (file.Length != was.Length || file.LastWriteTimeUtc != was.WrittenAt)
                    next = was with { Length = file.Length, WrittenAt = file.LastWriteTimeUtc, Facts = ClaudeUsageTail.Read(was.Path) };
            }
        }
        catch (Exception ex) when (ClaudeSessionDirectory.IsFilesystemError(ex)) { /* what was known still holds; looked at again */ }
        _followed[agentId] = next;
        return next.Facts;
    }
}
