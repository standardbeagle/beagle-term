using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Unit tests for ConsoleProcess (history tracking, seq monotonicity, append-only).
/// </summary>
public class ConsoleProcessTests
{
    [Fact]
    public void HistoryEntry_Seq_IsMonotonicallyIncreasing()
    {
        var console = new ConsoleProcess("test-sm-1");

        console.AppendOutput("line 1");
        console.AppendOutput("line 2");
        console.AppendOutput("line 3");

        var history = console.GetHistory();
        Assert.Equal(3, history.Count);

        for (int i = 1; i < history.Count; i++)
        {
            Assert.True(history[i].Seq > history[i - 1].Seq,
                $"Seq {history[i].Seq} should be greater than {history[i - 1].Seq}");
        }
    }

    /// <summary>
    /// History was capped by COUNT only (10,000 entries): ten thousand 1 MB outputs is 10 GB in a
    /// daemon that lives for days. It now has a byte budget too — the oldest go first — while seqs
    /// stay monotonic (eviction never renumbers) and the evicted tail is reported, so a client
    /// filling gaps knows those seqs are gone rather than missing.
    /// </summary>
    [Fact]
    public void History_StaysWithinItsByteBudget_EvictingOldest_WithSeqsMonotonic()
    {
        const long budget = 64 * 1024;
        var console = new ConsoleProcess("test-sm-bytes", maxHistoryBytes: budget);
        var chunk = new string('o', 4 * 1024);

        for (var i = 0; i < 200; i++) console.AppendOutput($"{i}:{chunk}");

        var history = console.GetHistory();
        Assert.InRange(console.HistoryBytes, 1, budget);
        Assert.InRange(history.Count, 2, 199);
        Assert.Equal(history.Count, console.HistoryCount);
        Assert.StartsWith("199:", (string)history[^1].Data!);
        for (var i = 1; i < history.Count; i++) Assert.Equal(history[i - 1].Seq + 1, history[i].Seq);
        // Exactly the seqs before the oldest kept entry are the evicted ones.
        Assert.Equal(history[0].Seq - 1, console.EvictedThroughSeq);
        Assert.Equal(200, history[^1].Seq);
    }

    /// <summary>
    /// One entry larger than the per-entry cap is kept as its head plus an explicit marker — the
    /// same rule as the transcript store's line cap — never kept whole and never silently dropped.
    /// The next entry still gets the next seq.
    /// </summary>
    [Fact]
    public void History_ASingleHugeEntry_IsTruncatedWithAMarker()
    {
        var console = new ConsoleProcess("test-sm-huge");
        var huge = new string('h', ConsoleHistoryBudget.MaxEntryChars * 3);

        var kept = console.AppendOutput(huge, "x1")!;
        var after = console.AppendOutput("small", "x1")!;

        var text = Assert.IsType<string>(console.GetHistory()[0].Data);
        Assert.Equal(text, kept.Data);
        Assert.InRange(text.Length, ConsoleHistoryBudget.MaxEntryChars, ConsoleHistoryBudget.MaxEntryChars + 200);
        Assert.Contains("truncated in the session history", text, StringComparison.Ordinal);
        // Charged as what it holds: a UTF-16 string, two bytes a character.
        Assert.InRange(console.HistoryBytes, 2L * ConsoleHistoryBudget.MaxEntryChars, 2L * ConsoleHistoryBudget.MaxEntryChars + 4096);
        Assert.Equal(kept.Seq + 1, after.Seq);
    }

    /// <summary>
    /// The budget is in BYTES of managed memory. It was charged in characters, so a text timeline
    /// held twice its budget: 10,000-character outputs were charged 10,162 each and nine fitted in
    /// 100,000 "bytes" that were really ~180 KB. A string is 22 + 2n bytes (8-aligned) and the entry
    /// around it 176, so exactly four of them fit now — and the fifth evicts the oldest.
    /// </summary>
    [Fact]
    public void History_ByteBudget_ChargesUtf16AndTheEntry_SoEvictionTriggersAtTheHonestSize()
    {
        const long budget = 100_000;
        var console = new ConsoleProcess("test-sm-honest", maxHistoryBytes: budget);
        var text = new string('t', 10_000);
        const long perEntry = 20_024 + ConsoleHistoryBudget.EntryOverhead;
        Assert.Equal(perEntry, ConsoleHistoryBudget.StringBytes(text.Length) + ConsoleHistoryBudget.EntryOverhead);

        for (var i = 0; i < 4; i++) console.AppendOutput(text, "x1");
        Assert.Equal(4, console.HistoryCount);
        Assert.Equal(0, console.EvictedThroughSeq);
        Assert.Equal(4 * perEntry, console.HistoryBytes);

        console.AppendOutput(text, "x1");
        Assert.Equal(4, console.HistoryCount);
        Assert.Equal(1, console.EvictedThroughSeq);
        Assert.Equal(4 * perEntry, console.HistoryBytes);
        Assert.Equal(2, console.GetHistory()[0].Seq);
    }

    /// <summary>
    /// An object row is charged for its graph — the record, its property dictionary, boxed
    /// numbers, its own strings — not for the characters it would serialize to; strings every row
    /// shares (type name, property keys, column and action templates) are charged as references.
    /// </summary>
    [Fact]
    public void History_AnObjectRow_IsChargedForItsGraph_NotItsCharacters()
    {
        var row = new BeagleTerm.PowerShell.Types.ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = "System.IO.FileInfo",
            DisplayName = "notes.txt",
            Kind = BeagleTerm.PowerShell.Types.ObjectKind.FileInfo,
            Path = @"C:\work\notes.txt",
            Properties = new() { ["Name"] = "notes.txt", ["Length"] = 5L, ["IsReadOnly"] = false },
            ColumnValues = ["-a---", "2024-01-02 03:04", "5", "notes.txt"],
        };

        var (chars, bytes) = ConsoleHistoryBudget.Measure(row);

        long expected = 96 // the ObjectData
            + ConsoleHistoryBudget.StringBytes(row.Id.Length)
            + ConsoleHistoryBudget.StringBytes(row.DisplayName.Length)
            + ConsoleHistoryBudget.StringBytes(row.Path!.Length)
            + (80 + 48 + 28 * 3) // the property dictionary
            + ConsoleHistoryBudget.StringBytes("notes.txt".Length) + 24 + 24 // its values
            + 32 // empty Columns
            + (32 + 24 + 8 * 4) + row.ColumnValues.Sum(v => ConsoleHistoryBudget.StringBytes(v.Length)) // ColumnValues
            + 32; // empty Actions
        Assert.Equal(expected, bytes);
        Assert.Equal(ConsoleHistoryBudget.Estimate(row), chars); // the per-entry cap's measure is unchanged
    }

    /// <summary>
    /// The accounting change moves only WHEN an entry is evicted. A mixed timeline under the default
    /// budget comes back from the timeline exactly as appended — every kind, payload, execution id
    /// and seq — with nothing evicted, which is what <c>sm.getHistory</c> projects onto the wire.
    /// </summary>
    [Fact]
    public void History_AMixedTimeline_UnderTheDefaultBudget_IsReturnedExactlyAsAppended()
    {
        var console = new ConsoleProcess("test-sm-mixed");
        var row = new BeagleTerm.PowerShell.Types.ObjectData
        {
            Id = "row-1",
            TypeName = "System.Management.Automation.PSCustomObject",
            DisplayName = "@{Name=alpha; Count=3}",
            Kind = BeagleTerm.PowerShell.Types.ObjectKind.Generic,
            Properties = new() { ["Name"] = "alpha", ["Count"] = 3 },
        };
        var block = new BeagleTerm.PowerShell.Types.OutputBlock
        {
            Content = "block text",
            Stream = BeagleTerm.PowerShell.Types.OutputStream.Warning,
        };

        console.AppendCommand("Get-Thing", "x1");
        console.AppendOutput("plain line", "x1");
        console.AppendObject(row, "x1");
        console.AppendOutput(block, "x1");
        console.AppendError("an error", "x1");
        console.AppendComplete(0, "x1");
        console.AppendSystem("between executions");

        var history = console.GetHistory();
        Assert.Equal(0, console.EvictedThroughSeq);
        Assert.Equal(
            new[]
            {
                HistoryEntryKind.Command, HistoryEntryKind.Output, HistoryEntryKind.Object, HistoryEntryKind.Output,
                HistoryEntryKind.Error, HistoryEntryKind.Complete, HistoryEntryKind.System,
            },
            history.Select(e => e.Kind));
        Assert.Equal(Enumerable.Range(1, 7).Select(i => (long)i), history.Select(e => e.Seq));
        Assert.Equal(new string?[] { "x1", "x1", "x1", "x1", "x1", "x1", null }, history.Select(e => e.ExecutionId));
        Assert.Equal("Get-Thing", history[0].Data);
        Assert.Equal("plain line", history[1].Data);
        Assert.Same(row, history[2].Data);
        Assert.Same(block, history[3].Data);
        Assert.Equal("an error", history[4].Data);
        Assert.Equal(0, history[5].Data);
        Assert.Equal(
            history.Sum(e => ConsoleHistoryBudget.EntryBytes(e.Data)),
            console.HistoryBytes);
    }

    [Fact]
    public void ConsoleProcess_History_IsAppendOnly()
    {
        var console = new ConsoleProcess("test-sm-2");

        console.AppendOutput("first");
        var snapshot1 = console.GetHistory();
        Assert.Single(snapshot1);

        console.AppendError("second");
        var snapshot2 = console.GetHistory();
        Assert.Equal(2, snapshot2.Count);

        // First entry unchanged
        Assert.Equal(snapshot1[0].Id, snapshot2[0].Id);
        Assert.Equal(snapshot1[0].Seq, snapshot2[0].Seq);
    }

    [Fact]
    public void ExecutionBoundaries_CarryTheExecutionId_SoATranscriptCanBeRebuilt()
    {
        // The transcript-restore contract: a Command entry opens an execution, tagged entries
        // belong to it, a Complete entry closes it with the exit code. Without the tags the
        // history is a flat stream of output nobody can attribute to a command.
        var console = new ConsoleProcess("test-sm-exec");

        console.AppendCommand("Get-Process", "x1");
        console.AppendOutput("some output", "x1");
        console.AppendError("some error", "x1");
        console.AppendComplete(2, "x1");
        console.AppendSystem("job chatter outside any execution");

        var history = console.GetHistory();

        Assert.Equal(HistoryEntryKind.Command, history[0].Kind);
        Assert.Equal("Get-Process", history[0].Data);
        Assert.All(history.Take(4), e => Assert.Equal("x1", e.ExecutionId));

        Assert.Equal(HistoryEntryKind.Complete, history[3].Kind);
        Assert.Equal(2, history[3].Data);

        Assert.Null(history[4].ExecutionId);
    }

    [Fact]
    public void ConsoleProcess_Model_HasConsoleKindAndRunning()
    {
        var console = new ConsoleProcess("test-sm-3");

        Assert.Equal(ProcessKind.Console, console.Model.Kind);
        Assert.Equal(ProcessModelState.Running, console.Model.State);
    }

    [Fact]
    public void ConsoleProcess_AppendError_SetsErrorKind()
    {
        var console = new ConsoleProcess("test-sm-4");

        console.AppendError("something broke");

        var history = console.GetHistory();
        Assert.Single(history);
        Assert.Equal(HistoryEntryKind.Error, history[0].Kind);
    }

    [Fact]
    public void ConsoleProcess_AppendObject_SetsObjectKind()
    {
        var console = new ConsoleProcess("test-sm-5");

        console.AppendObject(new { name = "test" });

        var history = console.GetHistory();
        Assert.Single(history);
        Assert.Equal(HistoryEntryKind.Object, history[0].Kind);
    }

    [Fact]
    public void ConsoleProcess_AppendOutput_SetsOutputKind()
    {
        var console = new ConsoleProcess("test-sm-6");

        console.AppendOutput("hello");

        var history = console.GetHistory();
        Assert.Single(history);
        Assert.Equal(HistoryEntryKind.Output, history[0].Kind);
    }

    [Fact]
    public void ConsoleProcess_SeqStartsAtOne()
    {
        var console = new ConsoleProcess("test-sm-7");

        console.AppendOutput("first");

        Assert.Equal(1, console.GetHistory()[0].Seq);
    }

    // ── rows per execution ──────────────────────────────────────────────────────

    /// <summary>
    /// Every row of a command is its own entry, so a 10,000-file listing filled the timeline by
    /// itself: it evicted every earlier command and its own Command entry, and a reload, with no
    /// command to hang the rows on, dropped them all. One execution now keeps its first rows, the
    /// timeline says how many it refused, and what ran before it survives.
    /// </summary>
    [Fact]
    public void Rows_PastThePerExecutionCap_AreCountedNotKept_AndEarlierCommandsSurvive()
    {
        var console = new ConsoleProcess("test-sm-rows", maxRowsPerExecution: 3);
        console.AppendCommand("'before'", "x0");
        console.AppendOutput("before", "x0");
        console.AppendComplete(0, "x0");

        console.AppendCommand("ls", "x1");
        var kept = Enumerable.Range(0, 10).Select(i => console.AppendObject(new { i }, "x1")).ToList();
        console.AppendComplete(0, "x1");

        Assert.Equal(3, kept.Count(e => e is not null));
        Assert.All(kept.Skip(3), e => Assert.Null(e));

        var x1 = console.GetHistory().Where(e => e.ExecutionId == "x1").Select(e => e.Kind).ToList();
        Assert.Equal(new[]
        {
            HistoryEntryKind.Command,
            HistoryEntryKind.Object, HistoryEntryKind.Object, HistoryEntryKind.Object,
            HistoryEntryKind.Truncated, // the first refusal: a reload mid-command already knows
            HistoryEntryKind.Truncated, // the final count, just ahead of the Complete
            HistoryEntryKind.Complete,
        }, x1);
        var final = console.GetHistory().Last(e => e.Kind == HistoryEntryKind.Truncated);
        var data = Assert.IsType<Dictionary<string, object?>>(final.Data);
        Assert.Equal(3, data["kept"]);
        Assert.Equal(7L, data["dropped"]);

        Assert.Equal(3, console.GetHistory().Count(e => e.ExecutionId == "x0"));
        Assert.Equal(0, console.EvictedThroughSeq);
    }

    /// <summary>The allowance is per execution: the next command gets its own, and output outside one is not counted.</summary>
    [Fact]
    public void Rows_TheCapIsPerExecution()
    {
        var console = new ConsoleProcess("test-sm-rows-2", maxRowsPerExecution: 2);
        for (var i = 0; i < 5; i++) console.AppendOutput($"job {i}");
        console.AppendCommand("a", "x1");
        for (var i = 0; i < 5; i++) console.AppendOutput($"a{i}", "x1");
        console.AppendComplete(0, "x1");
        console.AppendCommand("b", "x2");
        for (var i = 0; i < 2; i++) console.AppendOutput($"b{i}", "x2");
        console.AppendComplete(0, "x2");

        var history = console.GetHistory();
        Assert.Equal(5, history.Count(e => e.ExecutionId is null));
        Assert.Equal(2, history.Count(e => e.ExecutionId == "x1" && e.Kind == HistoryEntryKind.Output));
        Assert.Equal(2, history.Count(e => e.ExecutionId == "x2" && e.Kind == HistoryEntryKind.Output));
        Assert.DoesNotContain(history, e => e.ExecutionId == "x2" && e.Kind == HistoryEntryKind.Truncated);
    }

    // ── clear ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The terminal's "clear" only emptied the view, and a reload rebuilds the view from this
    /// timeline — so what the user cleared came back. The cut is made here.
    /// </summary>
    [Fact]
    public async Task ClearHistory_DropsCompletedExecutionsAndLooseEntries()
    {
        var console = new ConsoleProcess("test-sm-clear-1");
        console.AppendCommand("Get-Process", "x1");
        console.AppendOutput("some output", "x1");
        console.AppendComplete(0, "x1");
        console.AppendSystem("job chatter outside any execution");
        console.AppendError("an error outside any execution");

        var (throughSeq, cleared) = await console.ClearHistoryAsync(_ => false);

        Assert.Equal(5, throughSeq);
        Assert.Equal(5, cleared);
        Assert.Empty(console.GetHistory());

        // Seqs keep counting: a client that cut at throughSeq must not see a reused seq.
        Assert.Equal(6, console.AppendOutput("after")!.Seq);
    }

    [Fact]
    public async Task ClearHistory_KeepsARunningExecutionWithItsOutput()
    {
        var console = new ConsoleProcess("test-sm-clear-2");
        console.AppendCommand("'done'", "x1");
        console.AppendComplete(0, "x1");
        console.AppendCommand("Start-Sleep 60", "x2");
        console.AppendOutput("still going", "x2");
        console.AppendSystem("loose");

        var (throughSeq, cleared) = await console.ClearHistoryAsync(id => id == "x2");

        Assert.Equal(5, throughSeq);
        Assert.Equal(3, cleared);
        var history = console.GetHistory();
        Assert.Equal(new[] { HistoryEntryKind.Command, HistoryEntryKind.Output }, history.Select(e => e.Kind));
        Assert.All(history, e => Assert.Equal("x2", e.ExecutionId));
        Assert.Equal(new long[] { 3, 4 }, history.Select(e => e.Seq));

        // It finishes as it would have, and the NEXT clear takes it.
        console.AppendComplete(0, "x2");
        await console.ClearHistoryAsync(id => id == "x2");
        Assert.Empty(console.GetHistory());
    }

    /// <summary>
    /// The Complete entry is written before the handler releases the execution. A clear landing
    /// in that window must go by the timeline, or a finished command survives its own clear.
    /// </summary>
    [Fact]
    public async Task ClearHistory_ACompleteEntryOutranksTheCallersBookkeeping()
    {
        var console = new ConsoleProcess("test-sm-clear-3");
        console.AppendCommand("'done'", "x1");
        console.AppendComplete(0, "x1");

        await console.ClearHistoryAsync(_ => true);

        Assert.Empty(console.GetHistory());
    }

    [Fact]
    public void ConsoleProcess_GetHistory_ReturnsCopy()
    {
        var console = new ConsoleProcess("test-sm-8");
        console.AppendOutput("item");

        var list1 = console.GetHistory();
        var list2 = console.GetHistory();

        Assert.NotSame(list1, list2);
    }
}

/// <summary>
/// Integration tests for sm.exec, sm.cancel, and console process via the RPC layer.
/// </summary>
[Trait("Category", "Integration")]
public class SmExecIntegrationTests : IClassFixture<InProcessServerClassFixture>
{
    private readonly ISessionBridge _bridge;

    public SmExecIntegrationTests(InProcessServerClassFixture fixture)
    {
        _bridge = fixture.Bridge;
    }

    /// <summary>
    /// Helper: execute sm.exec and wait for sm.complete, collecting notifications.
    /// </summary>
    private async Task<SmExecResult> SmExecAndWait(
        string command, string? sessionId = null, TimeSpan? timeout = null)
    {
        timeout ??= TestTimeouts.Hang;
        var result = new SmExecResult();
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            switch (e.Method)
            {
                case "sm.output":
                    result.Outputs.Add(p.Clone());
                    break;
                case "sm.object":
                    result.Objects.Add(p.Clone());
                    break;
                case "sm.error":
                    if (p.TryGetProperty("error", out var errEl))
                        result.Errors.Add(errEl.GetString() ?? errEl.GetRawText());
                    break;
                case "sm.complete":
                    completeTcs.TrySetResult(p.Clone());
                    break;
            }
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            var requestParams = sessionId != null
                ? (object)new { command, sessionId }
                : new { command };
            var response = await _bridge.SendRequestAsync("sm.exec", requestParams);
            Assert.False(response.IsError, $"sm.exec failed: {response.Error?.Message}");

            result.ExecResponse = response.Result;

            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(timeout.Value));
            Assert.True(completed == completeTcs.Task,
                $"Timed out waiting for sm.complete after {timeout.Value.TotalSeconds}s");

            result.Complete = await completeTcs.Task;
            return result;
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    [Fact]
    public async Task SessionManager_HasConsoleProcessOnCreation()
    {
        // Execute any command to create a session manager, then check process list
        var result = await SmExecAndWait("'init'");

        var sessionId = result.ExecResponse!.Value.GetProperty("sessionId").GetString()!;

        var listResponse = await _bridge.SendRequestAsync("sm.listProcesses",
            new { sessionId });
        Assert.False(listResponse.IsError, $"sm.listProcesses failed: {listResponse.Error?.Message}");

        var processes = listResponse.Result!.Value.GetProperty("processes");
        Assert.True(processes.GetArrayLength() >= 1, "Expected at least one process (console)");

        var consoleProc = processes.EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("kind").GetString() == "console");
        Assert.NotEqual(default, consoleProc);
        Assert.Equal("running", consoleProc.GetProperty("state").GetString());
    }

    [Fact]
    public async Task SmComplete_CarriesTheDaemonsOutcome_PassedAndAThrownErrorAsAVerdict()
    {
        var ok = await SmExecAndWait("'fine'");
        var passed = ok.Complete.GetProperty("outcome");
        Assert.Equal("passed", passed.GetProperty("outcome").GetString());
        Assert.False(passed.GetProperty("alerts").GetBoolean());

        // The user's own PowerShell error is the command's verdict: a finding, never the terminal's failure.
        var thrown = await SmExecAndWait("throw 'boom'");
        var verdict = thrown.Complete.GetProperty("outcome");
        Assert.Equal("failed-verdict", verdict.GetProperty("outcome").GetString());
        Assert.False(verdict.GetProperty("alerts").GetBoolean());
    }

    [Fact]
    public async Task SmExec_StreamsSmObjectNotifications()
    {
        var result = await SmExecAndWait("Get-Item /");

        Assert.NotEmpty(result.Objects);
    }

    [Fact]
    public async Task SmExec_AfterExec_ConsoleHistoryContainsEntries()
    {
        var result = await SmExecAndWait("'history-test'");
        var sessionId = result.ExecResponse!.Value.GetProperty("sessionId").GetString()!;

        var historyResponse = await _bridge.SendRequestAsync("sm.getHistory",
            new { sessionId });
        Assert.False(historyResponse.IsError, $"sm.getHistory failed: {historyResponse.Error?.Message}");

        var entries = historyResponse.Result!.Value.GetProperty("entries");
        Assert.True(entries.GetArrayLength() > 0, "Console history should contain entries after exec");
    }

    [Fact]
    public async Task SmClearHistory_EmptiesTheTimelineGetHistoryRebuildsFrom()
    {
        var result = await SmExecAndWait("'clear-me'");
        var sessionId = result.ExecResponse!.Value.GetProperty("sessionId").GetString()!;

        // Named: this caller's shell (a keyless manager is named by its id).
        var clear = await _bridge.SendRequestAsync("sm.clearHistory", new { sessionId, processIds = new[] { sessionId } });
        Assert.False(clear.IsError, $"sm.clearHistory failed: {clear.Error?.Message}");
        Assert.True(clear.Result!.Value.GetProperty("throughSeq").GetInt64() > 0);
        Assert.True(clear.Result!.Value.GetProperty("cleared").GetInt32() > 0);

        var history = await _bridge.SendRequestAsync("sm.getHistory", new { sessionId });
        Assert.Equal(0, history.Result!.Value.GetProperty("entries").GetArrayLength());

        // The session is otherwise untouched: it still runs commands and records them.
        await SmExecAndWait("'after-clear'", sessionId);
        history = await _bridge.SendRequestAsync("sm.getHistory", new { sessionId });
        var entries = history.Result!.Value.GetProperty("entries");
        Assert.Contains(entries.EnumerateArray(), e => e.GetRawText().Contains("after-clear"));
        Assert.DoesNotContain(entries.EnumerateArray(), e => e.GetRawText().Contains("clear-me"));
    }

    /// <summary>
    /// A shared manager's timeline belongs to its shell. A tmux pane rides its leader's manager, so a
    /// caller that shows only processes in it (and names only those) must not wipe the leader tab's
    /// history: refused, with a reason, and nothing cleared.
    /// </summary>
    [Fact]
    public async Task SmClearHistory_ThatDoesNotNameTheShell_IsRefusedAndClearsNothing()
    {
        var result = await SmExecAndWait("'keep-me-shared'");
        var sessionId = result.ExecResponse!.Value.GetProperty("sessionId").GetString()!;

        foreach (var request in new object[]
                 {
                     new { sessionId },                                         // names nothing
                     new { sessionId, processIds = new[] { "some-pane-process" } }, // names only a pane
                 })
        {
            var clear = await _bridge.SendRequestAsync("sm.clearHistory", request);
            Assert.True(clear.IsError, "a clear that did not name the shell was applied");
            Assert.Equal("shell-not-named", clear.Error!.Data!.Value.GetProperty("reason").GetString());
        }

        var history = await _bridge.SendRequestAsync("sm.getHistory", new { sessionId });
        Assert.Contains(history.Result!.Value.GetProperty("entries").EnumerateArray(),
            e => e.GetRawText().Contains("keep-me-shared"));
    }

    [Fact]
    public async Task SmClearHistory_UnknownSession_IsAnError()
    {
        var clear = await _bridge.SendRequestAsync("sm.clearHistory", new { sessionId = "no-such-manager" });

        Assert.True(clear.IsError);
        Assert.Equal("Session manager not found", clear.Error!.Message);
    }

    [Fact]
    public async Task SmExec_WriteError_AppendsErrorEntryToHistory()
    {
        var result = await SmExecAndWait("Write-Error 'fail'");
        Assert.NotEmpty(result.Errors);

        var sessionId = result.ExecResponse!.Value.GetProperty("sessionId").GetString()!;

        var historyResponse = await _bridge.SendRequestAsync("sm.getHistory",
            new { sessionId });
        var entries = historyResponse.Result!.Value.GetProperty("entries");

        var hasError = entries.EnumerateArray()
            .Any(e => e.GetProperty("kind").GetString() == "error");
        Assert.True(hasError, "Console history should contain an error entry");
    }

    [Fact]
    public async Task SmComplete_IncludesExecutionIdExitCodeCwd()
    {
        var result = await SmExecAndWait("'complete-test'");

        Assert.True(result.Complete.TryGetProperty("executionId", out var execId),
            "sm.complete missing executionId");
        Assert.False(string.IsNullOrEmpty(execId.GetString()));

        Assert.True(result.Complete.TryGetProperty("exitCode", out var exitCode),
            "sm.complete missing exitCode");
        Assert.Equal(0, exitCode.GetInt32());

        Assert.True(result.Complete.TryGetProperty("cwd", out var cwd),
            "sm.complete missing cwd");
        Assert.False(string.IsNullOrEmpty(cwd.GetString()));
    }

    [Fact]
    public async Task SmCancel_StopsRunningPipeline()
    {
        var completeTcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "sm.complete" && e.Params is { } p)
                completeTcs.TrySetResult(p.Clone());
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            // Start a long-running command
            var response = await _bridge.SendRequestAsync("sm.exec",
                new { command = "Start-Sleep -Seconds 60" });
            Assert.False(response.IsError);

            var executionId = response.Result!.Value.GetProperty("executionId").GetString()!;
            var sessionId = response.Result!.Value.GetProperty("sessionId").GetString()!;

            // Give it a moment to start
            await Task.Delay(500);

            // Cancel it
            var cancelResponse = await _bridge.SendRequestAsync("sm.cancel",
                new { sessionId, executionId });
            Assert.False(cancelResponse.IsError, $"sm.cancel failed: {cancelResponse.Error?.Message}");

            // Should receive sm.complete with non-zero exit code
            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(TestTimeouts.Hang));
            Assert.True(completed == completeTcs.Task, "Timed out waiting for sm.complete after cancel");

            var complete = await completeTcs.Task;
            Assert.True(complete.TryGetProperty("exitCode", out var exitCode));
            Assert.NotEqual(0, exitCode.GetInt32());
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    [Fact]
    public async Task SmExec_HistoryEntriesHaveMonotonicSeqNumbers()
    {
        var result = await SmExecAndWait("1..3 | ForEach-Object { $_ }");
        var sessionId = result.ExecResponse!.Value.GetProperty("sessionId").GetString()!;

        var historyResponse = await _bridge.SendRequestAsync("sm.getHistory",
            new { sessionId });
        var entries = historyResponse.Result!.Value.GetProperty("entries")
            .EnumerateArray().ToList();

        Assert.True(entries.Count >= 2, $"Expected multiple history entries, got {entries.Count}");

        for (int i = 1; i < entries.Count; i++)
        {
            var prevSeq = entries[i - 1].GetProperty("seq").GetInt64();
            var currSeq = entries[i].GetProperty("seq").GetInt64();
            Assert.True(currSeq > prevSeq,
                $"Seq numbers not monotonic: {currSeq} should be > {prevSeq}");
        }
    }

    [Fact]
    public async Task SmExec_TwoSequentialCommands_AppendToSameHistory()
    {
        // First command
        var result1 = await SmExecAndWait("'first-cmd'");
        var sessionId = result1.ExecResponse!.Value.GetProperty("sessionId").GetString()!;

        var history1 = await _bridge.SendRequestAsync("sm.getHistory",
            new { sessionId });
        var count1 = history1.Result!.Value.GetProperty("entries").GetArrayLength();

        // Second command on same session
        var result2 = await SmExecAndWait("'second-cmd'", sessionId: sessionId);

        var history2 = await _bridge.SendRequestAsync("sm.getHistory",
            new { sessionId });
        var count2 = history2.Result!.Value.GetProperty("entries").GetArrayLength();

        Assert.True(count2 > count1,
            $"History should grow: had {count1} entries, now {count2}");
    }

    private sealed class SmExecResult
    {
        public JsonElement? ExecResponse { get; set; }
        public JsonElement Complete { get; set; }
        public List<JsonElement> Outputs { get; } = new();
        public List<JsonElement> Objects { get; } = new();
        public List<string> Errors { get; } = new();
    }
}
