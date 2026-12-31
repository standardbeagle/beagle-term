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

    [Fact]
    public async Task ItsSize_IsThatOfItsFile()
    {
        var id = Write(_work, Said(_work, "some words"));
        var bytes = new FileInfo(Path.Combine(_projects, ClaudeSessionDirectory.Encode(_work), id + ".jsonl")).Length;
        Assert.Equal(bytes, Assert.Single((await PageAsync()).Items).Size);
    }

    [Fact]
    public async Task ANameOfTheUsers_IsShownAndFound_AndClaudesFileStaysAsItIs()
    {
        var id = Write(_work, Said(_work, "first words"), Json(new { type = "ai-title", aiTitle = "Its title" }));
        var file = Path.Combine(_projects, ClaudeSessionDirectory.Encode(_work), id + ".jsonl");
        var (before, written) = (File.ReadAllBytes(file), File.GetLastWriteTimeUtc(file));

        Assert.Equal(new ClaudeConversationRenamed("The parser work", true), await _list.RenameAsync(new(_work, id, "  The parser\n work "), default));
        var item = Assert.Single((await PageAsync("parser")).Items);
        Assert.Equal((id, "The parser work", true, _work), (item.Id, item.Title, item.Renamed, item.Cwd));
        // Its own title still finds it.
        Assert.Single((await PageAsync("its title")).Items);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));

        Assert.Equal(new ClaudeConversationRenamed("Its title", false), await _list.RenameAsync(new(_work, id, " "), default));
        Assert.False(Assert.Single((await PageAsync()).Items).Renamed);
    }

    [Fact]
    public async Task ANameForAThread_KeepsWhereItCameFrom()
    {
        var gone = Path.Combine(_temp.Path, "gone", "copy");
        var parent = Write(_work, Said(_work, "the chat"));
        var thread = Write(gone, Said(gone, "the thread", "thread/1"));
        await _links.SaveAsync(new ClaudeConversationLink(thread, gone, _work) { Parent = parent, Root = gone, Branch = "thread/1" });
        await _list.RenameAsync(new(_work, thread, "Renamed"), default);
        var item = (await PageAsync()).Items[0];
        Assert.Equal(("Renamed", parent, gone), (item.Title, item.ParentId, item.Cwd));
        Assert.Equal((gone, "thread/1"), (_links.Get(thread)!.Root, _links.Get(thread)!.Branch));
    }

    [Fact]
    public async Task AConversationOfAnotherProject_IsNotRenamedFromHere()
    {
        var other = Path.Combine(_temp.Path, "src", "other");
        var id = Write(other, Said(other, "unrelated"));
        Assert.Null(await _list.RenameAsync(new(_work, id, "Mine"), default));
        Assert.Null(await _list.RenameAsync(new(_work, "00000000-0000-4000-8000-0000000000ff", "Nobody"), default));
        Assert.Null(_links.Get(id));
    }

    [Fact]
    public async Task OnlyThoseOfThisVeryFolder_WhenAskedForHere()
    {
        var mine = Write(_work, Said(_work, "in the folder"));
        var inside = Path.Combine(_work, "sub");
        Write(inside, Said(inside, "newer, in a subfolder"));
        Assert.Equal(2, (await PageAsync()).Items.Count);
        var page = await _list.PageAsync(new ClaudeConversationListRequest(_work, Limit: 1, Here: true), default);
        Assert.Equal([mine], page.Items.Select(i => i.Id));
    }

    [SkippableFact]
    public async Task AFolderOpenedThroughALink_IsTheFolderItLeadsTo()
    {
        Skip.If(OperatingSystem.IsWindows(), "a link needs a right there");
        var mine = Write(_work, Said(_work, "in the folder"));
        var link = Path.Combine(_temp.Path, "link");
        Directory.CreateDirectory(_work);
        Directory.CreateSymbolicLink(link, _work);
        var page = await _list.PageAsync(new ClaudeConversationListRequest(link, Limit: 1, Here: true), default);
        Assert.Equal([mine], page.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task ANameGivenWhileItStarts_StaysWhenItGoesOnInAnotherFolder()
    {
        var id = Write(_work, Said(_work, "its title"));
        var chosen = new ClaudeConversationLink(id, _work, _work) { Name = _links.Get(id)?.Name };
        await _list.RenameAsync(new(_work, id, "Parser"), default);
        await _links.MoveToAsync(chosen);
        Assert.Equal("Parser", _links.Get(id)!.Name);
    }

    private ClaudeConversationPreview PreviewOf(string id) =>
        ClaudeConversationFile.Preview(Path.Combine(_projects, ClaudeSessionDirectory.Encode(_work), id + ".jsonl"));

    private static string Answered(string text) =>
        Json(new { type = "assistant", timestamp = "2026-01-01T00:00:00Z", message = new { role = "assistant", content = new object[] { new { type = "text", text } } } });

    [Fact]
    public void APreview_IsWhatWasSaidLast_AndNothingElse()
    {
        var id = Write(_work, Said(_work, "the question"),
            Json(new { type = "assistant", message = new { role = "assistant", content = new object[] { new { type = "tool_use", name = "Bash", input = new { } } } } }),
            Json(new { type = "user", message = new { role = "user", content = new object[] { new { type = "tool_result", content = "tool output" } } } }),
            Json(new { type = "user", isMeta = true, message = new { role = "user", content = "bookkeeping" } }),
            Json(new { type = "user", isCompactSummary = true, message = new { role = "user", content = "a summary" } }),
            Json(new { type = "assistant", isSidechain = true, message = new { role = "assistant", content = "a subagent" } }),
            Answered("the answer"));
        var preview = PreviewOf(id);
        Assert.Equal([("user", "the question", null), ("assistant", "the answer", "2026-01-01T00:00:00Z")], preview.Items.Select(i => (i.Role, i.Text, i.At)));
        Assert.False(preview.Earlier);
    }

    [Fact]
    public void APreview_IsBounded_AndLeavesSecretsOut()
    {
        var process = $"preview-{Guid.NewGuid():N}";
        var secret = ProcessTokens.Issue(process);
        var id = Write(_work, [.. Enumerable.Range(0, 20).Select(i => Said(_work, $"message {i}")), Said(_work, "my key is " + secret), Answered(new string('x', 5000))]);
        ClaudeConversationPreview preview;
        try { preview = PreviewOf(id); }
        finally { ProcessTokens.Revoke(process); }
        Assert.Equal(ClaudeConversationFile.MaxPreviewed, preview.Items.Count);
        Assert.True(preview.Earlier);
        Assert.Equal(ClaudeConversationFile.MaxPreviewChars + 1, preview.Items[^1].Text.Length);
        Assert.DoesNotContain(secret, preview.Items[^2].Text);
        Assert.StartsWith("my key is ", preview.Items[^2].Text);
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
