using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Addons;

/// <summary>
/// The card that asks whether BeagleTerm's tools may be written into an agent's own settings (<see cref="AgentSetupOffer"/>): which
/// agents it is for, what it says, and who can say yes. Its life from there is tests/Statewalk/models/agent-setup-offer.kdl.
/// </summary>
public sealed class AgentSetupOfferTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly List<string> _ran = [];
    private readonly PostStore _store;
    private readonly HostNotices _notices;
    private HashSet<string>? _off = [];

    public AgentSetupOfferTests()
    {
        _store = new PostStore(null, _time);
        _notices = new HostNotices(_store, _time, "box");
    }

    private static AgentIntegration Gemini => new("gemini", "Gemini CLI", true, false, "/home/u/.gemini/settings.json", null, Adds: "{ \"mcpServers\": 1 }");
    private static AgentIntegration Codex => new("codex", "Codex", true, false, "/home/u/.codex/config.toml", null, PerStart: true, Adds: "[mcp_servers.beagleterm]");

    private int _read;

    private AgentSetupOffer Offer(AgentIntegration agent) => new(new AgentIntegrations("bctl", _time, (_, args, _) =>
    {
        if (args[1] == "status") Interlocked.Increment(ref _read);
        if (args[1] != "status") lock (_ran) _ran.Add(string.Join(' ', args));
        return Task.FromResult((0, JsonSerializer.Serialize(new[] { agent }, JsonSerializerOptions.Web), ""));
    }), _notices, null, () => _off, _time);

    private async Task<List<Post>> SeenAsync(AgentIntegration agent, bool pastShim = false)
    {
        var offer = Offer(agent);
        offer.Seen(agent.Agent, pastShim);
        await offer.Looking.WaitAsync(TestTimeouts.Hang);
        return Cards();
    }

    private List<Post> Cards() => _store.List(Post.HostProjectKey).Where(p => p.InQueue).ToList();

    [Fact]
    public async Task The_card_names_the_file_and_shows_what_goes_into_it_and_has_three_answers()
    {
        var card = Assert.Single(await SeenAsync(Gemini));
        Assert.Equal("decide", card.Demand);
        Assert.Contains("`/home/u/.gemini/settings.json`", card.Body);
        Assert.Contains("{ \"mcpServers\": 1 }", card.Body);
        Assert.Contains("~/.agents/skills", card.Body);
        Assert.Equal([HostNotices.ActSetUp, HostNotices.ActNotNow, HostNotices.ActNever], card.Actions.Select(a => a.Id));
        Assert.Empty(_ran); // asking writes nothing
    }

    [Fact]
    public async Task Nobody_is_asked_about_an_agent_that_has_the_tools_or_cannot_be_given_them()
    {
        Assert.Empty(await SeenAsync(Gemini with { SetUp = true }));
        Assert.Empty(await SeenAsync(Gemini with { Installed = false }));
        Assert.Empty(await SeenAsync(Gemini with { Problem = "its settings could not be read" }));
        Assert.Empty(await SeenAsync(new("pi", "Pi", true, false, null, null, PerStart: true), pastShim: true));
        _off = ["agent:gemini"];
        Assert.Empty(await SeenAsync(Gemini));
        _off = null; // BEAGLE_AGENT_PLUGIN=off
        Assert.Empty(await SeenAsync(Gemini));
    }

    [Fact]
    public async Task An_agent_given_the_tools_per_start_is_asked_about_only_when_its_shell_went_past_the_shim()
    {
        Assert.Empty(await SeenAsync(Codex));
        Assert.Single(await SeenAsync(Codex, pastShim: true));
    }

    [Fact]
    public async Task An_agent_that_has_the_tools_is_looked_at_once()
    {
        var offer = Offer(Codex);
        for (var i = 0; i < 3; i++)
        {
            offer.Seen("codex", pastShim: false);
            await offer.Looking.WaitAsync(TestTimeouts.Hang);
            _time.Advance(TimeSpan.FromHours(1));
        }
        Assert.Equal(1, _read);
    }

    [Fact]
    public async Task One_terminal_that_has_the_tools_does_not_stand_in_for_another_that_went_past_the_shim()
    {
        var offer = Offer(Codex);
        offer.Seen("codex", pastShim: false);
        await offer.Looking.WaitAsync(TestTimeouts.Hang);
        offer.Seen("codex", pastShim: true); // the same tick
        await offer.Looking.WaitAsync(TestTimeouts.Hang);
        Assert.Single(Cards());
    }

    [Theory]
    [InlineData(true, null, true)]    // the window on the user's computer
    [InlineData(true, "remote", false)] // a phone
    [InlineData(false, null, false)]  // a terminal, or any other client
    public async Task Only_the_window_on_the_users_computer_can_say_yes(bool window, string? origin, bool taken)
    {
        var card = Assert.Single(await SeenAsync(Gemini));
        var chosen = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _notices.AgentSetupChoice = (agent, action) => { chosen.TrySetResult((agent, action)); return Task.CompletedTask; };
        var handler = new PostRpcHandler(_store, new ProjectRpcHandler(new ProjectRegistry(null, _time)))
        {
            Pressed = _notices.OnPressed,
            RefusesPress = HostNotices.OnlyOnThisComputer,
        };
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (window) Assert.True(origin is null ? client.TryDeclareWindow() : client.TryDeclareWindow(WindowOrigin.Remote));

        await PressAsync(HostNotices.ActSetUp);
        if (taken)
        {
            Assert.Equal(("gemini", HostNotices.ActSetUp), await chosen.Task.WaitAsync(TestTimeouts.Hang));
            return;
        }
        Assert.Contains(window ? "local-window-only" : "window-only", Encoding.UTF8.GetString(sink.ToArray()));
        Assert.Null(Assert.Single(Cards()).Pressed); // still there to be answered
        if (!window) return;

        // What changes no file is answered from a phone like any other card.
        await PressAsync(HostNotices.ActNever);
        Assert.Equal(("gemini", HostNotices.ActNever), await chosen.Task.WaitAsync(TestTimeouts.Hang));

        Task PressAsync(string action) => handler.HandleAsync("notice.action", client, JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(7, "notice.action", JsonSerializer.SerializeToNode(new { id = card.Id, actionId = action })))!, CancellationToken.None);
    }

    [Fact]
    public async Task Yes_has_bctl_write_it_and_a_write_that_fails_is_told()
    {
        var offer = Offer(Gemini);
        await offer.Pressed("gemini", HostNotices.ActSetUp);
        Assert.Equal(["agents setup --agent gemini"], _ran);
        Assert.Equal(AgentSetupOffer.Yes, offer.AnswerFor("gemini"));

        await offer.Pressed("gone", HostNotices.ActSetUp);
        Assert.Null(offer.AnswerFor("gone"));
        Assert.Contains("No such agent on this host", Assert.Single(Cards()).Body);
    }
}
