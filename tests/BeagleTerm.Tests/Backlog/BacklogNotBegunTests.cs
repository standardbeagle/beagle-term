using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>An agent that stands at a page and never begins is said to, once, with what the page waits for; one that works never is.</summary>
public sealed class BacklogNotBegunTests : IDisposable
{
    private const string FirstRun = "Let's get started.\n\nChoose the text style that looks best with your terminal\n❯ 1. Dark mode ✔\n  2. Light mode";

    private readonly TestTempDir _temp = TestTempDir.Create("not-begun");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero));
    private readonly PostStore _posts;
    private readonly BacklogService _service;
    private readonly BacklogBeginNotices _notices;
    private readonly HashSet<string> _live = [];
    private bool? _begun = false;
    private string? _screen = FirstRun;
    private BacklogAgentFacts _facts = new("needs-input");
    private int _starts;

    public BacklogNotBegunTests()
    {
        _posts = new PostStore(Path.Combine(_temp.Path, "posts.db"), _time);
        _service = new BacklogService(new BacklogStore(Path.Combine(_temp.Path, "backlog.db")), _time, maxRunning: 1)
        {
            NudgeOnChange = false,
            IsLive = _live.Contains,
            ProjectRoot = _ => { Directory.CreateDirectory(Path.Combine(_temp.Path, "checkout", ".git")); return Path.Combine(_temp.Path, "checkout"); },
            TellsBeginning = _ => true,
            BeginOf = _ => new(_begun, BacklogStartScreen.Read(_screen)),
            FactsOf = _ => _facts,
        };
        _service.Start = (_, _, _, _) =>
        {
            var pid = "p-" + ++_starts;
            _live.Add(pid);
            return Task.FromResult(BacklogStartResult.Started(pid));
        };
        _notices = new BacklogBeginNotices(_service, _posts);
        _service.Looked = _notices.SyncAll;
    }

    public void Dispose() { _service.Dispose(); _temp.Dispose(); }

    private Task TickAsync(double minutes = 0) { _time.Advance(TimeSpan.FromMinutes(minutes)); return _service.TickAsync(CancellationToken.None); }

    private async Task<string> StartedAsync(string title = "The task")
    {
        var id = _service.Add(new BacklogService.AddRequest("a", "A", BacklogAgents.Claude, "do it", title, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        await TickAsync();
        return id;
    }

    private BacklogItem Item(string id) => _service.Store.Get(id)!;

    [Fact]
    public async Task It_is_marked_once_on_the_item_and_once_in_the_inbox_and_keeps_its_slot()
    {
        var id = await StartedAsync();
        await TickAsync(2.9);
        Assert.Null(Item(id).NotBegun);
        Assert.Empty(_posts.List());

        await TickAsync(0.2);
        Assert.Equal(BacklogStates.Running, Item(id).State);
        Assert.Equal(BacklogStartPage.FirstRun, Item(id).NotBegun!.Screen!.Page);
        var told = Assert.Single(_posts.List());
        Assert.Equal(("a", "Not begun: The task", id), (told.ProjectKey, told.Title, told.Work!.ItemId));
        Assert.Contains("first-run page", told.Body);

        // The wire's words, for every client.
        var wire = JsonSerializer.SerializeToElement(new BacklogRpcHandler(_service, new ProjectRegistry(null)).Wire(Item(id)));
        Assert.Equal("running", wire.GetProperty("state").GetString());
        Assert.Contains("first-run page", wire.GetProperty("notBegun").GetProperty("text").GetString());

        // A question nobody answers frees a slot after 15 minutes; this is none, and another agent would stand there too.
        await StartedAsync("The next");
        for (var i = 0; i < 20; i++) await TickAsync(2);
        Assert.Equal(1, _starts);
        Assert.False(_service.SlotOf(Item(id))!.Free);
        Assert.Single(_posts.List());
    }

    [Fact]
    public async Task The_mark_and_the_notice_go_when_it_begins_and_it_is_judged_no_more()
    {
        var id = await StartedAsync();
        await TickAsync(4);
        Assert.Single(_posts.List());
        _begun = true;
        _facts = new("working");
        await TickAsync(1);
        Assert.Null(Item(id).NotBegun);
        Assert.Empty(_posts.List());
        _begun = false;
        await TickAsync(10);
        Assert.Null(Item(id).NotBegun);
        Assert.Empty(_posts.List());
    }

    [Fact]
    public async Task The_notice_goes_with_its_agent_and_the_next_start_gets_its_own()
    {
        var id = await StartedAsync();
        await TickAsync(4);
        var first = Assert.Single(_posts.List()).Id;
        _live.Clear();
        _service.OnExited("p-1", 1);
        await TickAsync();
        Assert.Empty(_posts.List());

        _service.Retry(id);
        await TickAsync(1);
        Assert.Equal((2, BacklogStates.Running), (_starts, Item(id).State));
        Assert.Null(Item(id).NotBegun);
        await TickAsync(4);
        Assert.NotEqual(first, Assert.Single(_posts.List()).Id);
    }

    /// <summary>Not told is never a no: neither one that works on its first answer, nor one whose reports cannot be had.</summary>
    [Fact]
    public async Task One_that_cannot_be_judged_is_never_marked()
    {
        _begun = null;
        var id = await StartedAsync();
        await TickAsync(60);
        Assert.Null(Item(id).NotBegun);
        _begun = false;
        _service.TellsBeginning = _ => false;
        _service.OnExited("p-1", 1);
        _service.Retry(id);
        await TickAsync(1);
        await TickAsync(60);
        Assert.Equal(2, _starts);
        Assert.Null(Item(id).NotBegun);
        Assert.Empty(_posts.List());
    }

    [Fact]
    public async Task An_unknown_page_is_quoted_without_secrets_and_its_spinner_is_no_news()
    {
        _screen = "Welcome to the all new thing\n\n  token=ghp_abcdefghijklmnopqrstuvwxyz0123456789\n| Loading\n  Press Enter to go on\n";
        var id = await StartedAsync();
        await TickAsync(4);
        var text = Item(id).NotBegun!.Screen!.Text;
        Assert.Contains("Press Enter to go on", text);
        Assert.Contains("Press Enter to go on", Assert.Single(_posts.List()).Body);
        Assert.DoesNotContain("ghp_", text);

        _screen = _screen.Replace("| Loading", "/ Loading");
        await TickAsync(1);
        Assert.Equal(text, Item(id).NotBegun!.Screen!.Text);
        // The user got past it, to the next page.
        _screen = "Trust this folder?\n❯ 1. Yes, I trust this folder";
        await TickAsync(1);
        Assert.Equal(BacklogStartPage.Trust, Item(id).NotBegun!.Screen!.Page);
        Assert.Contains("trust its folder", Assert.Single(_posts.List()).Body);
        // Dismissed, it is not given again, whatever page comes next.
        _posts.Dismiss([_posts.List()[0].Id], null);
        _screen = FirstRun;
        await TickAsync(1);
        Assert.Empty(_posts.List());
    }

    /// <summary>Marked at its first page, got past it by the user, and it works with its hooks off: nothing would ever clear the mark.</summary>
    [Fact]
    public async Task One_that_turns_out_not_to_report_is_judged_no_more()
    {
        var id = await StartedAsync();
        await TickAsync(4);
        Assert.NotNull(Item(id).NotBegun);
        _service.BeginOf = _ => new(null, BacklogStartScreen.Read(null), Reports: false);
        await TickAsync(1);
        Assert.Null(Item(id).Begin);
        Assert.Empty(_posts.List());
    }

    /// <summary>A restart or a live upgrade between the start and the limit loses neither.</summary>
    [Fact]
    public async Task It_is_on_record()
    {
        var id = await StartedAsync();
        await TickAsync(4);
        var again = new BacklogStore(Path.Combine(_temp.Path, "backlog.db")).Get(id)!;
        Assert.Equal(Item(id).Begin, again.Begin);
        Assert.True(again.Begin!.Told);
    }

    /// <summary>The daemon's own wiring: its backlog asks the terminals.</summary>
    [Fact]
    public async Task The_daemon_asks_the_terminals_whether_an_agent_has_begun()
    {
        var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            var item = new BacklogItem { Id = "bl_1", Project = "a", ProjectName = "a", Title = "t", Prompt = "do it", Agent = BacklogAgents.Agy, ProcessId = "gone" };
            Assert.True(daemon.BacklogForTests.TellsBeginning(item));
            Assert.False(daemon.BacklogForTests.TellsBeginning(item with { Agent = BacklogAgents.Claude })); // no session to start it in
            Assert.Null(daemon.BacklogForTests.BeginOf(item));
            Assert.Same(daemon.ProcessHandlerForTests, daemon.BacklogForTests.BeginOf.Target);
        }
        finally { await daemon.DisposeAsync(); }
    }

    [Fact]
    public void A_terminal_with_the_plugin_is_one_whose_claude_reports()
    {
        var tools = Path.Combine(_temp.Path, "tools");
        var plugin = AgentPluginEnvironment.PluginDirectory(tools);
        bool Reports(string? dirs) => AgentPluginEnvironment.IsIn(dirs is null ? new Dictionary<string, string>() : new() { ["CLAUDE_CODE_PLUGIN_DIRS"] = dirs }, tools);
        Assert.True(Reports("/other" + Path.PathSeparator + plugin));
        Assert.False(Reports("/other"));
        Assert.False(Reports(null));
    }

    [Theory]
    [InlineData(FirstRun, nameof(BacklogStartPage.FirstRun))]
    [InlineData("Do you trust the contents of this project?\n> Yes, I trust this folder", nameof(BacklogStartPage.Trust))]
    [InlineData("Trust this folder?\n❯ 1. Yes, I trust this folder", nameof(BacklogStartPage.Trust))]
    [InlineData("❯ do it\n  ⎿  Not logged in · Please run /login", nameof(BacklogStartPage.SignIn))]
    [InlineData("You are currently not signed in", nameof(BacklogStartPage.SignIn))]
    [InlineData("❯ do it\n  ⎿  You've hit your weekly limit · resets 5pm", nameof(BacklogStartPage.Limit))]
    [InlineData("Something else", nameof(BacklogStartPage.Other))]
    [InlineData("", nameof(BacklogStartPage.Other))]
    [InlineData(null, nameof(BacklogStartPage.Other))]
    // What came last is what it waits at.
    [InlineData("Choose the text style\nNot logged in · Please run /login", nameof(BacklogStartPage.SignIn))]
    public void The_page_is_named(string? screen, string page)
    {
        var read = BacklogStartScreen.Read(screen);
        Assert.Equal(page, read.Page.ToString());
        Assert.NotEqual("", read.Text);
    }

    [Fact]
    public void A_quote_is_short()
    {
        var read = BacklogStartScreen.Read(string.Join('\n', Enumerable.Range(0, 30).Select(i => $"line {i} " + new string('x', 200))));
        Assert.InRange(read.Text.Length, 1, 500);
        Assert.Contains("line 29", read.Text);
    }
}
