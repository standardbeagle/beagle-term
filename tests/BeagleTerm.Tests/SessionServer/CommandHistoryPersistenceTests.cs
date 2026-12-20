using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Command history persistence for the daemon execution path.
///
/// ArrowUp recall reads the PSReadLine history file (via <c>ps.getHistory</c> →
/// <c>PowerShellHost.ReadHistoryFile</c>), but only the LEGACY GUI-side
/// <c>BeagleTerm.PowerShell.SessionManager</c> ever called
/// <see cref="PowerShellHost.AppendToHistoryFile"/>. Commands now execute through
/// <c>sm.exec</c> → <c>SessionManagerInstance.ExecuteAsync</c> in the daemon, which never
/// appended — so nothing a user typed in the app was ever recallable. The E2E spec
/// "ArrowUp recalls previous command" (session-lifecycle.spec.ts) fails on exactly this.
///
/// Appending server-side is also the architecturally correct half: under the tmux model the
/// daemon owns session state, so a remote session's history lands on the REMOTE host's history
/// file rather than the GUI machine's.
/// </summary>
[Trait("Category", "Integration")]
// Not IntegrationServer: this class builds its own in-process server and never used the shared
// fixture, and that collection runs in parallel with everything else. BEAGLE_HISTORY_FILE is read
// by every PowerShellHost in the process, so overriding it here must not overlap any other test.
[Collection("ProcessEnvironment")]
public class CommandHistoryPersistenceTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private string _historyFile = null!;
    private string? _priorOverride;

    public async Task InitializeAsync()
    {
        // Redirect the history file so the test never appends to the developer's real
        // PSReadLine history (the reason ExecuteAsync_AddsToHistory is a known local failure).
        _historyFile = Path.Combine(Path.GetTempPath(), $"beagle-hist-{Guid.NewGuid():N}.txt");
        _priorOverride = Environment.GetEnvironmentVariable(PowerShellHost.HistoryFileOverrideEnvVar);
        Environment.SetEnvironmentVariable(PowerShellHost.HistoryFileOverrideEnvVar, _historyFile);

        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable(PowerShellHost.HistoryFileOverrideEnvVar, _priorOverride);
        await _server.DisposeAsync();
        try { File.Delete(_historyFile); } catch { }
    }

    [Fact]
    public async Task SmExec_AppendsCommandToHistoryFile_SoArrowUpCanRecallIt()
    {
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
        Assert.False(connect.IsError, $"sm.connect failed: {connect.Error?.Message}");
        var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        const string command = "Write-Output 'history-persistence-probe'";
        var exec = await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command, bashMode = false });
        Assert.False(exec.IsError, $"sm.exec failed: {exec.Error?.Message}");

        // The append happens after execution completes; poll rather than sleep.
        await WaitUntilAsync(() => ReadHistory().Contains(command), TestTimeouts.Hang);

        Assert.Contains(command, ReadHistory());
    }

    [Fact]
    public async Task SmExec_DoesNotRecordBlankCommands()
    {
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
        Assert.False(connect.IsError);
        var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        const string real = "Write-Output 'blank-guard-probe'";
        await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command = "   ", bashMode = false });
        await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command = real, bashMode = false });

        await WaitUntilAsync(() => ReadHistory().Contains(real), TestTimeouts.Hang);

        var lines = ReadHistoryLines();
        Assert.DoesNotContain(lines, l => string.IsNullOrWhiteSpace(l));
    }

    [Fact]
    public async Task BashMode_BangBang_RunsThePreviousLine_ReportsIt_AndRecordsWhatRan()
    {
        var smId = await ConnectAsync();
        await ExecAsync(smId, "echo bang-probe-one", bashMode: true);

        var exec = await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command = "!!", bashMode = true });
        Assert.False(exec.IsError, $"sm.exec failed: {exec.Error?.Message}");
        Assert.Equal("echo bang-probe-one", exec.Result!.Value.GetProperty("expandedCommand").GetString());

        // The file holds the line as typed or expanded, never the reference and never the transpiled PowerShell.
        await WaitUntilAsync(() => ReadHistoryLines().Count(l => l == "echo bang-probe-one") == 2, TestTimeouts.Hang);
        Assert.DoesNotContain("!!", ReadHistoryLines());
        Assert.DoesNotContain(ReadHistoryLines(), l => l.Contains("Invoke-Bash", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BashMode_BangReferenceToNothing_RunsNothing_WithBashsMessage()
    {
        var smId = await ConnectAsync();
        var exec = await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command = "!no-such-command-xyz", bashMode = true });
        Assert.True(exec.IsError);
        Assert.Equal("bash: !no-such-command-xyz: event not found", exec.Error!.Message);
    }

    [Fact]
    public async Task PowerShellMode_LeavesBangsAlone()
    {
        var smId = await ConnectAsync();
        await ExecAsync(smId, "Write-Output 'ps-probe'", bashMode: false);
        var exec = await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command = "Write-Output '!!'", bashMode = false });
        Assert.False(exec.IsError);
        // Nothing was expanded: the reply names no expanded line (the wire omits a null).
        Assert.False(exec.Result!.Value.TryGetProperty("expandedCommand", out var expandedEl)
            && expandedEl.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task HistorySearch_FindsBySessionHistory_PrefixAndReverse()
    {
        var smId = await ConnectAsync();
        await ExecAsync(smId, "echo search-alpha", bashMode: true);
        await ExecAsync(smId, "echo search-beta", bashMode: true);

        var prefix = await _bridge.SendRequestAsync("sm.historySearch",
            new { sessionId = smId, mode = "prefix", query = "echo search-", shown = "echo search-" });
        Assert.False(prefix.IsError, prefix.Error?.Message);
        var first = prefix.Result!.Value.GetProperty("match");
        Assert.Equal("echo search-beta", first.GetProperty("command").GetString());

        var older = await _bridge.SendRequestAsync("sm.historySearch",
            new { sessionId = smId, mode = "prefix", query = "echo search-", from = first.GetProperty("index").GetInt32(), shown = "echo search-beta" });
        Assert.Equal("echo search-alpha", older.Result!.Value.GetProperty("match").GetProperty("command").GetString());

        var reverse = await _bridge.SendRequestAsync("sm.historySearch",
            new { sessionId = smId, mode = "reverse", query = "alph" });
        var match = reverse.Result!.Value.GetProperty("match");
        Assert.Equal("echo search-alpha", match.GetProperty("command").GetString());
        Assert.Equal(12, match.GetProperty("matchStart").GetInt32());
    }

    [Fact]
    public async Task BashMode_HistoryBuiltin_ListsTheSessionsHistory()
    {
        var smId = await ConnectAsync();
        await ExecAsync(smId, "echo listed-probe", bashMode: true);

        // Frames by execution id: one may be read before the reply naming its id is.
        var frames = new System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<string>>();
        var completed = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p || !p.TryGetProperty("executionId", out var idEl) || idEl.GetString() is not { } id) return;
            frames.GetOrAdd(id, _ => new()).Enqueue(p.GetRawText());
            if (e.Method == "sm.complete") completed[id] = true;
        }
        _bridge.NotificationReceived += OnNotification;
        string executionId;
        try
        {
            var exec = await _bridge.SendRequestAsync("sm.exec",
                new { sessionManagerId = smId, sessionId = smId, command = "history 3", bashMode = true });
            Assert.False(exec.IsError, exec.Error?.Message);
            executionId = exec.Result!.Value.GetProperty("executionId").GetString()!;
            await WaitUntilAsync(() => completed.ContainsKey(executionId), TestTimeouts.Hang);
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
        var text = string.Join("\n", frames.TryGetValue(executionId, out var q) ? q : []);
        Assert.Contains("echo listed-probe", text);
        Assert.Contains("history 3", text);
    }

    // ---- helpers -----------------------------------------------------------

    private async Task<string> ConnectAsync()
    {
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local" });
        Assert.False(connect.IsError, $"sm.connect failed: {connect.Error?.Message}");
        return connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
    }

    /// <summary>Runs a command and waits for it to land in the history file (so it has run before the next one).</summary>
    private async Task ExecAsync(string smId, string command, bool bashMode)
    {
        var exec = await _bridge.SendRequestAsync("sm.exec",
            new { sessionManagerId = smId, sessionId = smId, command, bashMode });
        Assert.False(exec.IsError, $"sm.exec failed: {exec.Error?.Message}");
        await WaitUntilAsync(() => ReadHistoryLines().Contains(command), TestTimeouts.Hang);
    }

    // Read as the app's own reader does (HistoryFileReader): sharing write and delete. The daemon
    // appends with File.AppendAllText while the test polls, and on Windows File.ReadAllText (FileShare.Read)
    // cannot open a file another handle holds for writing — the poll threw a sharing violation the moment
    // it landed on the append, and an append that landed on the poll's handle was lost instead.
    private string ReadHistory()
    {
        if (!File.Exists(_historyFile)) return "";
        using var fs = new FileStream(_historyFile, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        return reader.ReadToEnd();
    }

    // Line by line as File.ReadAllLines splits: a final newline does not make a trailing empty line.
    private List<string> ReadHistoryLines()
    {
        var lines = new List<string>();
        using var reader = new StringReader(ReadHistory());
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail($"condition not met within {timeout}");
    }
}
