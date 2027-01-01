using System.Globalization;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Posts;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/agent-setup-offer.kdl against an AgentSetupOffer whose answers are in the scenario's own directory, the daemon's host notices
/// over a post store in memory, and a bctl that is played here (it keeps one settings file, "written" or not), on a test clock.
///
/// Bindings:
///   runs                 AgentSetupOffer.Seen, as the activity tick tells it, and the look behind it
///   yes / notNow / never the card's button, with the daemon's rule for who may press it (HostNotices.OnlyOnThisComputer)
///   yesOnAPhone          the same button from a remote window
///   yesFails             the same button, and bctl ends with an error
///   closes               the card is dismissed
///   switchOn / switchOff what addon.switch does: AgentIntegrations.SetAsync, then AgentSetupOffer.Switched
///   weekPasses           the test clock moves on
///   restart              new objects over the same answers, notices and settings
/// Observed: the card in the queue, the answer as a new server reads it, and the settings.
/// </summary>
sealed class AgentSetupOfferDriver : IScenarioDriver
{
    public const string Fixture = "an-agent-with-only-its-own-settings";
    private const string Agent = "gemini";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-24T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly string _root;
    private readonly PostStore _store;
    private HostNotices _notices = null!;
    private AgentIntegrations _agents = null!;
    private AgentSetupOffer _offer = null!;
    private bool _written, _fails;

    public AgentSetupOfferDriver(string root)
    {
        _root = Directory.CreateDirectory(root).FullName;
        _store = new PostStore(null, _time);
        Start();
    }

    private void Start()
    {
        _notices = new HostNotices(_store, _time, "box");
        _agents = new AgentIntegrations("bctl", _time, (_, args, _) => Task.FromResult(Bctl(args)));
        _offer = new AgentSetupOffer(_agents, _notices, Path.Combine(_root, "agent-setup.json"), () => new HashSet<string>(), _time);
    }

    private (int, string, string) Bctl(IReadOnlyList<string> args)
    {
        if (args[1] == "status")
            return (0, JsonSerializer.Serialize(new[] { new AgentIntegration(Agent, "Gemini CLI", true, _written, "/home/u/.gemini/settings.json", null, Adds: "{}") },
                JsonSerializerOptions.Web), "");
        if (_fails) return (1, "", "the settings could not be written");
        _written = args[1] == "setup";
        return (0, "", "");
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>The cards that still ask: an answered one stays in the queue, resolved.</summary>
    private List<Post> Cards() => _store.List(Post.HostProjectKey).Where(p => p is { InQueue: true, Resolved: null } && p.Key == HostNotices.AgentSetupKeyPrefix + Agent).ToList();

    private async Task<Reply> PressAsync(string action, WindowOrigin from = WindowOrigin.Local)
    {
        if (Cards() is not [var card]) return Reply.Fault("no card is up");
        var caller = new Caller(null, IsWindow: true, from);
        if (HostNotices.OnlyOnThisComputer(card, action, caller) is not null) return Reply.Done();
        _store.Press(card.Id, action);
        await _offer.Pressed(Agent, action);
        return Reply.Done();
    }

    private async Task<Reply> SwitchAsync(bool on)
    {
        if (await _agents.SetAsync(Agent, on, CancellationToken.None) is { } why) return Reply.Fault(why);
        _offer.Switched(Agent, on);
        return Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(AgentSetupOffer.LookEvery); // no step is the same moment as the one before it
        switch (r.Action)
        {
            case "runs":
                _offer.Seen(Agent, pastShim: false);
                await _offer.Looking;
                return Reply.Done();
            case "yes": return await PressAsync(HostNotices.ActSetUp);
            case "yesOnAPhone": return await PressAsync(HostNotices.ActSetUp, WindowOrigin.Remote);
            case "yesFails":
                _fails = true;
                try { return await PressAsync(HostNotices.ActSetUp); }
                finally { _fails = false; }
            case "notNow": return await PressAsync(HostNotices.ActNotNow);
            case "never": return await PressAsync(HostNotices.ActNever);
            case "closes":
                _store.Dismiss(Cards().Select(c => c.Id).ToList(), null);
                return Reply.Done();
            case "switchOn": return await SwitchAsync(true);
            case "switchOff": return await SwitchAsync(false);
            case "weekPasses":
                _time.Advance(TimeSpan.FromDays(8));
                return Reply.Done();
            case "restart":
                Start();
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        // As the next server would read it: an answer only this one knows is not kept.
        var kept = new AgentSetupOffer(_agents, _notices, Path.Combine(_root, "agent-setup.json"), () => new HashSet<string>(), _time);
        var said = kept.AnswerFor(Agent);
        var state = Cards().Count switch
        {
            1 => "Asked",
            > 1 => $"Asked({Cards().Count} cards)",
            _ => said switch
            {
                null => "Unseen",
                AgentSetupOffer.NotNow => kept.MayAsk(Agent) ? "Due" : "NotNow",
                AgentSetupOffer.Yes => "SetUp",
                AgentSetupOffer.Never => "Never",
                _ => "TakenBack",
            },
        };
        return Task.FromResult(Reply.Ok(state, new()
        {
            ["said"] = said is null or AgentSetupOffer.NotNow ? "nothing" : said,
            ["settings"] = _written ? "written" : "clean",
        }));
    }
}
