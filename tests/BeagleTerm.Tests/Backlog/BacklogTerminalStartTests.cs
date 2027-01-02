using System.Collections.Concurrent;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.AiUsage;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>What the backlog is told about a terminal it asked for, when opening it goes wrong half way.</summary>
public sealed class BacklogTerminalStartTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("backlog-start");
    private readonly ProcessRpcHandler _processes = new(new(), new ConcurrentDictionary<string, ServerClient>());
    private readonly BacklogItem _item = new() { Id = "bl_1", Project = "a", ProjectName = "a", Title = "t", Prompt = "do it", Agent = "claude", ProcessId = "p-bl" };

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task A_terminal_that_opened_is_a_start_whatever_fails_after_it()
    {
        _processes.Indexed = _ => throw new InvalidOperationException("a listener failed");
        _processes.SpawnBacklogOverride = (command, _, _, _, _) => Task.FromResult(new ManagedProcess(new ProcessModel
        {
            Id = "p-bl", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, new EndedPty(), onExited: null, hasScreen: true));

        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);

        Assert.Equal("p-bl", result.ProcessId);
        Assert.Contains("backlog:bl_1", _processes.TagsOf("p-bl"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_agent_is_started_as_the_item_says_and_unasked_only_in_its_own_worktree(bool own)
    {
        string[]? given = null;
        _processes.SpawnBacklogOverride = (_, args, _, _, _) => { given = args; throw new IOException("enough"); };
        _processes.AgySettingsFile = Path.Combine(_dir.Path, "agy.json");
        File.WriteAllText(_processes.AgySettingsFile, """{"permissions":{"deny":["command(make)"]}}""");
        var item = _item with
        {
            Agent = "agy", Model = "gemini-helium-high", PermissionsSkipped = own, WorktreeState = "active",
            Worktree = new BacklogWorktree(own ? _dir.Path : _dir.Path + "-other", "bl/1", "c", _dir.Path),
        };
        await _processes.StartBacklogItemAsync(item, "a: t", _dir.Path, CancellationToken.None);
        Assert.Equal(["--model", "gemini-helium-high"], given![..2]);
        Assert.DoesNotContain("--dangerously-skip-permissions", given);
        Assert.Equal(own, given.Contains("--settings"));
        if (own) Assert.Equal(AgyAutoRules.Settings(_dir.Path, true, _processes.AgySettingsFile, OperatingSystem.IsWindows()), given[3]);
        Assert.Equal(["-i", "do it"], given[^2..]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claude_trusts_its_own_worktree_before_it_starts_and_no_other_folder(bool own)
    {
        var account = Directory.CreateDirectory(Path.Combine(_dir.Path, "account")).FullName;
        var (config, checkout) = (Path.Combine(account, ".claude.json"), Path.Combine(_dir.Path, "checkout"));
        File.WriteAllText(config, "{}");
        string? atStart = null;
        _processes.SpawnBacklogOverride = (_, _, _, _, _) => { atStart = File.ReadAllText(config); throw new IOException("enough"); };
        _processes.AgentAccounts = Accounts(System.Text.Json.JsonSerializer.Serialize(new { accounts = new[] { new { id = "a" } }, pick = "a", launch = account }));
        // The account is the one the user works with: nothing but the item's own worktree is trusted in it (else: ClaudeAccountSetupTests).
        _processes.NormalClaudeConfigFile = config;
        var item = _item with { WorktreeState = "active", Worktree = new BacklogWorktree(own ? _dir.Path : _dir.Path + "-other", "bl/1", "c", checkout) };

        await _processes.StartBacklogItemAsync(item, "a: t", _dir.Path, CancellationToken.None);

        if (!own) Assert.Equal("{}", atStart);
        else
        {
            var trusted = Assert.Single(System.Text.Json.JsonDocument.Parse(atStart!).RootElement.GetProperty("projects").EnumerateObject());
            Assert.Equal((_dir.Path.Replace('\\', '/'), true), (trusted.Name, trusted.Value.GetProperty("hasTrustDialogAccepted").GetBoolean()));
        }
    }

    private static ClaudeAgentAccounts Accounts(string json, int exitCode = 0) =>
        new(new AiUsageCli(_ => "/x/ai-usage", (_, _) => Task.FromResult<HostToolOutput?>(new(json, exitCode))));

    [Fact]
    public async Task A_claude_starts_on_the_account_picked_for_agents()
    {
        IReadOnlyDictionary<string, string>? given = null;
        _processes.SpawnBacklogOverride = (_, _, _, env, _) => { given = env; throw new IOException("enough"); };
        var account = Directory.CreateDirectory(Path.Combine(_dir.Path, "account")).FullName;
        _processes.NormalClaudeConfigFile = Path.Combine(_dir.Path, "normal.json");
        File.WriteAllText(_processes.NormalClaudeConfigFile, System.Text.Json.JsonSerializer.Serialize(new
        {
            hasCompletedOnboarding = true,
            projects = new Dictionary<string, object> { [_dir.Path.Replace('\\', '/')] = new { hasTrustDialogAccepted = true } },
        }));
        _processes.AgentAccounts = Accounts(System.Text.Json.JsonSerializer.Serialize(new { accounts = new[] { new { id = "a" } }, pick = "a", launch = account }));
        await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);
        Assert.Equal(account, given![ClaudeConversationAccount.Variable]);

        await _processes.StartBacklogItemAsync(_item with { Agent = "agy" }, "a: t", _dir.Path, CancellationToken.None);
        Assert.Null(given);
    }

    [Fact]
    public async Task Without_an_account_no_claude_starts_and_it_is_no_failed_try()
    {
        var spawned = 0;
        _processes.SpawnBacklogOverride = (_, _, _, _, _) => { spawned++; throw new IOException("enough"); };
        _processes.AgentAccounts = Accounts("""{"accounts":[{"id":"a"}],"why":"alice: 86% used, agents stop at 85%"}""", exitCode: 1);
        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);
        Assert.Equal((0, BacklogWaits.RunningCap), (spawned, result.Wait));
        Assert.Contains("alice: 86% used, agents stop at 85%", result.Reason);

        await _processes.StartBacklogItemAsync(_item with { Agent = "agy" }, "a: t", _dir.Path, CancellationToken.None);
        Assert.Equal(1, spawned);
    }

    /// <summary>Not on an account picked now: the conversation is kept with the one it had.</summary>
    [Fact]
    public async Task A_reopened_item_goes_on_with_its_conversation_and_is_not_told_its_task_again()
    {
        (string Command, string[] Args, IReadOnlyDictionary<string, string>? Env)? given = null;
        _processes.SpawnBacklogOverride = (command, args, _, env, _) => { given = (command, args, env); throw new IOException("enough"); };
        _processes.AgentAccounts = Accounts("""{"accounts":[{"id":"a"}],"pick":"a","launch":"/home/dev/.claude-accounts/ai"}""");
        const string session = "0b1f7a52-3c4d-4e5f-8a9b-0c1d2e3f4a5b";
        await _processes.StartBacklogItemAsync(_item with { Reopened = true, Model = "opus", Conversation = "claude:" + session }, "a: t", _dir.Path, CancellationToken.None);
        Assert.Equal("claude", given!.Value.Command);
        Assert.Equal(["--model", "opus", "--resume", session], given.Value.Args);
        Assert.Null(given.Value.Env);
    }

    [Fact]
    public async Task A_program_that_could_be_neither_used_nor_ended_may_be_running()
    {
        _processes.SpawnBacklogOverride = (_, _, _, _, _) =>
            throw new AggregateException(new InvalidOperationException("not published"), new IOException("not ended"));

        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);

        Assert.True(result is { ProcessId: null, Final: true, MayBeRunning: true });
        Assert.StartsWith("start-unsure: ", result.Reason);
    }

    [Fact]
    public async Task A_host_that_did_not_say_whether_it_started_it_is_not_asked_again()
    {
        _processes.SpawnBacklogOverride = (_, _, _, _, _) =>
            throw new BeagleTerm.SessionServer.PtyHost.PtyHostSpawnUnsureException(new TimeoutException("no answer"));

        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);

        Assert.True(result is { ProcessId: null, Final: true, MayBeRunning: true });
        Assert.StartsWith("start-unsure: ", result.Reason);
    }

    [Fact]
    public async Task An_account_without_its_conversations_is_said_and_the_item_is_tried_again_later()
    {
        _processes.SpawnBacklogOverride = (_, _, _, _, _) => throw new BeagleTerm.SessionServer.Capabilities.ClaudeAccounts.ClaudeAccountNotMountedException("claude", "how to mount it");
        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);
        Assert.Equal((false, "account-not-mounted: how to mount it"), (result.Final, result.Reason));
        Assert.NotNull(result.RetryIn);
    }

    [Fact]
    public async Task A_program_that_did_not_start_is_tried_again()
    {
        _processes.SpawnBacklogOverride = (_, _, _, _, _) => throw new IOException("no");
        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);
        Assert.True(result is { Final: false, MayBeRunning: false });
    }

    /// <summary>
    /// A program's end is known before its last output has been read, and told with its exit code only after that. A tick in between left
    /// the item finished without a result, and gave its task back to the tracker as not done
    /// (tests/Statewalk/models/checked/backlog-end.kdl).
    /// </summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(3, false)]
    public async Task A_tick_while_the_last_output_is_read_leaves_the_end_to_the_exit_report(int exitCode, bool succeeded)
    {
        await using var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var processes = daemon.ProcessHandlerForTests;
        var backlog = daemon.BacklogForTests;
        backlog.NudgeOnChange = false;
        backlog.HasSession = () => true;
        backlog.Capacity = null;
        backlog.Claim = (_, _) => Task.FromResult(new BacklogClaim(new BacklogLease("me", null, null, 60, DateTime.UtcNow, null, BacklogLease.Held)));
        backlog.ProjectRoot = _ => _dir.Path;
        var told = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        backlog.LeaseEnded = (_, ok, _) => told.TrySetResult(ok);
        var pty = new EndingPty(exitCode);
        backlog.Start = (_, _, _, _) =>
        {
            var process = new ManagedProcess(new ProcessModel
            {
                Id = "p-bl", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
                StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
            }, pty, onExited: processes.OnProcessExited, hasScreen: true) { DrainClock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider() };
            processes.SeedProcessForTest(process);
            process.AttachAndStartReading(null);
            return Task.FromResult(BacklogStartResult.Started("p-bl"));
        };
        var id = backlog.Add(new("a", "a", BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        await backlog.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, backlog.Store.Get(id)!.State);

        if (succeeded) Assert.Equal(BacklogService.Outcome.Done, backlog.SetLanding(id, BacklogLanding.Landed, "p-bl"));
        pty.End();
        Assert.False(processes.TryGetLiveProcess("p-bl", out _)); // its end is known
        await backlog.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Running, backlog.Store.Get(id)!.State);
        Assert.False(told.Task.IsCompleted);

        pty.LastOutputRead();
        Assert.Equal(succeeded, await told.Task.WaitAsync(TestTimeouts.Hang));
        Assert.Equal((BacklogStates.Finished, exitCode), (backlog.Store.Get(id)!.State, backlog.Store.Get(id)!.ExitCode));
    }

    /// <summary>As the daemon is wired: a finished session's terminal is ended for real, unless somebody has typed in it since it was looked at.</summary>
    [Fact]
    public async Task A_closing_item_ends_its_terminal_and_is_done_unless_somebody_has_turned_to_it()
    {
        await using var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var processes = daemon.ProcessHandlerForTests;
        var backlog = daemon.BacklogForTests;
        backlog.NudgeOnChange = false;
        var ended = new TaskCompletionSource<BacklogItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        backlog.Changed = i => { if (i.State == BacklogStates.Finished) ended.TrySetResult(i); };
        var process = new ManagedProcess(new ProcessModel
        {
            Id = "p-bl", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, new EndingPty(129), onExited: processes.OnProcessExited, hasScreen: true);
        processes.SeedProcessForTest(process);
        process.AttachAndStartReading(null);
        backlog.Store.Put(_item with
        {
            State = BacklogStates.Running, StartedAt = DateTime.UtcNow, DaemonInstanceId = backlog.InstanceId, LandingSaid = BacklogLanding.Landed,
            Close = BacklogClose.Next(null, BacklogCloseEvent.Looked, DateTime.UtcNow),
        });

        var before = backlog.CloseFactsOf!("p-bl")!;
        process.Draft.ObserveUser("a"u8);
        Assert.True(backlog.CloseFactsOf("p-bl")!.Typing);
        Assert.False(await backlog.CloseTerminal!("p-bl", before.Mark));
        process.Draft.ObserveUser([0x15]); // erased again: nothing is left to see but that somebody was there
        Assert.False(backlog.CloseFactsOf("p-bl")!.Typing);
        Assert.False(await backlog.CloseTerminal("p-bl", before.Mark));
        Assert.True(processes.TryGetLiveProcess("p-bl", out _));

        Assert.True(await backlog.CloseTerminal("p-bl", backlog.CloseFactsOf("p-bl")!.Mark));
        var item = await ended.Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(item is { Succeeded: true, ExitCode: null, Close.Step: BacklogCloseStep.Closed });
        Assert.Null(backlog.CloseFactsOf("p-bl"));
    }

    /// <summary>
    /// A server that is told to end takes the agents down with it: one started now would be killed at its start, and its item
    /// would be over (tests/Statewalk/models/checked/backlog-ending.kdl).
    /// </summary>
    [Fact]
    public async Task A_server_that_ends_starts_no_waiting_item()
    {
        await using var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var (backlog, started) = QuietBacklog(daemon);
        var id = AddTo(backlog, "a");
        var states = new List<string>();
        backlog.Changed = item => states.Add(item.State);

        daemon.RecordAndSaveOnSignal();
        await backlog.TickAsync(CancellationToken.None);

        Assert.Empty(started);
        Assert.DoesNotContain(BacklogStates.Starting, states); // not even taken and put back
        Assert.Equal((BacklogStates.Queued, 0), (backlog.Store.Get(id)!.State, backlog.Store.Get(id)!.Attempts));
    }

    [Fact]
    public async Task An_item_that_gets_ready_when_the_server_is_told_to_end_goes_back_to_the_queue_and_gives_its_task_back()
    {
        await using var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var (backlog, started) = QuietBacklog(daemon);
        var tracker = new TaskCompletionSource<BacklogClaim>(TaskCreationOptions.RunContinuationsAsynchronously);
        backlog.Claim = (_, _) => tracker.Task;
        var given = new List<bool>();
        backlog.LeaseEnded = (_, ok, _) => given.Add(ok);
        var id = AddTo(backlog, "a");
        var tick = backlog.TickAsync(CancellationToken.None);
        Assert.Equal(BacklogStates.Starting, backlog.Store.Get(id)!.State);

        daemon.RecordAndSaveOnSignal();
        tracker.SetResult(new BacklogClaim(new BacklogLease("me", null, null, 60, DateTime.UtcNow, null, BacklogLease.Held)));
        await tick.WaitAsync(TestTimeouts.Hang);

        Assert.Empty(started);
        Assert.Equal([false], given);
        Assert.Equal((BacklogStates.Queued, 0), (backlog.Store.Get(id)!.State, backlog.Store.Get(id)!.Attempts));
    }

    /// <summary>The stop came after the last look, and the session manager it took down opened no terminal any more.</summary>
    [Fact]
    public async Task A_terminal_the_ending_server_refused_is_no_failed_try()
    {
        await using var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var (backlog, _) = QuietBacklog(daemon);
        backlog.IsLive = _ => false;
        backlog.Start = (_, _, _, _) =>
        {
            daemon.RecordAndSaveOnSignal();
            return Task.FromResult(BacklogStartResult.Failed("spawn-failed: the session manager is stopping"));
        };
        var id = AddTo(backlog, "a");
        await backlog.TickAsync(CancellationToken.None);

        var item = backlog.Store.Get(id)!;
        Assert.Equal((BacklogStates.Queued, 0, null), (item.State, item.Attempts, item.ProcessId));
    }

    /// <summary>The stop calls a live upgrade off, and the backlog goes on: with what ended meanwhile, not with new work.</summary>
    [Fact]
    public async Task A_hand_over_that_a_stop_calls_off_records_what_ended_and_starts_nothing()
    {
        await using var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var (backlog, started) = QuietBacklog(daemon);
        var running = AddTo(backlog, "a");
        await backlog.TickAsync(CancellationToken.None);
        Assert.Equal([running], started);
        var waiting = AddTo(backlog, "b");
        Assert.True(await backlog.FreezeAsync(TestTimeouts.Hang));
        backlog.OnExited("p-" + running, 0);

        daemon.RecordAndSaveOnSignal();
        backlog.ResumeAfterHandover();
        await backlog.TickAsync(CancellationToken.None);

        Assert.Equal([running], started);
        Assert.Equal((BacklogStates.Finished, 0), (backlog.Store.Get(running)!.State, backlog.Store.Get(running)!.ExitCode));
        Assert.Equal(BacklogStates.Queued, backlog.Store.Get(waiting)!.State);
    }

    /// <summary>A daemon's own backlog that ticks only when told to, and starts nothing real.</summary>
    private (BacklogService Backlog, List<string> Started) QuietBacklog(BeagleTerm.SessionServer.SessionServer daemon)
    {
        var backlog = daemon.BacklogForTests;
        var started = new List<string>();
        backlog.NudgeOnChange = false;
        backlog.HasSession = () => true;
        backlog.IsLive = _ => true;
        backlog.Capacity = null;
        backlog.Claim = null;
        backlog.ProjectRoot = _ => _dir.Path;
        backlog.Worktrees = null;
        backlog.Start = (item, _, _, _) =>
        {
            started.Add(item.Id);
            return Task.FromResult(BacklogStartResult.Started("p-" + item.Id));
        };
        return (backlog, started);
    }

    private static string AddTo(BacklogService backlog, string project) =>
        backlog.Add(new(project, project, BacklogAgents.Claude, "do it", null, null, BacklogPriority.Normal, null, null, null)).Item!.Id;

    /// <summary>Says that its program has ended while its output is still open.</summary>
    private sealed class EndingPty(int exitCode) : IPtyConnection
    {
        private readonly OpenStream _output = new();
        private volatile bool _ended;
        public Stream ReaderStream => _output;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => exitCode;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => _ended;
        public void End()
        {
            _ended = true;
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(typeof(PtyExitedEventArgs),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                binder: null, args: [exitCode], culture: null)!);
        }
        public void LastOutputRead() => _output.Close();
        public void Kill()
        {
            if (!_ended) End();
            _output.Close();
        }
        public void Resize(int c, int r) { }
        public void Dispose() => _output.Close();
    }

    private sealed class OpenStream : Stream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Close() => _closed.TrySetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) { await _closed.Task.WaitAsync(ct); return 0; }
        public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
        public override void Write(byte[] b, int o, int c) { }
    }

    private sealed class EndedPty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => true;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }
}
