using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.SessionServer.Conversations;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Conversations;

/// <summary>
/// Which conversations open panels have, from real files and databases in a folder of the test's own. SIMULATED: what runs. The records
/// are as a server leaves them; <see cref="ConversationListServerTests"/> has real ones.
/// </summary>
public sealed class ConversationListTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("conversations");
    private readonly List<LivePanel> _live = [];
    private readonly AgentConversations _taken;
    private readonly SessionStore _desktops;
    private bool _settled = true, _saves = true;

    public ConversationListTests()
    {
        _desktops = new SessionStore(TempStore.Migrated(Path.Combine(Data, "desktops.db")));
        _desktops.UpsertDesktop(new Desktop { Id = "open", Name = "Open" });
        _desktops.UpsertDesktop(new Desktop { Id = "away", Name = "Away", DetachedAt = DateTime.UtcNow });
        _taken = new AgentConversations(() => Open(Data));
        _taken.Load();
    }

    public void Dispose()
    {
        _desktops.Dispose();
        _dir.Dispose();
    }

    private string Data => _dir.File("data");
    private string OtherData => _dir.File("data/instances/second");

    private static SqliteConnection Open(string data)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "posts.db"), Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private ConversationLook Look()
    {
        Assert.True(_taken.Save());
        return new ConversationList(() => [new(Data, Path.Combine(Data, "transcripts")), new(OtherData, Path.Combine(OtherData, "transcripts"))],
            Data, () => _live, () => _saves, () => _settled).Look();
    }

    private ListedConversation Only() { var look = Look(); Assert.Empty(look.Problems); return Assert.Single(look.Conversations); }

    private static string NewId() => Guid.NewGuid().ToString();

    private void Take(string process, string id, string agent = "claude") => _taken.Take(process, $"{agent}:{id}", null, "/work/app", DateTime.UtcNow, starting: false);
    private void End(string process) => _taken.Change(process, r => r with { Left = true });

    private string Record(string kind, string key, object header, params string[] lines) => Record(Data, kind, key, header, lines);

    private static string Record(string data, string kind, string key, object header, params string[] lines)
    {
        var fields = JsonSerializer.SerializeToElement(header).EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        (fields["beagleTranscript"], fields["kind"], fields["key"]) = (1, kind, key);
        var path = Path.Combine(data, "transcripts", kind, key + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, [JsonSerializer.Serialize(fields), .. lines]);
        return path;
    }

    private void Resumable(string process, string id) => Record("resume", process, new { argv = new[] { "claude", "--resume", id }, cwd = "/work/app" });

    private static string Stream(string id) => Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"type":"system","subtype":"init","session_id":"{{id}}"}""" + "\n"));

    private void Tile(string process, string desktop = "open", string? kind = "local", string? uri = null, string command = "bash", string type = "pty") =>
        _desktops.UpsertDesktopProcess(new DesktopProcess
        {
            Id = "tile-" + process, DesktopId = desktop, Name = process, Type = type, Command = command, Cwd = "/work/app", SourceKind = kind, SourceUri = uri, DaemonProcessId = process,
        });

    [Fact]
    public void ALostTerminalAndALostChat_AreListedWithTheirDesktops_AndGoneOnceClosed()
    {
        var (terminal, chat) = (NewId(), NewId());
        Resumable("t", terminal);
        Tile("t");
        var record = Record("pipes", "c", new { cwd = "/work/chat" }, Stream(chat));
        _desktops.UpsertDesktopAttachment(new DesktopAttachment { AttachmentId = "c", DesktopId = "away", Kind = DesktopAttachmentKinds.Claude });

        var listed = Look().Conversations.ToDictionary(c => c.Process);
        Assert.Equal(("claude", terminal, new PanelDesktop("open", false), ConversationState.ProcessGone, "default"),
            (listed["t"].Agent, listed["t"].Id, listed["t"].Desktop, listed["t"].State, listed["t"].Instance));
        Assert.Equal((chat, "/work/chat", new PanelDesktop("away", true)), (listed["c"].Id, listed["c"].Folder, listed["c"].Desktop));

        File.Delete(record);
        _desktops.DeleteDesktopAttachment("c");
        Assert.Equal("t", Only().Process);
    }

    [Fact]
    public void AfterClear_TheNewerIdIsListed_WithTheOlderAsEarlier_AlsoInTheTerminalThatTookItUpAgain()
    {
        string[] ids = [NewId(), NewId(), NewId()];
        foreach (var id in ids) { Take("t", id); Assert.True(_taken.Save()); }
        _live.Add(new("t", "claude", "claude:" + ids[2], "/work/app"));
        var c = Only();
        Assert.Equal((ids[2], ConversationState.Running), (c.Id, c.State));
        Assert.Equal(ids[..2], c.Earlier);

        // Closed, and resumed in another terminal: nothing but the conversation says that the two belong together.
        _taken.Remove("t");
        Take("next", ids[2]);
        _live[0] = new("next", "claude", "claude:" + ids[2], "/work/app");
        Assert.Equal(("next", ids[2]), (Only().Process, Only().Id));
        Assert.Equal(ids[..2], Only().Earlier);
    }

    [Fact]
    public void AChatsStream_SaysItsEarlierIds()
    {
        var (older, newer) = (NewId(), NewId());
        Record("pipes", "c", new { cwd = "/work/app" }, Stream(older), "a note of the server's", Stream(newer));
        Assert.Equal(newer, Only().Id);
        Assert.Equal([older], Only().Earlier);
    }

    [Fact]
    public void AChatsStream_IsReadAgain_WhenItGrewOrAnotherFileTookItsPlace()
    {
        var (first, second, third) = (NewId(), NewId(), NewId());
        var records = new PanelRecords();
        IReadOnlyCollection<string> Ids() => Assert.Single(records.Read(new(Data, Path.Combine(Data, "transcripts")))).Ids;
        var file = Record("pipes", "c", new { cwd = "/work/app" }, Stream(first));
        Assert.Equal([first], Ids());
        Assert.Equal([first], Ids());
        File.AppendAllLines(file, [Stream(second)]);
        Assert.Equal([first, second], Ids());

        // Of the same length and time: only the file itself is another.
        var (old, writtenAt) = (File.ReadAllText(file), File.GetLastWriteTimeUtc(file));
        File.WriteAllText(file + ".new", old.Replace(Stream(second), Stream(third)));
        File.Delete(file);
        File.Move(file + ".new", file);
        File.SetLastWriteTimeUtc(file, writtenAt);
        Assert.Equal([first, third], Ids());
    }

    [Fact]
    public void ClaudeEndedInAnOpenTerminal_StaysListedUntilTheTerminalIsClosed()
    {
        var (first, second) = (NewId(), NewId());
        Take("t", first);
        End("t");
        _live.Add(new("t", null, null, "/work/app"));
        Assert.Equal((first, ConversationState.EndedByUser), (Only().Id, Only().State));

        // Another one in the same terminal did not go on from it.
        Take("t", second);
        _live[0] = new("t", "claude", "claude:" + second, "/work/app");
        var both = Look().Conversations.ToDictionary(c => c.Id!);
        Assert.Equal((ConversationState.EndedByUser, ConversationState.Running), (both[first].State, both[second].State));
        Assert.Empty(both[second].Earlier);

        // The server went, the tile stands.
        End("t");
        _live.Clear();
        Tile("t");
        Assert.All(Look().Conversations, c => Assert.Equal(ConversationState.EndedByUser, c.State));
        _desktops.DeleteDesktopProcess("tile-t");
        var closed = Look();
        Assert.Empty(closed.Conversations);
        Assert.Equal(2, closed.Forgotten.Count);
    }

    /// <summary>After a restart the window opens it again under another id: to the user it is the same terminal.</summary>
    [Fact]
    public void AReopenedTerminal_StillHasWhatWasEndedInTheLostOne_AndWhatCanBeResumedThere()
    {
        var (ended, cut, other) = (NewId(), NewId(), NewId());
        Take("old", ended);
        End("old");
        Take("old", cut);
        Resumable("old", cut);
        _taken.TakesPlaceOf("old", "new");
        _live.Add(new("new", null, null, "/work/app"));
        Tile("new");
        (string, string?, ConversationState)[] Listed() => [.. Look().Conversations.Select(c => (c.Process, c.Id, c.State)).OrderBy(c => c.State)];
        Assert.Equal([("new", cut, ConversationState.ProcessGone), ("new", ended, ConversationState.EndedByUser)], Listed());

        // Something else runs there; the one that was cut off still waits.
        Take("new", other);
        _live[0] = new("new", "claude", "claude:" + other, "/work/app");
        Assert.Equal([("new", other, ConversationState.Running), ("new", cut, ConversationState.ProcessGone), ("new", ended, ConversationState.EndedByUser)], Listed());

        End("new");
        Take("new", cut);
        _live[0] = new("new", "claude", "claude:" + cut, "/work/app");
        Assert.Equal(3, Listed().Length);
        Assert.Equal(("new", cut, ConversationState.Running), Listed()[0]);

        // What it went on from before the restart is no entry of its own once it is ended.
        var next = NewId();
        Take("lost", other);
        Take("lost", next);
        _taken.TakesPlaceOf("lost", "again");
        Take("again", next);
        End("again");
        _live.Add(new("again", null, null, "/work/app"));
        var last = Assert.Single(Look().Conversations, c => c.Process == "again");
        Assert.Equal((next, ConversationState.EndedByUser), (last.Id, last.State));
        Assert.Equal([other], last.Earlier);

        Assert.Equal(["old"], _taken.Closed("new"));
        Assert.Empty(_taken.Closed("new"));
    }

    /// <summary>Its mail and questions wait for whoever resumes it: that is no panel.</summary>
    [Fact]
    public void AConversationKeptForItsMailAlone_IsNotListed()
    {
        Take("closed", NewId());
        var look = Look();
        Assert.True(look.Complete);
        Assert.Empty(look.Conversations);
    }

    [Fact]
    public void AnotherAgent_AndAConversationThatIsNotKnown_AreListedWithTheirFolder()
    {
        _live.Add(new("x", "codex", null, "/work/x"));
        Record("resume", "k", new { argv = new[] { "claude", "--continue" }, cwd = "/work/k" });
        Record("acp", "a", new { agentSessionId = "ses_1", cwd = "/work/a", command = "opencode acp" });
        var listed = Look().Conversations.ToDictionary(c => c.Process);
        Assert.Equal(("codex", null, "/work/x", ConversationState.Running), (listed["x"].Agent, listed["x"].Id, listed["x"].Folder, listed["x"].State));
        Assert.Equal(("claude", null, "/work/k"), (listed["k"].Agent, listed["k"].Id, listed["k"].Folder));
        Assert.Equal(("opencode", "ses_1"), (listed["a"].Agent, listed["a"].Id));
    }

    /// <summary>One chat, named in three ways: by its own id, the caller's and the ledger's.</summary>
    [Fact]
    public void AnAgentChat_IsListedOnce()
    {
        Record("acp", "s", new { agentSessionId = "ses_1", cwd = "/work/a", command = "opencode acp" });
        Take("acp-s", "ses_1", "acp");
        _live.Add(new("acp:s", "acp", "acp:ses_1", "/work/a"));
        Assert.Equal(("opencode", "ses_1", "s", ConversationState.Running), (Only().Agent, Only().Id, Only().Process, Only().State));
    }

    [Fact]
    public void WhatAServerWroteDown_IsListed_AndEveryConversationThatWaitsForTheShell()
    {
        var (shell, first, second) = (NewId(), NewId(), NewId());
        File.WriteAllText(Path.Combine(Data, "restart-record.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["server"] = new { Entries = new Dictionary<string, object>
            {
                ["r"] = new { Shell = true, Running = new { Program = "claude" }, Conversation = "claude:" + shell, Folder = "/work/r", SessionManagerId = NewId() },
                ["plain"] = new { Shell = true, Folder = "/work/plain" },
            } },
        }));
        File.WriteAllText(Path.Combine(Data, "shutdown-ledger.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["l"] = new { Agent = "claude", Cwd = "/work/l", ShellResume = new[] { "claude", "--resume", first }, Then = new { Argv = new[] { "claude", "--resume", second } } },
        }));
        var look = Look();
        Assert.True(look.Complete);
        Assert.Equal(new[] { ("l", first), ("l", second), ("r", shell) }.Order(), look.Conversations.Select(c => (c.Process, c.Id!)).Order());
        Assert.All(look.Conversations, c => Assert.Equal((ConversationState.ProcessGone, 0), (c.State, c.Earlier.Count)));
    }

    [Theory]
    [InlineData("transcripts/resume/bad.jsonl", "{half")]
    [InlineData("transcripts/something-new/x.jsonl", "{}")]
    [InlineData("restart-record.json", "{half")]
    [InlineData("shutdown-ledger.json", "[]")]
    [InlineData("posts.db", "no database at all, but long enough to be looked at as one by its header")]
    [InlineData("desktops.db", "no database at all, but long enough to be looked at as one by its header")]
    public void WhatCantBeRead_MakesTheListIncomplete_AndTheRestIsStillThere(string file, string content)
    {
        var id = NewId();
        Resumable("t", id);
        Directory.CreateDirectory(OtherData);
        var path = Path.Combine(OtherData, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        var look = Look();
        Assert.False(look.Complete);
        Assert.Equal(id, Assert.Single(look.Conversations).Id);
        Assert.Empty(look.Problems.Where(p => p.Contains(_dir.File(""), StringComparison.Ordinal)));
    }

    [Fact]
    public void AServerThatDoesNotKnowItsTerminals_OrCantSave_SaysSo()
    {
        _settled = false;
        Assert.False(Look().Complete);
        (_settled, _saves) = (true, false);
        Assert.False(Look().Complete);
    }

    [Fact]
    public void AnotherInstance_IsReadToo_AndAConversationThatWentOnThereKeepsItsEarlierIds()
    {
        var (older, newer) = (NewId(), NewId());
        Take("t", older);
        Take("t", newer);
        _taken.Remove("t");
        Record(OtherData, "resume", "o", new { argv = new[] { "claude", "--resume", newer }, cwd = "/work/app" });
        Assert.Equal(("o", newer, "second"), (Only().Process, Only().Id, Only().Instance));
        Assert.Equal([older], Only().Earlier);
    }

    [Fact]
    public void PanelsOfOtherComputers_AreNamedAsUnseen_WithoutTheAddressesUser()
    {
        Tile("far", "away", "ssh", "ssh://dev:hunter2@100.64.0.9:2222/home/dev");
        Tile("page", uri: "https://example.com", type: "browser");
        _desktops.UpsertDesktopAttachment(new DesktopAttachment { AttachmentId = "inline", DesktopId = "away", OwnerProcessId = "tile-far", Command = "claude" });
        // Reached by an address of this computer, but this server has its record.
        Resumable("mine", NewId());
        Tile("mine", kind: "workspace", uri: "workspace://dev@100.64.0.2");
        var look = Look();
        Assert.True(look.Complete);
        Assert.Equal(["far", "inline"], look.Unseen.Select(u => u.Process).Order());
        Assert.All(look.Unseen, u => Assert.Equal(("ssh://100.64.0.9:2222", new PanelDesktop("away", true)), (u.Host, u.Desktop)));
        Assert.Equal("mine", Assert.Single(look.Conversations).Process);

        // Two that run: no desktop here shows the one.
        _live.AddRange([new("far", null, null, null, "basebox"), new("alone", null, null, null, "basebox")]);
        look = Look();
        Assert.Equal(["alone", "far", "inline"], look.Unseen.Select(u => u.Process).Order());
        Assert.Equal(("basebox", null), (look.Unseen.Single(u => u.Process == "alone").Host, look.Unseen.Single(u => u.Process == "alone").Desktop));
        Assert.Equal("mine", Assert.Single(look.Conversations).Process);
    }

    [Fact]
    public void PastConversations_AreForgottenOnlyWhenOldAndLeadingNowhere()
    {
        string[] kept = [NewId(), NewId()];
        foreach (var id in kept) Take("t", id);
        Resumable("t", kept[1]);
        Take("closed", NewId());
        _taken.Remove("closed");
        var look = Look();
        Assert.Equal("closed", Assert.Single(look.Forgotten).Process);
        _taken.ForgetPast(look.Forgotten, DateTime.UtcNow.AddDays(-30));
        Assert.Single(Look().Forgotten);
        _taken.ForgetPast(look.Forgotten, DateTime.UtcNow.AddDays(1));
        Assert.Empty(Look().Forgotten);
        Assert.Equal([kept[0]], Only().Earlier);
    }
}
