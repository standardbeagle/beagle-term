using System.Text.Json;
using BeagleTerm.Agents;
using BeagleTerm.Agents.Turns;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// The turn work fold (design §4.6, D16/D17): the daemon's reduction of one agent turn, and the ACP
/// mapper onto it. Pure logic, so it lives in a gate-run namespace — never under <c>.Acp.</c>.
/// </summary>
public sealed class ChatTurnFoldTests
{
    private static ChatTurnFold NewFold(FakeTimeProvider? time = null) => new(1, time ?? new FakeTimeProvider());

    [Fact]
    public void Counts_AreTyped_AndFilesAreDistinct()
    {
        var f = NewFold();
        f.ToolStarted("e1", "edit", "a.ts", "/w/a.ts", "completed");
        f.ToolStarted("e2", "edit", "a.ts again", "/w/a.ts", "completed");
        f.ToolStarted("e3", "edit", "b.ts", "/w/b.ts", "completed");
        f.ToolStarted("r1", "read", "c.ts", "/w/c.ts", "completed");
        f.ToolStarted("x1", "execute", "npm test", null, "completed");
        f.ToolStarted("x2", "execute", "npm run lint", null, "failed");
        f.ToolStarted("s1", "search", "grep foo", null, "completed");
        f.ToolStarted("o1", "something-new", "mystery", null, "completed");

        var c = f.Snapshot().Counts;
        Assert.Equal(8, c.Tools);
        Assert.Equal(2, c.Edits);
        Assert.Equal(1, c.Reads);
        Assert.Equal(2, c.Commands);
        Assert.Equal(1, c.CommandsFailed);
        Assert.Equal(1, c.Searches);
        Assert.Equal(1, c.Other);
        Assert.Equal(1, c.Failed);
    }

    [Fact]
    public void AFailedCall_IsNeverFolded_EvenAfterTheTurnEnds()
    {
        var f = NewFold();
        f.ToolStarted("ok", "read", "a", null, "completed");
        f.ToolStarted("bad", "execute", "make", null, "in_progress");
        f.ToolUpdated("bad", "failed");
        f.End(ChatTurnStates.Completed);

        var rows = f.Snapshot().Rows.ToDictionary(r => r.Id);
        Assert.True(rows["ok"].Folded);
        Assert.False(rows["bad"].Folded);
        Assert.Equal("failed", rows["bad"].Status);
    }

    [Fact]
    public void APermissionPrompt_AndAnAgentQuestion_AreNeverFolded()
    {
        var f = NewFold();
        f.ToolStarted("w", "edit", "write", "/w/x", "completed");
        f.ToolStarted("p", "edit", "write y", "/w/y", "pending");
        Assert.True(f.AwaitUser("p"));
        f.ToolStarted("q", "question", "Which branch?", null, "completed");

        var rows = f.Snapshot().Rows.ToDictionary(r => r.Id);
        Assert.True(rows["w"].Folded);
        Assert.False(rows["p"].Folded);
        Assert.True(rows["p"].AwaitingUser);
        Assert.False(rows["q"].Folded);

        // Answered: the call moves on, and once it has finished it folds like any other.
        Assert.True(f.UserAnswered());
        f.ToolUpdated("p", "completed");
        Assert.True(f.Snapshot().Rows.Single(r => r.Id == "p").Folded);
    }

    [Fact]
    public void ThePromptOfACallNeverAnnounced_BlocksTheTurn_NotARow()
    {
        var f = NewFold();
        f.ToolStarted("a", "read", "a", null, "completed");
        Assert.True(f.AwaitUser("unknown"));
        Assert.True(f.Snapshot().AwaitingUser);
        f.UserAnswered();
        Assert.False(f.Snapshot().AwaitingUser);
    }

    [Fact]
    public void TheRunningCall_IsShownWhileTheTurnRuns_AndIsTheLatest()
    {
        var f = NewFold();
        f.ToolStarted("a", "read", "a.ts", null, "completed");
        f.ToolStarted("b", "execute", "npm test", null, "in_progress");

        var s = f.Snapshot();
        Assert.False(s.Rows.Single(r => r.Id == "b").Folded);
        Assert.Equal("b", s.Latest!.Id);
        Assert.Equal("in_progress", s.Latest.Status);
        Assert.Equal(ChatTurnStates.Running, s.State);
        Assert.False(s.Final);
    }

    [Fact]
    public void AtTheEnd_AnOpenCallIsInterrupted_AndFolds()
    {
        var time = new FakeTimeProvider();
        var f = NewFold(time);
        f.ToolStarted("b", "execute", "sleep", null, "in_progress");
        time.Advance(TimeSpan.FromSeconds(5));
        f.End(ChatTurnStates.Stopped);
        time.Advance(TimeSpan.FromSeconds(30));

        var row = f.Snapshot().Rows.Single();
        Assert.Equal("interrupted", row.Status);
        Assert.True(row.Folded);
        Assert.Equal(5000, row.Ms); // the clock stopped at the end
    }

    [Fact]
    public void ATextOnlyTurn_HasNoFold()
    {
        var f = NewFold();
        f.Text("Just an answer.");
        f.End(ChatTurnStates.Completed);
        var s = f.Snapshot();
        Assert.False(s.HasFold);
        Assert.Empty(s.Rows);
        Assert.False(s.Segments.Single().Folded);
    }

    [Fact]
    public void ShortInterimNarration_FoldsWithTheWork_LongInterimProseStaysInFront()
    {
        var f = NewFold();
        var narration = f.Text("Let me run the tests.");
        f.ToolStarted("t", "execute", "npm test", null, "completed");
        var finding = f.Text(new string('x', ChatTurnFold.NarrationChars) + " — the cache is the culprit.");
        f.ToolStarted("e", "edit", "fix", "/w/cache.ts", "completed");
        var answer = f.Text("Done.");
        f.End(ChatTurnStates.Completed);

        var segs = f.Snapshot().Segments.ToDictionary(s => s.Key);
        Assert.True(segs[narration!].Folded);
        Assert.False(segs[finding!].Folded);
        Assert.False(segs[answer!].Folded); // the answer: no call after it
    }

    [Fact]
    public void AnInterimQuestion_StaysInFront()
    {
        var f = NewFold();
        var q = f.Text("Should I also update the docs?  ");
        f.ToolStarted("t", "read", "README", null, "completed");
        Assert.False(f.Snapshot().Segments.Single(s => s.Key == q).Folded);
    }

    [Fact]
    public void TheAnchor_IsTheFirstFoldedThing()
    {
        var f = NewFold();
        f.Text(new string('y', 400)); // long: stays in front
        f.ToolStarted("t", "read", "a", null, "completed");
        f.Text("ok");
        var s = f.Snapshot();
        // The fold line goes after the long prose and before anything after the first call.
        Assert.Equal(1, s.AnchorSegment);
        Assert.Equal(1, s.Rows.Single().AfterSeg);
    }

    [Fact]
    public void AStoppedTurn_HasAFold_EvenWithoutCalls_AndSaysHowLong()
    {
        var time = new FakeTimeProvider();
        var f = NewFold(time);
        f.Text("Thinking about it");
        time.Advance(TimeSpan.FromSeconds(130));
        f.End(ChatTurnStates.FromOutcome(AgentTurnOutcomes.Cancelled));

        var s = f.Snapshot();
        Assert.Equal(ChatTurnStates.Stopped, s.State);
        Assert.True(s.HasFold);
        Assert.Equal(130_000, s.ElapsedMs);
        Assert.True(s.Final);
    }

    [Fact]
    public void Outcomes_MapToEndStates()
    {
        Assert.Equal(ChatTurnStates.Completed, ChatTurnStates.FromOutcome(AgentTurnOutcomes.Done));
        Assert.Equal(ChatTurnStates.Completed, ChatTurnStates.FromOutcome(null));
        Assert.Equal(ChatTurnStates.Stopped, ChatTurnStates.FromOutcome(AgentTurnOutcomes.Cancelled));
        Assert.Equal(ChatTurnStates.Failed, ChatTurnStates.FromOutcome(AgentTurnOutcomes.Failed));
        Assert.Equal(ChatTurnStates.Failed, ChatTurnStates.FromOutcome(AgentTurnOutcomes.Exited));
    }

    [Fact]
    public void NothingChanges_AfterTheEnd()
    {
        var f = NewFold();
        f.ToolStarted("a", "read", "a", null, "completed");
        Assert.True(f.End(ChatTurnStates.Completed));
        Assert.False(f.End(ChatTurnStates.Failed));
        Assert.False(f.ToolStarted("b", "read", "b", null));
        Assert.Null(f.Text("late"));
        Assert.Single(f.Snapshot().Rows);
    }

    [Fact]
    public void Rows_AreCapped_ButCounted()
    {
        var f = NewFold();
        for (var i = 0; i < ChatTurnFold.MaxRows + 5; i++) f.ToolStarted("c" + i, "read", "f" + i, "/f" + i, "completed");
        var s = f.Snapshot();
        Assert.Equal(ChatTurnFold.MaxRows, s.Rows.Count);
        Assert.Equal(5, s.RowsOmitted);
        Assert.Equal(ChatTurnFold.MaxRows + 5, s.Counts.Reads);
    }

    /// <summary>
    /// A long turn lists only so many calls, and the ones it must keep in front come last in it: the running command
    /// with its terminal, the call waiting on the user, the failure. Listing the first calls left those out, and with
    /// them the terminal and its Stop.
    /// </summary>
    [Fact]
    public void ALongTurn_StillListsWhatMustStayInFront()
    {
        var f = NewFold();
        for (var i = 0; i < ChatTurnFold.MaxRows + 50; i++) f.ToolStarted("c" + i, "read", "f" + i, "/f" + i, "completed");
        f.ToolStarted("failed", "execute", "make", null, "failed");
        f.ToolStarted("left-running", "execute", "npm run dev", null, "completed", terminals: ["t-dev"]);
        f.ToolStarted("running", "execute", "npm test", null, "in_progress", terminals: ["t-test"]);
        f.ToolStarted("asks", "execute", "rm x", null);
        f.AwaitUser("asks");

        var s = f.Snapshot();
        Assert.Equal(ChatTurnFold.MaxRows, s.Rows.Count);
        Assert.Equal(54, s.RowsOmitted);
        Assert.Equal(["failed", "left-running", "running", "asks"], s.Rows.Select(r => r.Id).TakeLast(4));
        Assert.Equal(["failed", "running", "asks"], s.Rows.Where(r => !r.Folded).Select(r => r.Id));
        Assert.Equal("c0", s.Rows[0].Id);
        Assert.Equal(["t-dev"], s.Rows.Single(r => r.Id == "left-running").Terminals!);

        // The turn over, its command may run on: the row that shows it is still there.
        f.End(ChatTurnStates.Completed);
        Assert.Contains(f.Snapshot().Rows, r => r.Id == "left-running");
    }

    [Fact]
    public void Titles_AreBounded_ToOneLine()
    {
        var f = NewFold();
        f.ToolStarted("x", "execute", "echo a\nrm -rf /tmp/thing " + new string('z', 500), null);
        var title = f.Snapshot().Rows.Single().Title;
        Assert.DoesNotContain('\n', title);
        Assert.True(title.Length <= ChatTurnFold.MaxTitleChars);
    }

    [Fact]
    public void Wire_IsCamelCase_AndWhole()
    {
        var f = NewFold();
        f.ToolStarted("x", "execute", "ls", "/work", "completed");
        var json = JsonSerializer.Serialize(f.Snapshot().ToWire());
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("running", root.GetProperty("state").GetString());
        Assert.Equal(1, root.GetProperty("counts").GetProperty("commands").GetInt32());
        Assert.Equal("/work", root.GetProperty("rows")[0].GetProperty("path").GetString());
        Assert.True(root.GetProperty("hasFold").GetBoolean());
    }

    // ---- the ACP mapper ----------------------------------------------------------------------

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Acp_SparseUpdatesMergeById_TheRenameIsKept_AndTheTextSegmentsSplitAtCalls()
    {
        var f = NewFold();
        AcpTurnMapper.Apply(f, "agent_message_chunk", Json("""{"content":{"type":"text","text":"Checking."}}"""), out var seg0);
        Assert.True(AcpTurnMapper.Apply(f, "tool_call",
            Json("""{"toolCallId":"t1","title":"bash","kind":"execute","status":"pending","locations":[{"path":"/work"}]}"""), out _));
        Assert.Null(f.OpenSegmentKey);
        Assert.True(AcpTurnMapper.Apply(f, "tool_call_update",
            Json("""{"toolCallId":"t1","title":"ls","status":"in_progress","content":[{"type":"content","text":"a"}]}"""), out _));
        // Streamed output alone changes nothing the line shows.
        Assert.False(AcpTurnMapper.Apply(f, "tool_call_update",
            Json("""{"toolCallId":"t1","content":[{"type":"content","text":"b"}]}"""), out _));
        Assert.True(AcpTurnMapper.Apply(f, "tool_call_update", Json("""{"toolCallId":"t1","status":"completed"}"""), out _));
        AcpTurnMapper.Apply(f, "agent_message_chunk", Json("""{"content":{"type":"text","text":"All good."}}"""), out var seg1);

        var s = f.Snapshot();
        var row = Assert.Single(s.Rows);
        Assert.Equal("ls", row.Title);
        Assert.Equal("execute", row.Kind);
        Assert.Equal("/work", row.Path);
        Assert.Equal("completed", row.Status);
        Assert.Equal("1:0", seg0);
        Assert.Equal("1:1", seg1);
        Assert.Equal("1:1", f.OpenSegmentKey);
    }

    [Fact]
    public void Acp_ACallNamesItsTerminals_OnceEach_AndKeepsThem()
    {
        var f = NewFold();
        AcpTurnMapper.Apply(f, "tool_call", Json("""{"toolCallId":"t1","title":"run","kind":"execute","status":"in_progress"}"""), out _);
        Assert.DoesNotContain("terminals", (f.Snapshot().ToWire()["rows"] as IEnumerable<Dictionary<string, object?>>)!.Single().Keys);

        // A terminal is a change the window shows, unlike streamed output.
        Assert.True(AcpTurnMapper.Apply(f, "tool_call_update",
            Json("""{"toolCallId":"t1","content":[{"type":"terminal","terminalId":"p1"},{"type":"content","text":"x"}]}"""), out _));
        Assert.False(AcpTurnMapper.Apply(f, "tool_call_update",
            Json("""{"toolCallId":"t1","content":[{"type":"terminal","terminalId":"p1"}]}"""), out _));
        // A later update without it does not take it back: the call still ran it.
        AcpTurnMapper.Apply(f, "tool_call_update", Json("""{"toolCallId":"t1","status":"completed","content":[]}"""), out _);

        var row = (f.Snapshot().ToWire()["rows"] as IEnumerable<Dictionary<string, object?>>)!.Single();
        Assert.Equal(["p1"], (IEnumerable<string>)row["terminals"]!);
    }

    [Fact]
    public void Acp_APermissionRequestBlocksItsCall_AndMaterialisesOneNeverAnnounced()
    {
        var f = NewFold();
        Assert.True(AcpTurnMapper.ApplyPermission(f,
            """{"requestId":"r","options":[],"toolCall":{"toolCallId":"w1","title":"Write x","kind":"edit"}}"""));
        var row = Assert.Single(f.Snapshot().Rows);
        Assert.True(row.AwaitingUser);
        Assert.False(row.Folded);
        Assert.Equal("Write x", row.Title);

        Assert.True(AcpTurnMapper.ApplyPermission(f, """{"requestId":"r2","options":[],"toolCall":null}"""));
        Assert.True(f.Snapshot().AwaitingUser);
        Assert.False(AcpTurnMapper.ApplyPermission(f, "not json"));
    }
}

/// <summary>/claude's mapper: stream-json lines onto the same fold. Gate-run namespace.</summary>
public sealed class ClaudeTurnMapperTests
{
    private static ClaudeTurnMapper.Effect Feed(ChatTurnFold f, string line)
        => ClaudeTurnMapper.Apply(f, System.Text.Encoding.UTF8.GetBytes(line));

    [Fact]
    public void ToolUseAndToolResult_FoldIntoTypedCounts_AndAnErrorFails()
    {
        var f = new ChatTurnFold(1, new FakeTimeProvider());
        var text = Feed(f, """{"type":"assistant","message":{"id":"msg_1","content":[{"type":"text","text":"Let me look."}]},"parent_tool_use_id":null}""");
        Assert.Equal("msg_1", text.SegmentKey);
        Assert.True(Feed(f, """{"type":"assistant","message":{"id":"msg_1","content":[{"type":"tool_use","id":"tu1","name":"Read","input":{"file_path":"/w/a.ts"}}]}}""").Changed);
        Assert.True(Feed(f, """{"type":"assistant","message":{"id":"msg_2","content":[{"type":"tool_use","id":"tu2","name":"Bash","input":{"command":"npm test"}},{"type":"tool_use","id":"tu3","name":"Edit","input":{"file_path":"/w/b.ts"}}]}}""").Changed);
        Assert.True(Feed(f, """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tu1","content":"..."},{"type":"tool_result","tool_use_id":"tu2","is_error":true,"content":"1 failing"},{"type":"tool_result","tool_use_id":"tu3"}]}}""").Changed);
        var answer = Feed(f, """{"type":"assistant","message":{"id":"msg_3","content":[{"type":"text","text":"One test fails."}]}}""");
        Assert.True(Feed(f, """{"type":"result","subtype":"success","is_error":false}""").Result);
        f.End(ChatTurnStates.Completed);

        var s = f.Snapshot();
        Assert.Equal(1, s.Counts.Reads);
        Assert.Equal(1, s.Counts.Edits);
        Assert.Equal(1, s.Counts.Commands);
        Assert.Equal(1, s.Counts.CommandsFailed);
        var rows = s.Rows.ToDictionary(r => r.Id);
        Assert.Equal("npm test", rows["tu2"].Title);
        Assert.False(rows["tu2"].Folded);
        Assert.True(rows["tu1"].Folded);
        var segs = s.Segments.ToDictionary(x => x.Key);
        Assert.True(segs["msg_1"].Folded);
        Assert.False(segs[answer.SegmentKey!].Folded);
    }

    [Fact]
    public void AQuestion_IsNeverFolded_AndASubagentsCallsCountUnderTheirParent()
    {
        var f = new ChatTurnFold(1, new FakeTimeProvider());
        Feed(f, """{"type":"assistant","message":{"id":"m","content":[{"type":"tool_use","id":"task","name":"Task","input":{"description":"Survey the repo"}}]}}""");
        Feed(f, """{"type":"assistant","message":{"id":"sub","content":[{"type":"text","text":"sub prose"},{"type":"tool_use","id":"g","name":"Grep","input":{"pattern":"TODO"}}]},"parent_tool_use_id":"task"}""");
        Feed(f, """{"type":"assistant","message":{"id":"m2","content":[{"type":"tool_use","id":"q","name":"AskUserQuestion","input":{"questions":[{"question":"Which branch?"}]}}]}}""");

        var s = f.Snapshot();
        var rows = s.Rows.ToDictionary(r => r.Id);
        Assert.Equal("task", rows["g"].Parent);
        Assert.Equal(1, s.Counts.Searches);
        Assert.Equal("Which branch?", rows["q"].Title);
        Assert.False(rows["q"].Folded);
        Assert.Empty(s.Segments); // a subagent's prose is not the turn's
    }

    [Fact]
    public void AFinishedPlan_StaysInView_AndCountsAsNoWork()
    {
        var f = new ChatTurnFold(1, new FakeTimeProvider());
        Feed(f, """{"type":"assistant","message":{"id":"m","content":[{"type":"tool_use","id":"r","name":"Read","input":{"file_path":"/w/a.ts"}}]}}""");
        Feed(f, """{"type":"assistant","message":{"id":"m2","content":[{"type":"tool_use","id":"p","name":"ExitPlanMode","input":{"plan":"1. Do it"}}]}}""");
        Feed(f, """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"r"},{"type":"tool_result","tool_use_id":"p","content":"User has approved your plan."}]}}""");
        f.End(ChatTurnStates.Completed);

        var s = f.Snapshot();
        var rows = s.Rows.ToDictionary(r => r.Id);
        Assert.True(rows["r"].Folded);
        Assert.False(rows["p"].Folded);
        Assert.Equal(ChatToolKinds.Plan, rows["p"].Kind);
        Assert.Equal(0, s.Counts.Other);
    }

    [Fact]
    public void ThinkingAndNoise_ChangeNothing()
    {
        var f = new ChatTurnFold(1, new FakeTimeProvider());
        Assert.Equal(default, Feed(f, """{"type":"assistant","message":{"id":"m","content":[{"type":"thinking","thinking":"hmm"}]}}"""));
        Assert.Equal(default, Feed(f, """{"type":"system","subtype":"init"}"""));
        Assert.Equal(default, Feed(f, "not json at all"));
        Assert.Equal(default, Feed(f, """{"type":"assistant","message":{"id":"m","content":[{"type":"te"""));
        Assert.False(f.Snapshot().HasFold);
    }

    [Fact]
    public void ProseResumedInTheSameMessageAfterACall_IsASegmentOfItsOwn()
    {
        var f = new ChatTurnFold(1, new FakeTimeProvider());
        var a = Feed(f, """{"type":"assistant","message":{"id":"m","content":[{"type":"text","text":"before"},{"type":"tool_use","id":"t","name":"Read","input":{}},{"type":"text","text":"after"}]}}""");
        var keys = f.Snapshot().Segments.Select(s => s.Key).ToList();
        Assert.Equal(2, keys.Distinct().Count());
        Assert.Equal(keys[1], a.SegmentKey);
    }
}
