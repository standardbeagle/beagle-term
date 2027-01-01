using System.Text.Json;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// Asks the user, once, whether an agent that reads BeagleTerm's tools only from its own settings may have them written there
/// (docs/features/addons.md, "Agents"). The card (<see cref="HostNotices.AskAgentSetup"/>) is posted when such an agent first runs in a
/// terminal of this host; nothing is written without its Yes, which only the window on the user's computer can give. Answers are
/// kept per host and agent. Model: tests/Statewalk/models/agent-setup-offer.kdl.
///
/// <para>
/// The same card is the way out for an agent that is given them per start by a shim, when a shell profile puts the real
/// program first (<see cref="AgentPluginEnvironment.WentPastShim"/>).
/// </para>
/// </summary>
internal sealed class AgentSetupOffer
{
    /// <summary>After "Not now", or a card nobody answered, the same agent is asked about again no sooner than this.</summary>
    internal static readonly TimeSpan NotNowFor = TimeSpan.FromDays(7);
    /// <summary>An agent is seen at every activity tick; whether to ask is looked at this often.</summary>
    internal static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(1);
    private const int MaxBytes = 64 * 1024;

    /// <summary><see cref="NotNow"/> is also what an open card counts as: closing it unanswered changes nothing.</summary>
    internal const string NotNow = "not-now", Never = "never", Yes = "yes", TakenBack = "taken-back";

    internal sealed record Answer(string Said, DateTimeOffset At);

    private readonly AgentIntegrations _agents;
    private readonly HostNotices _notices;
    private readonly Func<IReadOnlySet<string>?> _off;
    private readonly TimeProvider _time;
    private readonly ChoiceFile _file;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Answer> _answers = new(StringComparer.Ordinal);
    /// <summary>Apart for an agent past its shim: another terminal's, which has the tools, must not stand in for it.</summary>
    private readonly Dictionary<(string Agent, bool PastShim), DateTimeOffset> _lookedAt = [];

    /// <param name="path">Null keeps the answers in memory only (tests).</param>
    /// <param name="off">The ids switched off in Settings > Add-ons; null when this host switched the agent plugin off altogether.</param>
    public AgentSetupOffer(AgentIntegrations agents, HostNotices notices, string? path, Func<IReadOnlySet<string>?> off,
        TimeProvider? time = null, UnsavedChoices? unsaved = null)
    {
        (_agents, _notices, _off, _time) = (agents, notices, off, time ?? TimeProvider.System);
        _file = new ChoiceFile(path, "which agents may have BeagleTerm's tools in their settings", Content, unsaved);
        if (path is not null)
            foreach (var (agent, answer) in Load(path)) _answers[agent] = answer;
    }

    /// <summary>The last look, for tests.</summary>
    internal Task Looking { get; private set; } = Task.CompletedTask;

    /// <summary>An agent runs in a terminal here. Cheap, and never waits: what there is to find out is found out behind it.</summary>
    public void Seen(string agent, bool pastShim)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (!MayAsk(agent, now) || (_lookedAt.TryGetValue((agent, pastShim), out var at) && now - at < LookEvery)) return;
            _lookedAt[(agent, pastShim)] = now;
            Looking = Task.Run(() => LookAsync(agent, pastShim));
        }
    }

    /// <summary>Whether the next sight of <paramref name="agent"/> may ask about it.</summary>
    internal bool MayAsk(string agent) { lock (_lock) return MayAsk(agent, _time.GetUtcNow()); }

    private bool MayAsk(string agent, DateTimeOffset now) =>
        !_answers.TryGetValue(agent, out var answer) || (answer.Said == NotNow && now - answer.At >= NotNowFor);

    private async Task LookAsync(string agent, bool pastShim)
    {
        try
        {
            if (_off() is not { } off || off.Contains(HookedItems.AgentPrefix + agent)) return;
            var found = (await _agents.ListAsync(CancellationToken.None).ConfigureAwait(false)).FirstOrDefault(a => a.Agent == agent);
            if (found is { SetUp: true } || (found is { PerStart: true } && !pastShim))
            {
                lock (_lock) _lookedAt[(agent, pastShim)] = DateTimeOffset.MaxValue; // it has the tools: not looked at again by this server
                return;
            }
            if (found is not { Installed: true, Problem: null, File: not null, Adds: not null }) return;
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                if (!MayAsk(agent, now)) return; // answered in Settings while this was read
                if (!_notices.AskAgentSetup(found)) return;
                _answers[agent] = new Answer(NotNow, now);
            }
            _file.Save();
        }
        catch (Exception ex) { ServerLog.Log($"agent setup: {agent} was not looked at ({ex.GetType().Name})"); }
    }

    /// <summary>A button on the card. Who may press Yes is decided before this (<see cref="HostNotices.OnlyOnThisComputer"/>).</summary>
    public async Task Pressed(string agent, string action)
    {
        switch (action)
        {
            case HostNotices.ActNever: Record(agent, Never); break;
            case HostNotices.ActNotNow: Record(agent, NotNow); break;
            case HostNotices.ActSetUp:
                if (await _agents.SetAsync(agent, on: true, CancellationToken.None).ConfigureAwait(false) is { } why)
                    _notices.AgentSetupFailed(agent, why);
                else Record(agent, Yes);
                break;
        }
    }

    /// <summary>Settings > Add-ons set it up or took it out: the user has decided, and an open card has nothing left to ask.</summary>
    public void Switched(string agent, bool on)
    {
        Record(agent, on ? Yes : TakenBack);
        _notices.AgentSetupSettled(agent);
    }

    /// <summary>What was answered about an agent, or null.</summary>
    internal string? AnswerFor(string agent) { lock (_lock) return _answers.GetValueOrDefault(agent)?.Said; }

    private void Record(string agent, string said)
    {
        lock (_lock) _answers[agent] = new Answer(said, _time.GetUtcNow());
        _file.Save();
    }

    private byte[] Content() { lock (_lock) return JsonSerializer.SerializeToUtf8Bytes(_answers, JsonSerializerOptions.Web); }

    private static Dictionary<string, Answer> Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length <= MaxBytes)
                return (JsonSerializer.Deserialize<Dictionary<string, Answer>>(SharedFile.ReadAllText(path), JsonSerializerOptions.Web) ?? [])
                    .Where(a => a.Value is { Said: NotNow or Never or Yes or TakenBack }).ToDictionary();
            ServerLog.Log($"agent setup: {path} is over {MaxBytes} bytes; ignored");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ServerLog.Log($"agent setup: {path} could not be read ({ex.GetType().Name}); agents may be asked about again");
        }
        return [];
    }
}
