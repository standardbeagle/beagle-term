using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Integration;
using Xunit;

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
        Assert.Equal(6, console.AppendOutput("after").Seq);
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
        timeout ??= TimeSpan.FromSeconds(15);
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

        var clear = await _bridge.SendRequestAsync("sm.clearHistory", new { sessionId });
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
            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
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
