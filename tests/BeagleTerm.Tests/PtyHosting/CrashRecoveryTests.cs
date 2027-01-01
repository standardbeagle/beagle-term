using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// A session server that CRASHED leaves its terminals running in the PTY host, and the next one takes them over
/// (docs/design/live-upgrade.md §10.7): same process, same ids, same screen, output continuing. What it cannot take over
/// — no note this build can read — it ends, as every crash used to end everything.
/// The daemon's death is in-process here (<c>CrashForTestsAsync</c>: its socket and its host connection go, and it says
/// nothing); windows-crash-recovery.spec.ts kills the real one.
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed class CrashRecoveryTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("crash");
    private string _root => _temp.File("r");
    private PtyHostRouting.Options _options = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    private void UseHost(params string[] extra)
    {
        _options = PtyHostTests.NewOptions(_root, extra);
        PtyHostRouting.Configure(_options);
    }

    /// <summary>
    /// Closes what the host still holds, and checks that closing ended it: every terminal here is a shell running a loop
    /// under the job-control parent, and a close that ended only the parent left the shell looping on a deleted
    /// /dev/pts for good (one per terminal, six a run).
    /// </summary>
    public async Task DisposeAsync()
    {
        var programs = new List<int>();
        try
        {
            using var cts = new CancellationTokenSource(TestTimeouts.Hang);
            var c = _options is null ? null : await PtyHostClient.ConnectAsync(_options.PipeName, TimeSpan.FromMilliseconds(500), cts.Token);
            if (c is not null)
                await using (c)
                {
                    foreach (var s in await c.ListAsync(cts.Token))
                    {
                        if (JobControlParent.ProgramOf(s.Pid) is { } program) programs.Add(program);
                        c.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = s.Session });
                    }
                    await Task.Delay(200);
                }
        }
        catch (Exception) { /* the host is gone */ }
        await PtyHostRouting.ResetForTestsAsync();
        _temp.Dispose();

        var sw = Stopwatch.StartNew();
        while (programs.Any(Runs) && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(100);
        var left = programs.Where(Runs).ToList();
        Assert.True(left.Count == 0, $"closing the host's terminals left their programs running: {string.Join(", ", left)}");

        // What the host no longer lists is checked too: a host the test killed lists nothing, and what it ran is then
        // left with nobody to end it, past the end of the run.
        List<StartedProcess> stray;
        lock (_started) stray = _started.Where(p => p.Runs()).ToList();
        foreach (var p in stray) p.Kill();
        Assert.True(stray.Count == 0, $"the test left its terminals' processes running: {string.Join(", ", stray)}");
    }

    /// <summary>Every process each terminal of this test ran once its loop was going, known by pid and start time.</summary>
    private readonly List<StartedProcess> _started = [];

    /// <summary>
    /// <see cref="LiveUpgradeTests.StartTickingTerminalAsync"/>, noting every process of the terminal's session (the
    /// job-control parent, the shell, its loop's command) so <see cref="DisposeAsync"/> can tell that none outlived the test.
    /// </summary>
    private async Task<(string ProcessId, int Pid, string SessionManagerId)> StartTickingTerminalAsync(Daemon server)
    {
        var started = await LiveUpgradeTests.StartTickingTerminalAsync(server);
        var members = StartedProcess.InSession(started.Pid);
        lock (_started) _started.AddRange(members);
        return started;
    }

    /// <summary>
    /// A process a test started, by pid and start time (field 22 of <c>/proc/&lt;pid&gt;/stat</c>), so a reused pid is
    /// never taken for it. Linux only; elsewhere none are noted.
    /// </summary>
    private sealed record StartedProcess(int Pid, ulong Start, string Command)
    {
        /// <summary>The live members of session <paramref name="sid"/>: a terminal's program leads its own session.</summary>
        public static List<StartedProcess> InSession(int sid)
        {
            var members = new List<StartedProcess>();
            if (!OperatingSystem.IsLinux()) return members;
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
                if (int.TryParse(Path.GetFileName(dir), out var pid) && Read(pid) is { } s && s.Session == sid)
                    members.Add(new(pid, s.Start, s.Command));
            return members;
        }

        public bool Runs() => Read(Pid) is { } s && s.Start == Start;

        public void Kill()
        {
            try { if (Runs()) using (var p = Process.GetProcessById(Pid)) p.Kill(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        public override string ToString() => $"{Pid} ({Command})";

        /// <summary>Session, start time and name of a live (not zombie) process, or null.</summary>
        private static (int Session, ulong Start, string Command)? Read(int pid)
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var close = stat.LastIndexOf(')');
                var open = stat.IndexOf('(');
                var f = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // f[0] is field 3 (state): session is field 6, start time field 22.
                if (f.Length < 20 || f[0] is "Z" or "X") return null;
                return (int.Parse(f[3]), ulong.Parse(f[19]), stat[(open + 1)..close]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return null; }
        }
    }

    /// <summary>Whether <paramref name="pid"/> exists and is not a zombie.</summary>
    private static bool Runs(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 0 && fields[0] is not ("Z" or "X");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<int?> AttemptsOfAsync(string processId)
    {
        using var limit = new CancellationTokenSource(TestTimeouts.Hang);
        return (await ListedAsync(processId, limit.Token))?.Note.Attempts;
    }

    /// <summary>
    /// What the host lists for a terminal, found by the note its server left; null when it lists none. A host too busy to
    /// answer within the client's own few seconds is asked again: that says nothing about the terminal.
    /// </summary>
    internal static async Task<(HostSessionInfo Session, CrashNote Note)?> ListedAsync(string processId, CancellationToken limit)
    {
        while (true)
        {
            try
            {
                if (await PtyHostRouting.ExistingAsync(limit) is { } host)
                {
                    foreach (var s in await host.ListAsync(limit))
                        if (await host.ReadNoteAsync(s.Session, limit) is { } kept && CrashNote.Read(kept.Note) is { } note && note.Process!.Id == processId)
                            return (s, note);
                    return null;
                }
            }
            catch (TimeoutException) { }
            await Task.Delay(50, limit);
        }
    }

    private static async Task HostSaysItEndedAsync(string processId)
    {
        using var limit = new CancellationTokenSource(TestTimeouts.Hang);
        while (await ListedAsync(processId, limit.Token) is not { Session.Exited: true }) await Task.Delay(50, limit.Token);
    }

    private static void SkipUnlessShell() =>
        Skip.IfNot(OperatingSystem.IsWindows() || File.Exists("/bin/bash"), "needs bash (Linux) or Windows PowerShell");

    internal static async Task<Daemon> StartAsync(Daemon daemon)
    {
        daemon.CrashRecovery = true;
        daemon.TakesCrashLeftovers = true;
        await daemon.StartAsync();
        return daemon;
    }

    /// <summary>The server goes as a killed process does, and is then cleaned up in this process (which ends nothing: it holds nothing).</summary>
    internal static async Task CrashAsync(Daemon daemon)
    {
        await daemon.CrashForTestsAsync();
        daemon.KeepStateRootOnDisposeForTests = true;
        await daemon.DisposeAsync();
    }

    private static async Task AssertEndsAsync(int pid, string why)
    {
        var sw = Stopwatch.StartNew();
        while (LiveUpgradeTests.IsAlive(pid) && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(100);
        Assert.False(LiveUpgradeTests.IsAlive(pid), why);
    }

    [SkippableFact]
    public async Task ACrash_LeavesTheTerminalRunning_AndTheNextServerTakesItOver()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, pid, smId) = await StartTickingTerminalAsync(first);
            var token = ProcessTokens.TokenOf(processId);
            await first.WriteCrashNotesAsync();

            await CrashAsync(first);
            Assert.True(LiveUpgradeTests.IsAlive(pid), "the terminal outlived the server that crashed");

            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            Assert.True(LiveUpgradeTests.IsAlive(pid), "and the next server did not end it");
            Assert.Equal(processId, ProcessTokens.ProcessOf(token));
            Assert.Contains(Daemon.InstanceId, Daemon.PredecessorInstanceIds); // one process here: the same id on both sides

            await using var client = await DaemonWireClient.ConnectAsync(next);
            var list = LiveUpgradeTests.Result(await client.RequestAsync("process.list", new { sessionManagerId = smId }), "process.list");
            Assert.Contains(processId, list.GetRawText());
            var preview = LiveUpgradeTests.Result(await client.RequestAsync("process.preview", new { processIds = new[] { processId } }), "process.preview").GetRawText();
            Assert.True(preview.Contains(LiveUpgradeTests.Marker), $"the screen is the one it had: {preview}");

            var attach = await client.RequestAsync("process.attach", new { processId, cols = 80, rows = 24 });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach: {err}");
            var before = LiveUpgradeTests.MaxTick(await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => LiveUpgradeTests.MaxTick(s) >= 0, "a tick"));
            await LiveUpgradeTests.WaitForOutputAsync(client, processId, s => LiveUpgradeTests.MaxTick(s) > before + 3, "ticks continuing");
            await client.RequestAsync("process.kill", new { processId });
            await AssertEndsAsync(pid, "process.kill reaches the child through the host session it took over");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// A /claude chat in the middle of a turn. What it said before the note, between the note and the crash, with no server,
    /// and after: each line once, in the window and in the transcript, and the turn ends on the next server.
    /// </summary>
    [SkippableFact]
    public async Task ACrash_LeavesAChatRunning_AndTheNextServerContinuesTheConversation()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the fake agent is a bash script");
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            string smId, chatId;
            int pid;
            await using (var client = await DaemonWireClient.ConnectAsync(first))
            {
                (smId, chatId, pid) = await StartChatAsync(client, LiveUpgradeHostTests.PipesAgent);
                first.StopCrashNotesForTests();
                await NoteChatAsync(first, chatId);
                var noted = LiveUpgradeHostTests.LineNumbers(await LiveUpgradeTests.WaitForOutputAsync(client, chatId, _ => true, "the output so far")).Max();
                await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => LiveUpgradeHostTests.LineNumbers(s).Max() > noted + 5, "output the note does not cover");
                await first.FlushTranscriptsForTestsAsync();
            }

            await CrashAsync(first);
            Assert.True(LiveUpgradeTests.IsAlive(pid), "the chat outlived the server that crashed");
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            Assert.True(LiveUpgradeTests.IsAlive(pid), "and the next server did not end it");

            await using var window = await DaemonWireClient.ConnectAsync(next);
            Assert.Equal(1, (await LiveUpgradeHostTests.TurnStateAsync(window, smId, chatId)).GetProperty("turnOrdinal").GetInt64());
            var attach = await window.RequestAsync("process.attach", new { processId = chatId, cols = 80, rows = 24 });
            Assert.False(attach.TryGetProperty("error", out var err), $"process.attach: {err}");
            var before = LiveUpgradeHostTests.LineNumbers(await LiveUpgradeTests.WaitForOutputAsync(window, chatId, s => LiveUpgradeHostTests.LineNumbers(s).Count >= 10, "the conversation")).Max();
            await LiveUpgradeTests.WaitForOutputAsync(window, chatId, s => LiveUpgradeHostTests.LineNumbers(s).Max() > before + 5, "the turn going on");

            LiveUpgradeTests.Result(await window.RequestAsync("process.input", new { processId = chatId, data = Convert.ToBase64String("stop\n"u8.ToArray()) }), "process.input (stop)");
            var shown = await LiveUpgradeTests.WaitForOutputAsync(window, chatId, s => s.Contains("\"result\"", StringComparison.Ordinal), "the turn's end");
            AssertEachOnce(shown);
            await next.FlushTranscriptsForTestsAsync();
            AssertEachOnce(StreamOf(next.ReadAllTranscriptsForTests()));

            await window.RequestAsync("process.kill", new { processId = chatId });
            await AssertEndsAsync(pid, "process.kill reaches the chat it took over");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// The note is taken while Claude streams pieces of its text (<see cref="PassingLines"/>), which no transcript keeps, and the turn
    /// ends before the crash. The next server knows that it ended, and is not in doubt about it.
    /// </summary>
    [SkippableFact]
    public async Task ATurnThatEndedAfterANoteAmongPieces_HasEndedOnTheNextServer()
    {
        Skip.IfNot(CanRunChat, SkipChat);
        const string agent = """
            pieces() { while :; do echo '{"type":"stream_event","event":{"type":"ping"}}'; sleep 0.03; done; }
            while IFS= read -r line; do
              case "$line" in
                stop) kill $L 2>/dev/null; wait $L 2>/dev/null; echo '{"type":"result","subtype":"success","is_error":false}';;
                *) for i in 0 1 2 3 4; do echo "{\"type\":\"assistant\",\"n\":$i}"; done; pieces & L=$!;;
              esac
            done

            """;
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            string smId, chatId, ended;
            int pid;
            await using (var client = await DaemonWireClient.ConnectAsync(first))
            {
                (smId, chatId, pid) = await StartChatAsync(client, agent.ReplaceLineEndings("\n"));
                first.StopCrashNotesForTests();
                await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => s.Split("stream_event").Length > 5, "pieces of the text");
                await NoteChatAsync(first, chatId);
                await TellAsync(client, chatId, "stop");
                await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => s.Contains("\"result\"", StringComparison.Ordinal), "the turn's end");
                await first.FlushTranscriptsForTestsAsync();
                ended = (await LiveUpgradeHostTests.TurnStateAsync(client, smId, chatId)).GetRawText();
            }

            await CrashAsync(first);
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            await using var window = await DaemonWireClient.ConnectAsync(next);
            Assert.Equal(ended, (await LiveUpgradeHostTests.TurnStateAsync(window, smId, chatId)).GetRawText());
            Assert.DoesNotContain("stream_event", StreamOf(next.ReadAllTranscriptsForTests()));
            await window.RequestAsync("process.kill", new { processId = chatId });
            await AssertEndsAsync(pid, "process.kill reaches the chat it took over");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    private static void AssertEachOnce(string text)
    {
        var numbers = LiveUpgradeHostTests.LineNumbers(text);
        Assert.Equal(Enumerable.Range(0, numbers.Count), numbers);
    }

    // The chunks of the only pipes transcript there is: every other line in the folder is JSON.
    private static string StreamOf(string transcripts) => string.Concat(transcripts.Split('\n')
        .Where(l => l.Trim().Length > 0 && !l.StartsWith('{') && System.Buffers.Text.Base64.IsValid(l))
        .Select(l => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(l))));

    /// <summary>A /claude-like chat whose first turn is streaming numbered lines.</summary>
    private async Task<(string ManagerId, string ChatId, int Pid)> StartChatAsync(DaemonWireClient client, string agent, bool silent = false)
    {
        var smId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
            .GetProperty("sessionManagerId").GetString()!;
        var spawned = LiveUpgradeTests.Result(await client.RequestAsync("process.spawn", new
        {
            sessionManagerId = smId, command = "bash", args = new[] { "-c", agent }, usePty = false, cols = 80, rows = 24,
        }), "process.spawn (pipes)");
        var chatId = spawned.GetProperty("processId").GetString()!;
        var pid = spawned.GetProperty("pid").GetInt32();
        lock (_started) _started.AddRange(StartedProcess.InSession(pid));
        await TellAsync(client, chatId, "go", turnStart: true);
        if (!silent) await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => LiveUpgradeHostTests.LineNumbers(s).Count >= 5, "the chat's turn to stream");
        return (smId, chatId, pid);
    }

    private static async Task TellAsync(DaemonWireClient client, string chatId, string line, bool turnStart = false) =>
        LiveUpgradeTests.Result(await client.RequestAsync("process.input",
            new { processId = chatId, data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(line + "\n")), turnStart }), "process.input");

    /// <summary>The chat's note as of now. A pass writes none while the redactor holds the last bytes back: the next one does.</summary>
    private static async Task<CrashNote> NoteChatAsync(Daemon server, string chatId)
    {
        using var limit = new CancellationTokenSource(TestTimeouts.Hang);
        var last = (await ListedAsync(chatId, limit.Token))?.Note.Write();
        while (true)
        {
            await server.WriteCrashNotesAsync();
            if (await ListedAsync(chatId, limit.Token) is { } now && now.Note.Write() != last) return now.Note;
            await Task.Delay(20, limit.Token);
        }
    }

    private static async Task<DaemonWireClient> WatchChatAsync(Daemon server, string chatId)
    {
        var window = await DaemonWireClient.ConnectAsync(server);
        LiveUpgradeTests.Result(await window.RequestAsync("process.attach", new { processId = chatId, cols = 80, rows = 24 }), "process.attach");
        return window;
    }

    private const string SkipChat = "the fake agent is a bash script";
    private static bool CanRunChat => OperatingSystem.IsLinux() && File.Exists("/bin/bash");

    /// <summary>
    /// The chat prints a secret this server was lent. The next one, and the one after that, start without it: they read
    /// nothing of what the chat says until they are lent it again, and say so. It reaches neither the window nor the file.
    /// </summary>
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AChatThatPrintsASecret_IsNotReadByTheNextServer_UntilItCanReplaceIt(bool endedMeanwhile, bool byItself)
    {
        Skip.IfNot(CanRunChat, SkipChat);
        const string name = "CRASH_CHAT_SECRET_TEST";
        string a = "sk-" + Guid.NewGuid().ToString("N"), b = Guid.NewGuid().ToString("N");
        void Lend() => SecretLeaseCache.Process.Lease([new SecretLease(name, [], a + b, SecretDelivery.Auto, DateTimeOffset.MaxValue)], replace: true);
        // Its command line is in the note and in the process record: the value is not.
        var agent = $"A={a}; B={b}\n" + LiveUpgradeHostTests.PipesAgent.Replace("\\\"n\\\":$i", "\\\"key\\\":\\\"$A$B\\\",\\\"n\\\":$i");
        Assert.Contains("$A$B", agent);
        var servers = new List<Daemon>();
        var noticeAfter = ManagedProcess.SecretsNoticeAfter;
        ManagedProcess.SecretsNoticeAfter = TimeSpan.FromMilliseconds(100);
        UseHost();
        try
        {
            Lend();
            servers.Add(await StartAsync(Daemon.CreateIsolatedForTests()));
            string smId, chatId;
            int pid;
            await using (var client = await DaemonWireClient.ConnectAsync(servers[0]))
            {
                (smId, chatId, pid) = await StartChatAsync(client, agent);
                servers[0].StopCrashNotesForTests();
                Assert.Equal([name], (await NoteChatAsync(servers[0], chatId)).Process!.PipeState!.Secrets);
                Assert.DoesNotContain(a + b, LiveUpgradeTests.OutputOf(client, chatId));
            }

            for (var crash = 1; crash <= 2; crash++)
            {
                await CrashAsync(servers[^1]);
                SecretLeaseCache.Process.Revoke(null);
                servers.Add(Daemon.CreateSuccessorForTests(servers[^1]));
                var next = servers[^1];
                Assert.Empty(Waiting(next)); // what the last one said ended with it
                await StartAsync(next);
                next.StopCrashNotesForTests();
                await using var watching = await WatchChatAsync(next, chatId);
                await LiveUpgradeTests.WaitForOutputAsync(watching, chatId, s => LiveUpgradeHostTests.LineNumbers(s).Count >= 5, "what is kept of the conversation");
                await UntilAsync(() => Waiting(next).Any(), "the chat is said to wait");
                await next.FlushTranscriptsForTestsAsync();
                var kept = StreamOf(next.ReadAllTranscriptsForTests());
                await Task.Delay(300); // ten of its lines
                await next.WriteCrashNotesAsync();
                await next.FlushTranscriptsForTestsAsync();
                Assert.Equal(kept, StreamOf(next.ReadAllTranscriptsForTests()));
            }

            var last = servers[^1];
            await using var window = await WatchChatAsync(last, chatId);
            if (endedMeanwhile)
            {
                if (byItself)
                {
                    using (var program = Process.GetProcessById(pid)) program.Kill();
                    await AssertEndsAsync(pid, "the program ends");
                    await Task.Delay(500);
                    Assert.True(Waiting(last).Any(), "what it said last still waits for its secrets");
                }
                await window.RequestAsync("process.kill", new { processId = chatId });
                await AssertEndsAsync(pid, "process.kill reaches the chat");
                await UntilAsync(() => !Waiting(last).Any(), "a chat that was closed waits for nothing");
                await window.WaitForNotificationAsync("process.exited", match: e => e.GetProperty("params").GetProperty("processId").GetString() == chatId);
                return;
            }
            var before = LiveUpgradeHostTests.LineNumbers(await LiveUpgradeTests.WaitForOutputAsync(window, chatId, s => LiveUpgradeHostTests.LineNumbers(s).Count >= 5, "the conversation")).Max();
            Lend();
            var shown = await LiveUpgradeTests.WaitForOutputAsync(window, chatId, s => LiveUpgradeHostTests.LineNumbers(s).Max() > before + 20, "the chat goes on");
            await UntilAsync(() => !Waiting(last).Any(), "nothing waits any more");
            AssertEachOnce(shown);
            await last.FlushTranscriptsForTestsAsync();
            var stored = StreamOf(last.ReadAllTranscriptsForTests());
            AssertEachOnce(stored);
            Assert.DoesNotContain(a + b, shown);
            Assert.DoesNotContain(a + b, stored);
            await window.RequestAsync("process.kill", new { processId = chatId });
            await AssertEndsAsync(pid, "process.kill reaches the chat");
        }
        finally
        {
            ManagedProcess.SecretsNoticeAfter = noticeAfter;
            foreach (var server in servers) await server.DisposeAsync();
            SecretLeaseCache.Process.Revoke(null);
        }

        static IEnumerable<string> Waiting(Daemon server) => server.PostsForTests.List(BeagleTerm.SessionServer.Posts.AnswerDelivery.UnfiledKey)
            .Where(p => p.Category == "chat-waits-for-secrets" && p.Resolved is null).Select(p => p.Id);
    }

    /// <summary>
    /// The note names a secret by the time its lease is answered. Were it named only by the next pass, a crash in between
    /// left the next server reading what the chat printed of it as it was.
    /// </summary>
    [SkippableFact]
    public async Task ASecretLentToAChatsServer_IsInTheNoteWhenTheLeaseIsAnswered()
    {
        Skip.IfNot(CanRunChat, SkipChat);
        const string name = "CRASH_CHAT_LATE_SECRET_TEST";
        UseHost();
        var server = await StartAsync(Daemon.CreateIsolatedForTests());
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var (_, chatId, pid) = await StartChatAsync(client, LiveUpgradeHostTests.PipesAgent);
            server.StopCrashNotesForTests();
            await TellAsync(client, chatId, "stop");
            await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => s.Contains("\"result\"", StringComparison.Ordinal), "the chat rests");
            // The note there is, which the chat's rest may have brought up to date already: nothing more has to change in it.
            using var limit = new CancellationTokenSource(TestTimeouts.Hang);
            await server.WriteCrashNotesAsync();
            Assert.DoesNotContain(name, (await ListedAsync(chatId, limit.Token))?.Note.Process!.PipeState!.Secrets ?? []);

            LiveUpgradeTests.Result(await client.RequestAsync("secret.lease", new
            {
                leases = new[] { new { name, value = "sk-" + Guid.NewGuid().ToString("N"), delivery = "auto" } },
            }), "secret.lease");

            Assert.Contains(name, (await ListedAsync(chatId, limit.Token))!.Value.Note.Process!.PipeState!.Secrets ?? []);
            await client.RequestAsync("process.kill", new { processId = chatId });
            await AssertEndsAsync(pid, "process.kill reaches the chat");
        }
        finally
        {
            SecretLeaseCache.Process.Revoke([name]);
            await server.DisposeAsync();
        }
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"timed out waiting: {what}");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// The transcript could take nothing for a while before the crash, the turn's end among it. The host still has it: it is
    /// read again into the window and the file, and the readers, which knew it, do not hear of it twice.
    /// </summary>
    [SkippableFact]
    public async Task ATranscriptBehindTheNote_IsFilledFromTheHost_AndTheTurnEndsOnce()
    {
        Skip.IfNot(CanRunChat, SkipChat);
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            string smId, chatId, turn;
            int pid;
            await using (var client = await DaemonWireClient.ConnectAsync(first))
            {
                (smId, chatId, pid) = await StartChatAsync(client, LiveUpgradeHostTests.PipesAgent);
                first.StopCrashNotesForTests();
                await first.FlushTranscriptsForTestsAsync();
                first.TranscriptsForTests!.AppendingForTests = _ => throw new IOException("There is not enough space on the disk");
                var full = LiveUpgradeHostTests.LineNumbers(LiveUpgradeTests.OutputOf(client, chatId)).Max();
                await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => LiveUpgradeHostTests.LineNumbers(s).Max() > full + 5, "output the file does not take");
                await TellAsync(client, chatId, "stop");
                await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => s.Contains("\"result\"", StringComparison.Ordinal), "the turn's end");
                turn = Turn(await LiveUpgradeHostTests.TurnStateAsync(client, smId, chatId));
                var note = await NoteChatAsync(first, chatId);
                var kept = await first.TranscriptsForTests.LoadAsync(ManagedProcess.TranscriptKind, chatId);
                Assert.True(PipeStreamMark.End(kept!.Lines)!.Value.Offset < note.Process!.Host!.Offset, "the file is behind the note");
            }

            await CrashAsync(first);
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            await using var window = await WatchChatAsync(next, chatId);
            AssertEachOnce(await LiveUpgradeTests.WaitForOutputAsync(window, chatId, s => s.Contains("\"result\"", StringComparison.Ordinal), "the whole turn"));
            await next.FlushTranscriptsForTestsAsync();
            var stored = StreamOf(next.ReadAllTranscriptsForTests());
            AssertEachOnce(stored);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(stored, "\"type\":\"result\""));
            Assert.Equal(turn, Turn(await LiveUpgradeHostTests.TurnStateAsync(window, smId, chatId)));
            await window.RequestAsync("process.kill", new { processId = chatId });
            await AssertEndsAsync(pid, "process.kill reaches the chat");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }

        static string Turn(JsonElement state) => $"{state.GetProperty("turnOrdinal")} {state.GetProperty("completedOrdinal")} {state.GetProperty("uncertain")}";
    }

    /// <summary>
    /// The turn ended in output the file could not take, and the server crashed before a note told of it. The file says that
    /// output is missing, so the next server is in doubt about the turn, and does not show it as running for good.
    /// </summary>
    [SkippableFact]
    public async Task ATurnThatEndedInOutputTheFileLacks_IsInDoubtOnTheNextServer()
    {
        Skip.IfNot(CanRunChat, SkipChat);
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            string smId, chatId;
            int pid;
            await using (var client = await DaemonWireClient.ConnectAsync(first))
            {
                (smId, chatId, pid) = await StartChatAsync(client, LiveUpgradeHostTests.PipesAgent);
                first.StopCrashNotesForTests();
                await NoteChatAsync(first, chatId);
                await first.FlushTranscriptsForTestsAsync();
                first.TranscriptsForTests!.AppendingForTests = _ => throw new IOException("There is not enough space on the disk");
                await TellAsync(client, chatId, "stop");
                await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => s.Contains("\"result\"", StringComparison.Ordinal), "the turn's end");
                await first.FlushTranscriptsForTestsAsync();
                first.TranscriptsForTests.AppendingForTests = null;
                await TellAsync(client, chatId, "more");
                await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => LiveUpgradeHostTests.LineNumbers(s[(s.IndexOf("\"result\"", StringComparison.Ordinal) + 1)..]).Count > 2, "output after the turn");
                await first.FlushTranscriptsForTestsAsync();
                var stored = StreamOf(first.ReadAllTranscriptsForTests());
                Assert.Contains("could not be written here", stored);
                Assert.DoesNotContain("\"result\"", stored);
            }

            await CrashAsync(first);
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            await using var window = await DaemonWireClient.ConnectAsync(next);
            var turn = await LiveUpgradeHostTests.TurnStateAsync(window, smId, chatId);
            Assert.True(turn.GetProperty("uncertain").GetBoolean(), turn.ToString());
            await window.RequestAsync("process.kill", new { processId = chatId });
            await AssertEndsAsync(pid, "process.kill reaches the chat");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// The note is from before the turn's first line, and the file lacks one of its two. Without the last, its end, the turn is
    /// in doubt. Without the first it has ended: the line behind the missing one is whole, and is read.
    /// </summary>
    [SkippableTheory]
    [InlineData("result")]
    [InlineData("say")]
    public async Task ATurnNotedBeforeItsFirstLine_IsJudgedByWhatTheFileHasOfIt(string missing)
    {
        Skip.IfNot(CanRunChat, SkipChat);
        const string agent = """
            while IFS= read -r line; do
              case "$line" in
                say) echo '{"type":"assistant","said":"say"}';;
                result) echo '{"type":"result","subtype":"success","is_error":false,"said":"result"}';;
              esac
            done

            """;
        var stored = missing == "say" ? "result" : "say";
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            string smId, chatId;
            int pid;
            await using (var client = await DaemonWireClient.ConnectAsync(first))
            {
                first.StopCrashNotesForTests();
                (smId, chatId, pid) = await StartChatAsync(client, agent.ReplaceLineEndings("\n"), silent: true);
                await first.FlushTranscriptsForTestsAsync();
                await NoteChatAsync(first, chatId);
                first.TranscriptsForTests!.AppendingForTests = _ => throw new IOException("There is not enough space on the disk");
                await SayAsync(client, chatId, missing);
                await first.FlushTranscriptsForTestsAsync();
                first.TranscriptsForTests.AppendingForTests = null;
                await SayAsync(client, chatId, stored);
                await first.FlushTranscriptsForTestsAsync();
                var kept = StreamOf(first.ReadAllTranscriptsForTests());
                Assert.Contains("could not be written here", kept);
                Assert.DoesNotContain($"\"said\":\"{missing}\"", kept);
            }

            await CrashAsync(first);
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            await using var window = await DaemonWireClient.ConnectAsync(next);
            var turn = await LiveUpgradeHostTests.TurnStateAsync(window, smId, chatId);
            Assert.Equal(1, turn.GetProperty("turnOrdinal").GetInt32());
            if (missing == "result") Assert.True(turn.GetProperty("uncertain").GetBoolean(), turn.ToString());
            else Assert.True(turn.GetProperty("completedOrdinal").GetInt32() == 1, turn.ToString());
            await window.RequestAsync("process.kill", new { processId = chatId });
            await AssertEndsAsync(pid, "process.kill reaches the chat");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }

        static async Task SayAsync(DaemonWireClient client, string chatId, string line)
        {
            await TellAsync(client, chatId, line);
            await LiveUpgradeTests.WaitForOutputAsync(client, chatId, s => s.Contains($"\"said\":\"{line}\"", StringComparison.Ordinal), line);
        }
    }

    /// <summary>
    /// A chat servers keep going down with is taken over without what their readers held, for that may be the cause. Its
    /// conversation is not: every line said so far is there, and it goes on.
    /// </summary>
    [SkippableFact]
    public async Task AChatThreeServersInARowWentDownWith_KeepsItsConversation()
    {
        Skip.IfNot(CanRunChat, SkipChat);
        UseHost();
        var server = await StartAsync(Daemon.CreateIsolatedForTests());
        try
        {
            string chatId;
            int pid;
            await using (var client = await DaemonWireClient.ConnectAsync(server)) (_, chatId, pid) = await StartChatAsync(client, LiveUpgradeHostTests.PipesAgent);
            await NoteChatAsync(server, chatId);
            var seen = 0;
            for (var crash = 1; crash <= CrashNote.MaxAttempts + 1; crash++)
            {
                await CrashAsync(server);
                server = await StartAsync(Daemon.CreateSuccessorForTests(server));
                await using var window = await WatchChatAsync(server, chatId);
                var shown = await LiveUpgradeTests.WaitForOutputAsync(window, chatId, s => LiveUpgradeHostTests.LineNumbers(s) is { Count: > 0 } n && n.Max() > seen + 5, "the conversation going on");
                var numbers = LiveUpgradeHostTests.LineNumbers(shown);
                Assert.Equal(numbers.Distinct().Order(), numbers);
                Assert.Equal(Enumerable.Range(0, seen + 1), numbers.Take(seen + 1));
                // What no server had stored may be left out once they kept going down. It is said.
                Assert.True(numbers.Count == numbers.Max() + 1 || shown.Contains("output is missing", StringComparison.Ordinal), $"lines missing without a word after crash {crash}");
                seen = numbers.TakeWhile((n, i) => n == i).Last();
                await NoteChatAsync(server, chatId);
            }
            await using var last = await DaemonWireClient.ConnectAsync(server);
            await last.RequestAsync("process.kill", new { processId = chatId });
            await AssertEndsAsync(pid, "process.kill reaches the chat");
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>
    /// A chat the host does not answer for at start still runs, so its kept conversation is not offered to be opened
    /// read-only: Resume there would start a second agent on it.
    /// </summary>
    [SkippableFact]
    public async Task AChatNotReachedAtStart_IsNotAmongTheKeptConversations()
    {
        Skip.IfNot(CanRunChat, SkipChat);
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            string chatId;
            await using (var client = await DaemonWireClient.ConnectAsync(first)) (_, chatId, _) = await StartChatAsync(client, LiveUpgradeHostTests.PipesAgent);
            await NoteChatAsync(first, chatId);
            await CrashAsync(first);

            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero;
            next.UnansweredForTests = id => id == chatId;
            await StartAsync(next);
            await using var window = await DaemonWireClient.ConnectAsync(next);
            var smId = LiveUpgradeTests.Result(await window.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "tab-1" }), "sm.connect").GetProperty("sessionManagerId").GetString();
            var list = LiveUpgradeTests.Result(await window.RequestAsync("sm.listProcesses", new { sessionId = smId, transcriptsFor = new[] { chatId } }), "sm.listProcesses");
            Assert.Equal(chatId, Assert.Single(list.GetProperty("stillRunning").GetProperty("ids").EnumerateArray()).GetString());
            Assert.Empty(list.GetProperty("keptTranscripts").EnumerateArray());
            next.UnansweredForTests = null;
            await TakenOverAsync(next).WaitAsync(TestTimeouts.Hang);
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// The agent whose mail it is outlived the crash, so it keeps its mail, though another process resumed the same
    /// conversation; that one is given it when the first ends. One that ended before the crash is followed by the next server.
    /// </summary>
    [SkippableFact]
    public async Task AfterACrash_MailIsTheSurvivingAgents_ThenTheResumedOnes()
    {
        Skip.If(OperatingSystem.IsWindows() || !File.Exists("/bin/bash"), "the agent is a bash script");
        UseHost();
        using var claude = new LiveUpgradeTests.FakeClaude();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (senderId, senderPid, smId) = await StartTickingTerminalAsync(first);
            string old;
            await using (var client = await DaemonWireClient.ConnectAsync(first))
            {
                old = await claude.StartAsync(client, smId, "--session-id");
                LiveUpgradeTests.Result(await client.RequestAsync("msg.send",
                    new { to = old, text = "one", callerToken = ProcessTokens.TokenOf(senderId) }), "msg.send");
            }
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            await using var after = await DaemonWireClient.ConnectAsync(next);
            var resumed = await claude.StartAsync(after, smId, "--resume");
            await next.ConversationsSettledForTestsAsync();
            async Task<string[]> PeekAsync(string id) => [.. LiveUpgradeTests.Result(await after.RequestAsync("msg.recv",
                new { callerToken = ProcessTokens.TokenOf(id), peek = true }), "msg.recv").GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!)];
            Assert.Equal(["one"], await PeekAsync(old));
            Assert.Empty(await PeekAsync(resumed));

            await after.RequestAsync("process.kill", new { processId = old });
            // Its end is told on its own thread; the hand-over follows it.
            var sw = Stopwatch.StartNew();
            while ((await PeekAsync(resumed)).Length == 0 && sw.Elapsed < TestTimeouts.Hang) await Task.Delay(50);
            Assert.Equal(["one"], await PeekAsync(resumed));
            await after.RequestAsync("process.kill", new { processId = resumed });
            LiveUpgradeTests.EndTree(senderPid);
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task ATerminalThreeServersInARowWentDownWith_IsStillTakenOver_WithoutItsSavedScreen()
    {
        SkipUnlessShell();
        UseHost();
        var server = await StartAsync(Daemon.CreateIsolatedForTests());
        try
        {
            var (processId, pid, _) = await StartTickingTerminalAsync(server);
            async Task<bool> HeldAsync()
            {
                await using var client = await DaemonWireClient.ConnectAsync(server);
                return LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText().Contains(processId);
            }
            async Task NextAsync()
            {
                await CrashAsync(server);
                server = Daemon.CreateSuccessorForTests(server);
                await StartAsync(server);
            }
            await server.WriteCrashNotesAsync();
            for (var crash = 1; crash <= CrashNote.MaxAttempts; crash++)
            {
                await NextAsync();
                Assert.True(await HeldAsync(), $"taken over after crash {crash}");
                await server.WriteCrashNotesAsync(); // its own note keeps the count: it has not been up long enough
            }

            // One started on this server has been through nothing: the old one's count is not its own.
            var (newer, _, _) = await StartTickingTerminalAsync(server);
            await server.WriteCrashNotesAsync();
            Assert.Equal(0, await AttemptsOfAsync(newer));
            Assert.Equal(CrashNote.MaxAttempts, await AttemptsOfAsync(processId));

            await NextAsync();
            Assert.True(await HeldAsync(), "the fourth holds it too: never left out, and never ended for the count");
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.Empty(server.LeftRunning.StillRunning);
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>
    /// A terminal whose host does not answer for it at start is running, not lost: the server says so on every question
    /// about it, never "not found" (which a window reads as proof that it ended), and takes it over as soon as it answers.
    /// </summary>
    [SkippableFact]
    public async Task ATerminalThatDoesNotAnswerAtStart_IsSaidToRun_AndARetryTakesItOver()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, pid, managerId) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var silent = true;
            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero;
            next.UnansweredForTests = id => id == processId && Volatile.Read(ref silent);
            // It wrote its record before it died. In-process both servers share the instance id, so the record names another.
            var records = Path.Combine(first.IsolatedStateRootForTests!, BeagleTerm.SessionServer.Shutdown.ShutdownLedger.FileName);
            new BeagleTerm.SessionServer.Shutdown.ShutdownLedger(records, "died").Record("stop",
                [new BeagleTerm.SessionServer.Shutdown.LedgerTerminal(processId, "working", null, "x") { Rerun = true }]);
            var ledger = next.ProcessHandlerForTests.Ledger = new BeagleTerm.SessionServer.Shutdown.ShutdownLedger(records, "next");
            await StartAsync(next);
            Assert.NotNull(ledger.Peek(processId));
            await using var client = await DaemonWireClient.ConnectAsync(next);

            var reconcile = LiveUpgradeTests.Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = managerId }), "sm.reconcile");
            Assert.Equal(processId, Assert.Single(reconcile.GetProperty("stillRunning").GetProperty("ids").EnumerateArray()).GetString());
            // A window that reconnects is told the same, or it takes the new server's answer for the end of the old one's terminals.
            var connected = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "tab-1" }), "sm.connect");
            Assert.Equal(processId, Assert.Single(connected.GetProperty("stillRunning").GetProperty("ids").EnumerateArray()).GetString());
            var refused = (await client.RequestAsync("process.attach", new { processId })).GetRawText();
            Assert.Contains("Still running", refused);
            Assert.DoesNotContain("not found", refused);
            Assert.True(LiveUpgradeTests.IsAlive(pid));

            Volatile.Write(ref silent, false);
            LiveUpgradeTests.Result(await client.RequestAsync("process.attach", new { processId }), "process.attach");
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.Null(ledger.Peek(processId)); // at once: it may end before anybody looks again, and is not run again then
            // The attach is answered once the terminal is held. It leaves the list when its session is rebuilt as well.
            await TakenOverAsync(next).WaitAsync(TestTimeouts.Hang);
            Assert.Empty(next.LeftRunning.StillRunning);
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    internal static async Task TakenOverAsync(Daemon server)
    {
        while (server.LeftRunning is { StillRunning.Count: > 0 } or { Unnamed: true })
        {
            await server.RetryLeftAsync(CancellationToken.None);
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// The take-over completes while a request about the terminal is being answered, between its two reads (what is
    /// left, what this server holds). Whichever way, the terminal is in the answer: in neither, it reads as gone.
    /// </summary>
    [SkippableTheory]
    [InlineData("process.attach")]
    [InlineData("sm.reconcile")]
    [InlineData("sm.listProcesses")]
    public async Task ATerminalTakenOverWhileARequestIsAnswered_IsInTheAnswer(string method)
    {
        const string SessionKey = "taken-over-in-between";
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, _, managerId) = await LiveUpgradeTests.StartTickingTerminalAsync(first, SessionKey);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var silent = true;
            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero;
            next.UnansweredForTests = id => id == processId && Volatile.Read(ref silent);
            await StartAsync(next);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            Assert.Equal(processId, Assert.Single(next.LeftRunning.StillRunning));

            if (method == "sm.listProcesses")
            {
                // A list is asked of a session the window has. Reconnected before the take-over, it has a new one under the
                // same key, and the terminal joins that one.
                var connect = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local", sessionKey = SessionKey }), "sm.connect");
                managerId = connect.GetProperty("sessionManagerId").GetString()!;
                Assert.Equal(processId, Assert.Single(next.LeftRunning.StillRunning));
            }

            next.ReadingLeftForTests = () =>
            {
                next.ReadingLeftForTests = null;
                Volatile.Write(ref silent, false);
                TakenOverAsync(next).WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();
            };
            var answer = await client.RequestAsync(method, new { processId, sessionManagerId = managerId, sessionId = managerId });

            Assert.Null(next.ReadingLeftForTests); // the take-over did happen inside the request
            var result = LiveUpgradeTests.Result(answer, method);
            if (method == "process.attach") return;
            // Only these two say that it runs: the crashed server was in this process, so lostWithHost names it as well.
            var alive = result.GetProperty(method == "sm.reconcile" ? "alive" : "processes").EnumerateArray().Select(p => p.GetProperty("id").GetString());
            var left = result.TryGetProperty("stillRunning", out var still) && still.ValueKind == JsonValueKind.Object
                ? still.GetProperty("ids").EnumerateArray().Select(i => i.GetString()) : [];
            Assert.Contains(processId, alive.Concat(left));
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// A server that was stopping, with its terminals on record as cut off, was killed before it was done. The next one takes over
    /// what the host still has. A terminal that still runs needs no record, or it would be started twice; one that had ended comes
    /// only with its last screen, and dropping its record as well left nothing to bring it back.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATerminalTakenOverFromAServerThatWasStopping_IsOnRecordOnlyWhenItHadEnded(bool ended)
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        var ledger = Path.Combine(first.IsolatedStateRootForTests!, ShutdownLedger.FileName);
        Daemon? next = null;
        try
        {
            var (id, pid, _) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            first.RecordAndSaveOnSignal();
            await CrashAsync(first);
            Assert.True(OnRecord());
            if (ended)
            {
                using (var p = Process.GetProcessById(pid)) p.Kill(entireProcessTree: true);
                await HostSaysItEndedAsync(id);
            }

            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            Assert.Equal(ended, OnRecord());

            bool OnRecord() => new ShutdownLedger(ledger, "the-one-after").Peek(id) is not null;
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// A message for a terminal the server has yet to take over is saved and read once that is done. When the terminal ended
    /// instead, its sender is told: it had been answered that the message was saved. So too when the program ends while it is
    /// taken over: the host had listed it as running, so it is taken over like one that lives, and ends with the message unread.
    /// </summary>
    [SkippableTheory]
    [InlineData("lives")]
    [InlineData("ended before")]
    [InlineData("ends meanwhile")]
    public async Task AMessageForATerminalYetToBeTakenOver_IsReadThen_OrItsSenderHearsThatItEnded(string program)
    {
        var ends = program != "lives";
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (to, pid, _) = await StartTickingTerminalAsync(first);
            var (from, _, _) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var silent = true;
            var refusals = 0;
            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero;
            next.UnansweredForTests = id =>
            {
                if (id != to) return false;
                if (Volatile.Read(ref silent)) { Interlocked.Increment(ref refusals); return true; }
                if (program == "ends meanwhile") End(pid); // listed as running by now
                return false;
            };
            static void End(int pid)
            {
                try
                {
                    using var p = System.Diagnostics.Process.GetProcessById(pid);
                    p.Kill(entireProcessTree: true); // its ticking loop is a process of its own, which a killed shell leaves
                    p.WaitForExit(TestTimeouts.Hang);
                }
                catch (ArgumentException) { /* a pass before this one ended it */ }
            }
            await StartAsync(next);
            Assert.Equal([to], next.LeftRunning.StillRunning);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            async Task<string[]> PeekAsync(string id) => [.. LiveUpgradeTests.Result(await client.RequestAsync("msg.recv",
                new { callerToken = ProcessTokens.TokenOf(id), peek = true }), "msg.recv").GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!)];

            Assert.Contains("still taking over", (await client.RequestAsync("msg.send", new { to, text = "typed", mode = "typed" })).GetRawText());
            var sent = LiveUpgradeTests.Result(await client.RequestAsync("msg.send", new { to, text = "for later", callerToken = ProcessTokens.TokenOf(from) }), "msg.send");
            Assert.True(sent.GetProperty("results")[0].GetProperty("delivered").GetBoolean());
            Assert.Empty(await PeekAsync(from));

            var until = DateTime.UtcNow + TestTimeouts.Hang;
            if (program == "ended before")
            {
                End(pid);
                await AssertEndsAsync(pid, "the program was killed");
                // The take-over goes by the host's word, which follows the pid's end: until then it lists the terminal as running.
                await HostSaysItEndedAsync(to);
                // A pass under way may hold the host's list from before that. Once it is refused, every later one asks anew.
                var refused = Volatile.Read(ref refusals);
                while (Volatile.Read(ref refusals) == refused)
                {
                    Assert.True(DateTime.UtcNow < until, "no pass tried it again");
                    await next.RetryLeftAsync(CancellationToken.None);
                }
            }
            Volatile.Write(ref silent, false);
            while (next.LeftRunning.StillRunning.Count > 0)
            {
                Assert.True(DateTime.UtcNow < until, "it was never taken over");
                await next.RetryLeftAsync(CancellationToken.None);
            }
            if (ends)
            {
                // The pass that finds it ended names it gone (StillRunning empties) BEFORE it tells the sender, and that pass may be
                // the daemon's own timer's, or outlast RetryLeftAsync's wait: the note lands shortly after, never in the same instant.
                string[] told;
                while ((told = await PeekAsync(from)).Length == 0)
                {
                    Assert.True(DateTime.UtcNow < until, "the sender was never told that the terminal ended");
                    await Task.Delay(50);
                }
                // "Ended first" is said of one this server had: it was taken over, and ended here.
                Assert.Contains($"your message to {to} was not read: that terminal " + (program == "ended before" ? "ended before" : "ended first"), Assert.Single(told));
            }
            else
            {
                Assert.Equal(["for later"], await PeekAsync(to));
                Assert.Empty(await PeekAsync(from));
            }
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// The host itself does not answer at start (a busy machine): it runs, so its terminals do. Nothing is called lost, no
    /// upgrade leaves them behind, and they are taken over once it answers.
    /// </summary>
    [SkippableFact]
    public async Task AHostThatDoesNotAnswerAtStart_LosesNothing()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, pid, managerId) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            Assert.True(PtyHostRouting.HostRuns());
            await CrashAsync(first);

            var silent = true;
            PtyHostRouting.SilentForTests = () => Volatile.Read(ref silent);
            next = Daemon.CreateSuccessorForTests(first);
            next.CrashRecoveryWait = TimeSpan.Zero; // it never answers while the server starts
            await StartAsync(next);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            var reconcile = LiveUpgradeTests.Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = managerId }), "sm.reconcile");
            Assert.True(reconcile.GetProperty("stillRunning").GetProperty("unnamed").GetBoolean());
            Assert.DoesNotContain("not found", (await client.RequestAsync("process.attach", new { processId })).GetRawText());
            var upgrade = await next.UpgradeAsync(_ => throw new InvalidOperationException("no successor may be started"), CancellationToken.None);
            Assert.False(upgrade.Upgraded);

            Volatile.Write(ref silent, false);
            // Nobody asks: the server takes it over by itself and says so, which is when a window attaches it again.
            var recovered = await client.WaitForNotificationAsync("process.recovered");
            Assert.Contains(processId, recovered.GetRawText());
            LiveUpgradeTests.Result(await client.RequestAsync("process.attach", new { processId }), "process.attach");
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.False(next.LeftRunning.Unnamed);
        }
        finally
        {
            PtyHostRouting.SilentForTests = null;
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// A host that is only slow: the server waits for it rather than serve without its terminals, which is what left a
    /// window with empty terminals for programs that were running.
    /// </summary>
    [SkippableFact]
    public async Task AHostThatIsSlowAtStart_IsWaitedFor_AndEveryTerminalIsHeldBeforeAWindowConnects()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var hostAsked = 0;
            PtyHostRouting.SilentForTests = () => Interlocked.Increment(ref hostAsked) <= 1;
            var terminalAsked = 0;
            next = Daemon.CreateSuccessorForTests(first);
            next.UnansweredForTests = _ => Interlocked.Increment(ref terminalAsked) <= 1;
            await StartAsync(next).WaitAsync(TestTimeouts.Hang);
            Assert.True(hostAsked > 1 && terminalAsked > 1);
            Assert.Empty(next.LeftRunning.StillRunning);
            Assert.False(next.LeftRunning.Unnamed);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            Assert.Contains(processId, LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText());
        }
        finally
        {
            PtyHostRouting.SilentForTests = null;
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>A look beside the start's own tries finds the same terminals nobody holds yet, and adopts them a second time.</summary>
    [SkippableFact]
    public async Task HoldersThatCanNotBeLookedUp_AreLookedForAgain_OnlyOnceTheStartIsOver()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);

            var (hostAsked, lookedMeanwhile) = (0, 0);
            PtyHostRouting.SilentForTests = () => Interlocked.Increment(ref hostAsked) <= 3;
            next = Daemon.CreateSuccessorForTests(first);
            next.HostScanDelay = TimeSpan.FromMilliseconds(1);
            next.RemoteHolders = () =>
            {
                if (Volatile.Read(ref hostAsked) > 3) return []; // it answers now: the start is over soon
                Interlocked.Increment(ref lookedMeanwhile);
                throw new IOException("busy");
            };
            await StartAsync(next).WaitAsync(TestTimeouts.Hang);
            Assert.True(hostAsked > 3);
            Assert.Contains(next.ProcessHandlerForTests.LiveProcesses(), p => p.Id == processId);
            Assert.Equal(1, Volatile.Read(ref lookedMeanwhile));
        }
        finally
        {
            PtyHostRouting.SilentForTests = null;
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>The timer's pass may be under way when notes are asked for: the call returns once its own are written, not at once.</summary>
    [SkippableFact]
    public async Task NotesAskedForDuringAPass_AreWrittenWhenTheCallReturns()
    {
        SkipUnlessShell();
        UseHost();
        var server = Daemon.CreateIsolatedForTests();
        await server.StartAsync(); // without its timer: the only passes are the two below
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(server);
            // The first is waiting for the host's answer by the time it gives the task back.
            var running = server.WriteCrashNotesAsync();
            var asked = server.WriteCrashNotesAsync();
            var (returnedAtOnce, stillRunning) = (asked.IsCompleted, !running.IsCompleted);
            await asked;
            await running;
            Assert.False(returnedAtOnce && stillRunning, "it returned with another pass still writing");
            Assert.Equal(0, await AttemptsOfAsync(processId));
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>What the user put away is in the terminal's note when the press is answered: a crash right after does not undo it.</summary>
    [SkippableFact]
    public async Task WhatTheUserPutAway_IsInTheNoteWhenThePressIsAnswered()
    {
        SkipUnlessShell();
        UseHost();
        var server = await StartAsync(Daemon.CreateIsolatedForTests());
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(server);
            await server.WriteCrashNotesAsync();
            await using var client = await DaemonWireClient.ConnectAsync(server);
            foreach (var ignored in new[] { true, false })
            {
                LiveUpgradeTests.Result(await client.RequestAsync("process.setAttention", new { processId, ignored, window = true }), "process.setAttention");
                using var limit = new CancellationTokenSource(TestTimeouts.Hang);
                var note = (await ListedAsync(processId, limit.Token))?.Note;
                Assert.Equal(ignored, note?.Process?.Turn?.Wait?.Ignored ?? false);
            }
        }
        finally { await server.DisposeAsync(); }
    }

    /// <summary>Presses made together share the pass that starts after them; one made after it started gets the next.</summary>
    [Fact]
    public async Task PressesMadeTogether_ShareOnePass()
    {
        await using var server = Daemon.CreateIsolatedForTests();
        await server.CrashNoteGateForTests.WaitAsync(TestTimeouts.Hang); // a pass is running
        var first = server.WriteCrashNotesOnceMoreAsync();
        Assert.Same(first, server.WriteCrashNotesOnceMoreAsync());
        server.CrashNoteGateForTests.Release();
        await first.WaitAsync(TestTimeouts.Hang);
        var later = server.WriteCrashNotesOnceMoreAsync();
        Assert.NotSame(first, later);
        await later.WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>Attaches the one terminal in the host to another connection, which is what the host sees of a dead server until it reads the end of its pipe.</summary>
    private async Task<PtyHostClient> HoldElsewhereAsync()
    {
        var holder = await PtyHostClient.ConnectAsync(_options.PipeName, TestTimeouts.Hang, CancellationToken.None);
        Assert.NotNull(holder);
        var session = Assert.Single(await holder!.ListAsync(CancellationToken.None));
        await holder.AttachAsync(session.Session, 0, session.Pid, CancellationToken.None);
        return holder;
    }

    /// <summary>
    /// The host may answer the next server before it has noticed that the last one is gone. It says the terminal is held
    /// then; a server that believed it never showed the terminal again, and nothing ended it.
    /// </summary>
    [SkippableFact]
    public async Task AHostThatHasNotNoticedTheCrash_IsWaitedFor()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        PtyHostClient? holder = null;
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            holder = await HoldElsewhereAsync();

            next = Daemon.CreateSuccessorForTests(first);
            next.HolderGoneWait = TestTimeouts.Hang;
            var starting = StartAsync(next);
            await Task.Delay(300);
            Assert.False(starting.IsCompleted, "it serves only once it knows whose the terminal is");
            await holder.DisposeAsync();
            await starting.WaitAsync(TestTimeouts.Hang);

            await using var client = await DaemonWireClient.ConnectAsync(next);
            Assert.Contains(processId, LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText());
        }
        finally
        {
            if (holder is not null) await holder.DisposeAsync();
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task ATerminalAnotherServerHolds_IsLeftToIt()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        PtyHostClient? holder = null;
        try
        {
            var (_, pid, _) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            holder = await HoldElsewhereAsync();

            next = Daemon.CreateSuccessorForTests(first);
            next.HolderGoneWait = TimeSpan.FromMilliseconds(300);
            await StartAsync(next).WaitAsync(TestTimeouts.Hang);
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.True(Assert.Single(await holder.ListAsync(CancellationToken.None)).Attached);
            Assert.Empty(next.LeftRunning.StillRunning);
            Assert.False(next.LeftRunning.Unnamed);
        }
        finally
        {
            if (holder is not null) await holder.DisposeAsync();
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// A terminal another session server holds is left to it — and taken over once that server lets it go. Two servers
    /// for one instance ran on a Windows tablet: the first, unreachable once its socket was removed under it, held a
    /// Claude terminal in the PTY host. Stopping it was the only way to retire it, and the server that served the path
    /// had only ever looked at the host at its start: the terminal would have run on with nobody to show or end it.
    /// </summary>
    [SkippableFact]
    public async Task ATerminalAnotherServerHolds_IsTakenOver_OnceThatServerLetsItGo()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        PtyHostClient? holder = null;
        try
        {
            var (processId, pid, smId) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            holder = await HoldElsewhereAsync();

            next = Daemon.CreateSuccessorForTests(first);
            next.HolderGoneWait = TimeSpan.FromMilliseconds(300);
            next.HeldElsewhereRetryEvery = TimeSpan.FromMilliseconds(200);
            await StartAsync(next).WaitAsync(TestTimeouts.Hang);
            Assert.NotEmpty(next.HeldElsewhereForTests);

            await holder.DisposeAsync(); // the other server goes: the host keeps the terminal, with its note
            holder = null;

            await using var client = await DaemonWireClient.ConnectAsync(next);
            var sw = Stopwatch.StartNew();
            string list;
            do
            {
                await Task.Delay(100);
                // "Session manager not found" until the terminal (and its manager) is taken over.
                list = (await client.RequestAsync("process.list", new { sessionManagerId = smId })).GetRawText();
            }
            while (!list.Contains(processId) && sw.Elapsed < TestTimeouts.Hang);
            Assert.True(list.Contains(processId), $"the server took over the terminal the other one let go: {list}");
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            Assert.Empty(next.HeldElsewhereForTests);

            await client.RequestAsync("process.kill", new { processId });
            await AssertEndsAsync(pid, "process.kill reaches the child through the host session it took over");
        }
        finally
        {
            if (holder is not null) await holder.DisposeAsync();
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    /// <summary>
    /// The server takes terminals over before it accepts a client. Building their PowerShell sessions is not part of that:
    /// it takes seconds on a cold server, the window killed servers that were doing it, and did so until the terminal was
    /// given up on.
    /// </summary>
    [SkippableFact]
    public async Task TakingOver_DoesNotWaitForAPowerShellSession()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        var never = new TaskCompletionSource();
        // The one place that builds a PowerShell session is occupied for as long as the test says.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread? builder = null;
        try
        {
            var (processId, _, _) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            builder = new Thread(() => PowerShellWarmup.Serialize("test", () => { entered.SetResult(); never.Task.Wait(); return 0; })) { IsBackground = true };
            builder.Start();
            await entered.Task.WaitAsync(TestTimeouts.Hang);

            next = Daemon.CreateSuccessorForTests(first);
            await StartAsync(next).WaitAsync(TestTimeouts.Hang);
            await using var client = await DaemonWireClient.ConnectAsync(next);
            var held = LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { }), "process.listActivity").GetRawText();
            Assert.Contains(processId, held);
        }
        finally
        {
            never.TrySetResult();
            builder?.Join(TestTimeouts.Hang);
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task ATerminalWithNoNote_IsEnded_AsACrashAlwaysDid()
    {
        SkipUnlessShell();
        UseHost("--advertise-features", "list,kill-tree,detach,stdio"); // a host from before notes
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        Daemon? next = null;
        try
        {
            var (_, pid, _) = await StartTickingTerminalAsync(first);
            await first.WriteCrashNotesAsync();
            await CrashAsync(first);
            Assert.True(LiveUpgradeTests.IsAlive(pid));
            next = await StartAsync(Daemon.CreateSuccessorForTests(first));
            await AssertEndsAsync(pid, "nothing could show or stop it, so it is ended");
        }
        finally
        {
            await first.DisposeAsync();
            if (next is not null) await next.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task AServerStoppedOnPurpose_EndsItsTerminals_NotesOrNot()
    {
        SkipUnlessShell();
        UseHost();
        var first = await StartAsync(Daemon.CreateIsolatedForTests());
        var (_, pid, _) = await StartTickingTerminalAsync(first);
        await first.WriteCrashNotesAsync();
        await first.DisposeAsync();
        await AssertEndsAsync(pid, "a stop is not a crash");
    }

    [SkippableFact]
    public async Task APtyHostThatIsKilled_LosesItsTerminals_AndIsNotSaidToHaveEndedThem()
    {
        SkipUnlessShell();
        UseHost();
        var server = await StartAsync(Daemon.CreateIsolatedForTests());
        try
        {
            var (processId, _, smId) = await StartTickingTerminalAsync(server);
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var host = await PtyHostRouting.ClientForAsync(_options.PipeName, CancellationToken.None);
            using (var process = Process.GetProcessById(host.HostPid)) process.Kill();

            var sw = Stopwatch.StartNew();
            JsonElement list = default;
            while (sw.Elapsed < TestTimeouts.Hang)
            {
                // sm.reconcile, which answers for a manager it does not hold too (the test's terminal has no shell of its own).
                list = LiveUpgradeTests.Result(await client.RequestAsync("sm.reconcile", new { sessionManagerId = smId }), "sm.reconcile");
                if (list.TryGetProperty("lostWithHost", out var lost) && lost.GetRawText().Contains(processId)) return;
                await Task.Delay(100);
            }
            Assert.Fail($"the list never said the terminal was lost: {list.GetRawText()}");
        }
        finally
        {
            await server.DisposeAsync();
            // A killed host ends nothing: the kernel's hangup reaches the session's leader and the group holding the
            // terminal, never the shell whose loop command held it. The server reports that shell as a leftover of an
            // ended terminal for a person to reap (LeftoverRules); this test killed the host, so it is that person.
            EndLeftovers();
        }
    }

    /// <summary>Ends what this test's terminals left running, as reaping a leftover does.</summary>
    private void EndLeftovers()
    {
        List<StartedProcess> left;
        lock (_started) left = _started.Where(p => p.Runs()).ToList();
        foreach (var p in left) p.Kill();
        lock (_started) _started.RemoveAll(p => left.Contains(p));
    }
}
