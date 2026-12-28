using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary><c>claudeconv.list</c>: which files are a project's conversations, in what order, and how little of them is read.</summary>
public sealed class ClaudeConversationListTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("claude-list");
    private readonly string _projects;
    private readonly string _work;
    private readonly ClaudeConversationLinks _links = new(store: null);
    private readonly ClaudeConversationList _list;
    private int _count;

    public ClaudeConversationListTests()
    {
        _projects = Path.Combine(_temp.Path, "config", "projects");
        _work = Path.Combine(_temp.Path, "src", "my-proj");
        Directory.CreateDirectory(_projects);
        Directory.CreateDirectory(_work);
        _list = new ClaudeConversationList { ProjectsRoot = () => _projects, Links = _links, HolderOf = _ => null };
    }

    public void Dispose() => _temp.Dispose();

    private static string Json(object line) => JsonSerializer.Serialize(line);

    private static string Said(string cwd, string text, string branch = "main") =>
        Json(new { type = "user", isSidechain = false, cwd, gitBranch = branch, message = new { role = "user", content = text } });

    private string Write(string cwd, params string[] lines) => WriteIn(ClaudeSessionDirectory.Encode(cwd), lines);

    /// <summary>A conversation newer than all before it; its id.</summary>
    private string WriteIn(string folder, params string[] lines)
    {
        var id = $"00000000-0000-4000-8000-{++_count:D12}";
        Directory.CreateDirectory(Path.Combine(_projects, folder));
        var file = Path.Combine(_projects, folder, id + ".jsonl");
        File.WriteAllText(file, string.Join('\n', lines) + "\n");
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(_count));
        return id;
    }

    private Task<ClaudeConversationPage> PageAsync(string? query = null, string? cursor = null, int? limit = null) =>
        _list.PageAsync(new ClaudeConversationListRequest(_work, query, cursor, limit), CancellationToken.None);

    [Fact]
    public async Task ItsPages_AreNewestFirst_AndHoldEachOnce()
    {
        var ids = Enumerable.Range(0, 7).Select(i => Write(_work, Said(_work, $"message {i}"))).Reverse().ToList();
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await PageAsync(cursor: cursor, limit: 3);
            Assert.True(page.Items.Count <= 3);
            seen.AddRange(page.Items.Select(i => i.Id));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(ids, seen);
    }

    [Fact]
    public async Task AFolderWhoseNameIsSpelledTheSame_IsAnotherProject()
    {
        var inside = Path.Combine(_work, "sub");
        var mine = Write(inside, Said(inside, "in a subfolder"));
        // Both are "…-my-proj-sub" to Claude Code.
        var sibling = Path.Combine(_temp.Path, "src", "my-proj-sub");
        Write(sibling, Said(sibling, "someone else's"));
        Write(Path.Combine(_temp.Path, "src", "other"), Said(Path.Combine(_temp.Path, "src", "other"), "unrelated"));
        Assert.Equal([mine], (await PageAsync()).Items.Select(i => i.Id));
    }

    [Fact]
    public async Task OnlyConversations_AreListed()
    {
        var folder = ClaudeSessionDirectory.Encode(_work);
        var one = Write(_work, Said(_work, "real"));
        File.WriteAllText(Path.Combine(_projects, folder, "agent-abc.jsonl"), Said(_work, "a subagent"));
        Write(_work, Json(new { type = "mode", cwd = _work })); // nobody said anything
        Write(_work, "not json at all");
        Write(_work);
        Assert.Equal([one], (await PageAsync()).Items.Select(i => i.Id));
    }

    [Fact]
    public async Task TheTitle_IsTheLastOne_ElseTheUsersFirstWords()
    {
        var titled = Write(_work, Said(_work, "first words"), Json(new { type = "ai-title", aiTitle = "Old" }), Json(new { type = "ai-title", aiTitle = "New title" }));
        var plain = Write(_work, Said(_work, "<command-name>/clear</command-name>"), Said(_work, "first\n  words   here", "topic"));
        var items = (await PageAsync()).Items.ToDictionary(i => i.Id);
        Assert.Equal("New title", items[titled].Title);
        Assert.Equal("first words here", items[plain].Title);
        Assert.Equal("topic", items[plain].Branch);
    }

    [Fact]
    public async Task ALongConversation_IsReadAtItsEndsOnly()
    {
        var filler = Json(new { type = "assistant", cwd = _work, message = new { role = "assistant", content = new string('x', 100_000) } });
        var id = Write(_work, [Said(_work, "how it began"), .. Enumerable.Repeat(filler, 30), Json(new { type = "ai-title", aiTitle = "How it is called" }),
            Json(new { type = "system", cwd = _work, gitBranch = "later" })]);
        var item = Assert.Single((await PageAsync()).Items);
        Assert.Equal((id, "How it is called", "later"), (item.Id, item.Title, item.Branch));
    }

    [Fact]
    public async Task AFirstLinePastTheFirstRead_IsStillFound()
    {
        var hook = Json(new { type = "attachment", content = new string('h', 200_000) });
        var id = Write(_work, hook, Said(_work, "after a long start"));
        Assert.Equal([(id, "after a long start")], (await PageAsync()).Items.Select(i => (i.Id, i.Title)));
    }

    [Fact]
    public async Task ASearch_LooksAtTitleFolderAndBranch_ForEveryWord()
    {
        var a = Write(_work, Said(_work, "Fix the login page", "topic/login"));
        var b = Write(_work, Said(_work, "Write the login docs"));
        Assert.Equal([b, a], (await PageAsync("LOGIN")).Items.Select(i => i.Id));
        Assert.Equal([a], (await PageAsync("topic fix")).Items.Select(i => i.Id));
        Assert.Empty((await PageAsync("logout")).Items);
    }

    [Fact]
    public async Task ASearchThatFindsNothing_StopsReading_AndCanGoOn()
    {
        var wanted = Write(_work, Said(_work, "needle"));
        for (var i = 0; i < ClaudeConversationList.MaxReads; i++) Write(_work, Said(_work, "hay"));
        var page = await PageAsync("needle");
        Assert.Empty(page.Items);
        Assert.NotNull(page.NextCursor);
        page = await PageAsync("needle", page.NextCursor);
        Assert.Equal([wanted], page.Items.Select(i => i.Id));
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task AThread_NamesTheConversationItCameFrom_AndTheFolderItGoesOnIn()
    {
        var gone = Path.Combine(_temp.Path, "gone", "copy");
        var parent = Write(_work, Said(_work, "the chat"));
        var thread = Write(gone, Said(gone, "the thread", "thread/1"));
        Assert.Equal([parent], (await PageAsync()).Items.Select(i => i.Id)); // nothing says whose it is
        await _links.SaveAsync(new ClaudeConversationLink(thread, gone, _work) { Parent = parent, Root = gone, Branch = "thread/1" });
        var item = (await PageAsync()).Items[0];
        Assert.Equal((thread, parent, gone, false), (item.Id, item.ParentId, item.Cwd, item.FolderExists));
    }

    [SkippableFact]
    public async Task ALinkedFolderOrFile_IsNotFollowed()
    {
        Skip.If(OperatingSystem.IsWindows(), "links need a privilege there");
        var outside = Path.Combine(_temp.Path, "outside");
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "00000000-0000-4000-8000-00000000ffff.jsonl");
        File.WriteAllText(secret, Said(_work, "not yours"));
        var mine = Write(_work, Said(_work, "mine"));
        File.CreateSymbolicLink(Path.Combine(_projects, ClaudeSessionDirectory.Encode(_work), "00000000-0000-4000-8000-00000000fffe.jsonl"), secret);
        Directory.CreateSymbolicLink(Path.Combine(_projects, ClaudeSessionDirectory.Encode(_work) + "-x"), outside);
        Assert.Equal([mine], (await PageAsync()).Items.Select(i => i.Id));
    }
}
