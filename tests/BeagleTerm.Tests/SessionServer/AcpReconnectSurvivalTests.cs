using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// The tmux contract for <c>/acp</c>, end to end against a real (mock) agent process.
///
/// <para>
/// <c>AcpRpcHandler.CleanupClient</c> used to call <c>_acp.CloseSession</c> for every session a
/// disconnecting client owned, so a GUI reload, a page refresh or a VPN blip killed the running
/// agent — while the PTY sessions and PTY processes on the same daemon survived by design,
/// because those paths detach instead. These tests pin the corrected behaviour at the level a
/// user experiences it: drop the connection, come back on a new one, find the agent still there
/// with everything it said while you were gone.
/// </para>
/// <para>
/// The agent is <c>Fixtures/mock-acp.js</c> — the same fixture the lifecycle tests use — so this
/// exercises the real handler, a real <c>AcpService</c> and a real child process, and skips
/// rather than lying when node is unavailable (see the testing rule in AGENTS.md: infra tests
/// must never silently pass).
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class AcpReconnectSurvivalTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9107);
        await _server.StartLocalAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    /// <summary>One client connection, disposable so a test can drop it the way a GUI does.</summary>
    private sealed class Conn : IAsyncDisposable
    {
        public required NetworkStream Stream { get; init; }
        public required StreamReader Reader { get; init; }
        public required StreamWriter Writer { get; init; }

    /// <summary>
        /// Notifications read while waiting for a reply, kept rather than discarded.
        ///
        /// <para>
        /// Load bearing: <c>acp.input</c> only replies when the TURN ENDS
        /// (<c>AcpService.SendMessageAsync</c> awaits <c>session/prompt</c>), so every delta and
        /// the idle arrive BEFORE its response. A reader that skipped past them to find the reply
        /// would throw away the very output the test is about and then hang waiting for it again.
        /// </para>
        /// </summary>
        public List<JsonElement> Notifications { get; } = [];

        public ValueTask DisposeAsync()
        {
            Writer.Dispose();
            Reader.Dispose();
            Stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<Conn> ConnectAsync()
    {
        var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        return new Conn
        {
            Stream = stream,
            Reader = new StreamReader(stream, leaveOpen: true),
            Writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true },
        };
    }

    [SkippableFact]
    public async Task Close_FailedKillReturnsError_AndRetryAcknowledgesOnlyAfterExit()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        await using var client = await ConnectAsync();
        var created = await RequestAsync(client, "acp.create", new
        {
            sessionId = "strict-close", command, cwd = AppContext.BaseDirectory
        });
        Assert.False(created.TryGetProperty("error", out _));
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var service = GetPrivate<AcpService>(handler, "_acp");
        var sessions = GetPrivate<System.Collections.IDictionary>(service, "_sessions");
        var session = sessions["strict-close"]!;
        var connection = (AcpConnection)session.GetType().GetProperty("Connection")!.GetValue(session)!;
        using var process = System.Diagnostics.Process.GetProcessById(connection.Pid);
        connection.KillFaultHookForTest = () => throw new System.ComponentModel.Win32Exception("private kill detail");
        try
        {
            var failed = await RequestAsync(client, "acp.close", new { sessionId = "strict-close" });
            Assert.Equal("Internal error", failed.GetProperty("error").GetProperty("message").GetString());
            Assert.False(failed.TryGetProperty("result", out _));
            Assert.True(service.HasSession("strict-close"));
            Assert.False(process.HasExited);
            var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");
            Assert.True(journal.TryGet("strict-close", out var entry));
            Assert.Null(entry.ExitedAt);
        }
        finally { connection.KillFaultHookForTest = null; }

        var closed = await RequestAsync(client, "acp.close", new { sessionId = "strict-close" });
        Assert.True(closed.GetProperty("result").GetProperty("closed").GetBoolean());
        Assert.True(process.HasExited);
        Assert.False(service.HasSession("strict-close"));
    }

    private static T GetPrivate<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateCreate_LeavesLiveAgentOwnerAndTranscriptIntact(bool sameClient)
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        // The live chat has a writer of its own besides the agent: after acp.created the daemon re-reads the chat's
        // place (git status) in the background and journals acp.placeChanged when it differs from the git-less place
        // acp.created carried. Under a real git that lands whenever git answers — CI saw it land between the snapshot
        // below and the comparison, the transcript one line longer for a reason that had nothing to do with the
        // duplicate create. So git here answers when the test says, and the snapshot is taken after that push.
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var gitStatus = new TaskCompletionSource<GitCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Places = new ChatPlaces(
            (cwd, _) => new RepoIdentity(RepoIdentityStates.Repo, Root: cwd, MainRoot: cwd, Branch: "main"),
            runGit: (_, _, _) => gitStatus.Task, budget: TestTimeouts.Hang, gitEnabled: true);
        await using var owner = await ConnectAsync();
        await using var other = await ConnectAsync();
        var created = await RequestAsync(owner, "acp.create", new
        {
            sessionId = "duplicate-live", command, cwd = AppContext.BaseDirectory,
        });
        Assert.False(created.TryGetProperty("error", out _));
        await ReadUntilAsync(owner, "acp.configOptions");
        gitStatus.SetResult(new GitCommandResult { ExitCode = 0, Stdout = "? untracked.txt\n", Stderr = "" });
        await ReadUntilAsync(owner, "acp.placeChanged");
        var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");
        Assert.True(journal.TryGet("duplicate-live", out var original));
        var summary = original.Summarize();
        var ownerId = original.OwnerClientId;
        var store = GetPrivate<TranscriptStore>(journal, "_store");
        await store.FlushAsync();
        var bytes = await File.ReadAllBytesAsync(store.PathFor("acp", "duplicate-live"));

        var refused = await RequestAsync(sameClient ? owner : other, "acp.create", new
        {
            sessionId = "duplicate-live", command, cwd = AppContext.BaseDirectory,
            correlationId = "duplicate-correlation",
        });

        Assert.Equal(JsonRpcProtocol.InvalidParams, refused.GetProperty("error").GetProperty("code").GetInt32());
        Assert.True(journal.TryGet("duplicate-live", out var current));
        Assert.Same(original, current);
        Assert.Equal(summary, current.Summarize());
        Assert.Equal(ownerId, current.OwnerClientId);
        await store.FlushAsync();
        Assert.Equal(bytes, await File.ReadAllBytesAsync(store.PathFor("acp", "duplicate-live")));
        var accepted = await RequestAsync(owner, "acp.input", new { sessionId = "duplicate-live", content = "still-owned" });
        Assert.False(accepted.TryGetProperty("error", out _));
        Assert.Contains(Deltas(await ReadUntilAsync(owner, "acp.idle")), d => d.Contains("still-owned", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task RecoveredCreate_ResumesProviderSessionAndReleasesHistoryAfterCreated()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        await using var owner = await ConnectAsync();
        await RequestAsync(owner, "acp.create", new
        {
            sessionId = "resume-source", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(owner, "acp.input", new { sessionId = "resume-source", content = "resume-history" });
        await ReadUntilAsync(owner, "acp.idle");
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");
        Assert.True(journal.TryGet("resume-source", out var source));
        var providerId = source.AgentSessionId;
        Assert.NotNull(providerId);
        var store = GetPrivate<TranscriptStore>(journal, "_store");
        store.Reset("acp", "recovered-resume", new TranscriptHeader
        {
            Command = command, Cwd = AppContext.BaseDirectory,
            AgentSessionId = providerId, DaemonInstanceId = "previous-daemon",
        }, ["old-daemon-transcript"]);
        await store.FlushAsync();
        Assert.Equal(1, journal.RecoverFromStore(TestTimeouts.Hang));
        await using var resumed = await ConnectAsync();

        var response = await RequestAsync(resumed, "acp.create", new
        {
            sessionId = "recovered-resume", command, cwd = AppContext.BaseDirectory,
            resumeAgentSessionId = providerId, correlationId = "resume-correlation",
        });

        Assert.False(response.TryGetProperty("error", out _));
        var notifications = await ReadUntilAsync(resumed, "acp.delta");
        Assert.Equal("acp.created", notifications[0].GetProperty("method").GetString());
        Assert.Contains(Deltas(notifications), d => d.Contains("resume-history", StringComparison.Ordinal));
        Assert.True(journal.TryGet("recovered-resume", out var current));
        Assert.False(current.Recovered);
        Assert.Equal(providerId, current.AgentSessionId);
        Assert.Equal(providerId, (await store.LoadAsync("acp", "recovered-resume"))!.Header.AgentSessionId);
    }

    // ---- honest resume: a continuation only after a proven session/load ------------------------------------

    /// <summary>A ledger that recorded <paramref name="conversation"/> as cut off mid-turn by a replace, read by this daemon.</summary>
    internal static BeagleTerm.SessionServer.Shutdown.ShutdownLedger CutOffMidTurn(string conversation, string dir)
    {
        var path = Path.Combine(dir, BeagleTerm.SessionServer.Shutdown.ShutdownLedger.FileName);
        new BeagleTerm.SessionServer.Shutdown.ShutdownLedger(path, "previous-daemon") { AutoRestart = true, ExtraNoRerun = "" }
            .Record(BeagleTerm.SessionServer.Shutdown.ShutdownPlanner.ActionReplace,
            [
                new BeagleTerm.SessionServer.Shutdown.LedgerTerminal(
                    BeagleTerm.SessionServer.Shutdown.LedgerKinds.ChatId(BeagleTerm.SessionServer.Shutdown.LedgerKinds.Acp, "cut-chat"),
                    BeagleTerm.SessionServer.ActivityClassifier.Working, BeagleTerm.SessionServer.Shutdown.LedgerKinds.Acp, null)
                {
                    Kind = BeagleTerm.SessionServer.Shutdown.LedgerKinds.Acp,
                    ConversationKey = BeagleTerm.SessionServer.Shutdown.LedgerKinds.Conversation(BeagleTerm.SessionServer.Shutdown.LedgerKinds.Acp, conversation),
                },
            ]);
        return new BeagleTerm.SessionServer.Shutdown.ShutdownLedger(path, "this-daemon") { AutoRestart = true, ExtraNoRerun = "" };
    }

    private static async Task ReadUntilDeltaAsync(Conn conn, string text)
    {
        if (Deltas(conn.Notifications).Any(d => d.Contains(text, StringComparison.Ordinal))) return;
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (!el.TryGetProperty("method", out _) || IsProgress(el)) continue;
            conn.Notifications.Add(el);
            if (Deltas([el]).Any(d => d.Contains(text, StringComparison.Ordinal))) return;
        }
    }

    private static JsonElement CreatedOf(IEnumerable<JsonElement> stream) =>
        stream.First(e => e.GetProperty("method").GetString() == "acp.created").GetProperty("params");

    /// <summary>
    /// A chat a replace cut off mid-turn whose agent cannot take the conversation back (session/load refused) comes back
    /// as a fresh session: the daemon says so (<c>contextRestored: false</c>) and does NOT tell the fresh agent to
    /// "continue what you were doing" — it has nothing to continue, and would invent something.
    /// </summary>
    [SkippableFact]
    public async Task ARefusedResume_IsReportedFresh_AndIsNotToldToContinue()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        using var temp = TestTempDir.Create("honest-resume");
        var dir = temp.Path;
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        handler.Ledger = CutOffMidTurn("gone-provider", dir);
        await using var conn = await ConnectAsync();

        var response = await RequestAsync(conn, "acp.create", new
        {
            sessionId = "fresh-instead", command, cwd = AppContext.BaseDirectory,
            resumeAgentSessionId = "gone-provider", correlationId = "fresh-correlation",
        });

        Assert.False(response.TryGetProperty("error", out _));
        var created = CreatedOf(await ReadUntilAsync(conn, "acp.created"));
        Assert.False(created.GetProperty("contextRestored").GetBoolean());
        Assert.False(created.TryGetProperty("continued", out var sent) && sent.ValueKind == JsonValueKind.String);
        // Taken all the same: the record was this chat's, and a later resume must not find it.
        Assert.Null(handler.Ledger.Peek(BeagleTerm.SessionServer.Shutdown.LedgerKinds.ChatId(BeagleTerm.SessionServer.Shutdown.LedgerKinds.Acp, "cut-chat")));
    }

    /// <summary>
    /// The same chat whose agent DID take its conversation back is told to continue (the continuation is its first
    /// prompt, and <c>contextRestored: true</c>) — unless the window says the user turned auto-continue off.
    /// </summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task AProvenResume_IsToldToContinue_UnlessTheUserTurnedItOff(bool? autoContinue)
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        using var temp = TestTempDir.Create("honest-resume");
        var dir = temp.Path;
        await using var owner = await ConnectAsync();
        var source = $"proven-source-{autoContinue}";
        await RequestAsync(owner, "acp.create", new { sessionId = source, command, cwd = AppContext.BaseDirectory });
        await RequestAsync(owner, "acp.input", new { sessionId = source, content = "proven-history" });
        await ReadUntilAsync(owner, "acp.idle");
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");
        Assert.True(journal.TryGet(source, out var entry));
        var providerId = entry.AgentSessionId!;
        handler.Ledger = CutOffMidTurn(providerId, dir);
        await using var resumed = await ConnectAsync();

        var response = await RequestAsync(resumed, "acp.create", new
        {
            sessionId = $"proven-resume-{autoContinue}", command, cwd = AppContext.BaseDirectory,
            resumeAgentSessionId = providerId, correlationId = "proven-correlation", autoContinue,
        });

        Assert.False(response.TryGetProperty("error", out _));
        var created = CreatedOf(await ReadUntilAsync(resumed, "acp.created"));
        Assert.True(created.GetProperty("contextRestored").GetBoolean());
        if (autoContinue == false)
        {
            Assert.False(created.TryGetProperty("continued", out var sent) && sent.ValueKind == JsonValueKind.String);
        }
        else
        {
            Assert.Contains("Continue what you were doing", created.GetProperty("continued").GetString());
            // Sent as the first prompt of the resumed conversation: the mock echoes it in its answer. (The load's own
            // "history is in" idle comes first, so this reads past it to the echo.)
            await ReadUntilDeltaAsync(resumed, "Continue what you were doing");
        }
    }

    /// <summary>A page that reloads while a cut-off chat is being restarted is not told that it comes back by itself: that would start a second agent.</summary>
    [SkippableFact]
    public async Task ACutOffChat_DoesNotComeBackByItself_WhileARestartOfItIsUnderWay()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        using var temp = TestTempDir.Create("restart-under-way");
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");
        var store = GetPrivate<TranscriptStore>(journal, "_store");
        store.Reset("acp", "cut-chat", new TranscriptHeader
        {
            Command = command, Cwd = AppContext.BaseDirectory, DaemonInstanceId = "previous-daemon",
        }, [JsonRpcProtocol.SerializeNotification("acp.delta", new { sessionId = "cut-chat", content = "old-history" })]);
        await store.FlushAsync();
        Assert.Equal(1, journal.RecoverFromStore(TestTimeouts.Hang));
        handler.Ledger = CutOffMidTurn("cut-conversation", temp.Path);
        await using var page = await ConnectAsync();
        await using var starter = await ConnectAsync();
        Assert.True(await ComesBackAsync());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.CreateReservedForTest = () =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(TestTimeouts.Hang);
        };
        var create = RequestAsync(starter, "acp.create", new
        {
            sessionId = "cut-chat-again", command, cwd = AppContext.BaseDirectory,
            resumeAgentSessionId = "cut-conversation", adoptQueueOf = "cut-chat",
        });
        try
        {
            await entered.Task.WaitAsync(TestTimeouts.Hang);
            Assert.False(await ComesBackAsync());
        }
        finally
        {
            handler.CreateReservedForTest = null;
            release.TrySetResult();
            await create.WaitAsync(TestTimeouts.Hang);
        }

        async Task<bool> ComesBackAsync()
        {
            page.Notifications.Clear();
            var attached = await RequestAsync(page, "acp.attach", new { sessionId = "cut-chat" });
            Assert.False(attached.TryGetProperty("error", out _));
            var statement = (await ReadUntilAsync(page, "acp.attached"))
                .Last(e => e.GetProperty("method").GetString() == "acp.attached").GetProperty("params");
            return statement.TryGetProperty("continuable", out var c) && c.ValueKind == JsonValueKind.Object;
        }
    }

    private async Task<JsonElement> RequestAsync(Conn conn, string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        await conn.Writer.WriteLineAsync(parameters is null
            ? JsonRpcProtocol.SerializeRequest(id, method)
            : JsonRpcProtocol.SerializeRequest(id, method, parameters));

        // Buffer, never discard, anything that interleaves with the reply — see Conn.Notifications.
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (el.TryGetProperty("id", out var replyId) && replyId.GetInt32() == id)
                return el;
            if (el.TryGetProperty("method", out _) && !IsProgress(el)) conn.Notifications.Add(el);
        }
    }

    private sealed class FailedResponseWriter(CancellationTokenSource cancellation, bool cancel)
        : StreamWriter(new MemoryStream())
    {
        public bool Attempted { get; private set; }

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            Attempted = true;
            if (!cancel) return Task.FromException(new IOException("Injected response transport failure"));
            cancellation.Cancel();
            return Task.FromCanceled(cancellation.Token);
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveredCreate_FailedResponseRetainsLiveSessionAndCompleteReplay(bool cancel)
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");
        var store = GetPrivate<TranscriptStore>(journal, "_store");
        store.Reset("acp", "failed-response", new TranscriptHeader
        {
            Command = command, Cwd = AppContext.BaseDirectory, DaemonInstanceId = "previous-daemon",
        }, ["old-daemon-transcript"]);
        await store.FlushAsync();
        Assert.Equal(1, journal.RecoverFromStore(TestTimeouts.Hang));
        using var cancellation = new CancellationTokenSource();
        var writer = new FailedResponseWriter(cancellation, cancel);
        await using var creator = new ServerClient(new StreamReader(new MemoryStream()), writer);
        var clients = GetPrivate<System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>>(_server, "_clients");
        clients[creator.Id] = creator;
        try
        {
            var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(701, "acp.create", new
            {
                sessionId = "failed-response", correlationId = "lost-response",
                command, cwd = AppContext.BaseDirectory, initialPrompt = "/permission",
            }))!;
            await handler.HandleAsync("acp.create", creator, request, cancellation.Token).WaitAsync(TestTimeouts.Hang);

            Assert.True(writer.Attempted);
            Assert.True(GetPrivate<AcpService>(handler, "_acp").HasSession("failed-response"));
            Assert.True(journal.TryGet("failed-response", out var entry));
            Assert.False(entry.Recovered);
            Assert.Null(entry.ExitedAt);
            Assert.Null(journal.OwnerOf("failed-response"));
            Assert.True(handler.IsAnnouncedForTest("failed-response"));
            var stored = await store.LoadAsync("acp", "failed-response");
            Assert.NotNull(stored);
            // The recovered conversation stays on disk; the new session's lines follow it.
            Assert.Equal("old-daemon-transcript", stored.Lines[0]);
            var methods = stored.Lines.Skip(1).Select(line => JsonDocument.Parse(line).RootElement.GetProperty("method").GetString()).ToList();
            Assert.Equal("acp.created", methods[0]);
            Assert.Contains("acp.configOptions", methods);

            await using var attached = await ConnectAsync();
            var response = await RequestAsync(attached, "acp.attach", new
            {
                sessionId = "failed-response", correlationId = "new-reader",
            });
            Assert.False(response.TryGetProperty("error", out _));
            var replay = await ReadUntilAsync(attached, "acp.attached");
            Assert.Equal("acp.created", replay[0].GetProperty("method").GetString());
            Assert.Equal("new-reader", replay[0].GetProperty("params").GetProperty("correlationId").GetString());
            Assert.Contains(replay, message => message.GetProperty("method").GetString() == "acp.configOptions");
            var permissionId = PermissionRequestId(await ReadUntilAsync(attached, "acp.permissionRequest"));
            var answered = await RequestAsync(attached, "acp.permissionResponse", new
            {
                sessionId = "failed-response", requestId = permissionId, optionId = "allow",
            });
            Assert.False(answered.TryGetProperty("error", out _));
            await ReadUntilAsync(attached, "acp.idle");
            attached.Notifications.Clear();
            var accepted = await RequestAsync(attached, "acp.input", new { sessionId = "failed-response", content = "still-alive" });
            Assert.False(accepted.TryGetProperty("error", out _));
            Assert.Contains(Deltas(await ReadUntilAsync(attached, "acp.idle")), d => d.Contains("still-alive", StringComparison.Ordinal));
        }
        finally { clients.TryRemove(creator.Id, out _); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttachDuringCreate_IsRejectedWithoutChangingOwner_OnSuccessOrFailure(bool succeed)
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");
        var store = GetPrivate<TranscriptStore>(journal, "_store");
        store.Reset("acp", "reserved-attach", new TranscriptHeader
        {
            Command = command, Cwd = AppContext.BaseDirectory, DaemonInstanceId = "previous-daemon",
        }, [JsonRpcProtocol.SerializeNotification("acp.delta", new { sessionId = "reserved-attach", content = "old-history" })]);
        await store.FlushAsync();
        Assert.Equal(1, journal.RecoverFromStore(TestTimeouts.Hang));
        Assert.True(journal.TryGet("reserved-attach", out var recovered));
        await using var owner = await ConnectAsync();
        await using var other = await ConnectAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.CreateReservedForTest = async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TestTimeouts.Hang);
            if (!succeed) throw new InvalidOperationException("Injected handshake failure");
        };
        var create = RequestAsync(owner, "acp.create", new
        {
            sessionId = "reserved-attach", command, cwd = AppContext.BaseDirectory,
        });
        AgentSessionEntry? reserved = null;
        string? ownerId = null;
        try
        {
            await entered.Task.WaitAsync(TestTimeouts.Hang);
            Assert.True(journal.TryGet("reserved-attach", out reserved));
            ownerId = reserved.OwnerClientId;
            var refused = await RequestAsync(other, "acp.attach", new { sessionId = "reserved-attach" });
            Assert.Equal(JsonRpcProtocol.InvalidParams, refused.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Contains("still being created", refused.GetProperty("error").GetProperty("message").GetString());
            Assert.Same(reserved, GetJournalEntry());
            Assert.Equal(ownerId, journal.OwnerOf("reserved-attach"));
            Assert.False(handler.IsAnnouncedForTest("reserved-attach"));
            Assert.Empty(other.Notifications);
        }
        finally
        {
            handler.CreateReservedForTest = null;
            release.TrySetResult();
            await create.WaitAsync(TestTimeouts.Hang);
        }
        Assert.Equal(succeed, (await create).TryGetProperty("result", out _));
        Assert.Same(succeed ? reserved : recovered, GetJournalEntry());
        Assert.Equal(succeed ? ownerId : null, journal.OwnerOf("reserved-attach"));
        // After a successful create the owner holds it live, so the second client has to name
        // the holder it displaces; after a failed one nobody holds the recovered entry.
        var attached = await RequestAsync(other, "acp.attach",
            new { sessionId = "reserved-attach", takeover = succeed ? ownerId : null });
        Assert.False(attached.TryGetProperty("error", out _));
        await ReadUntilAsync(other, "acp.attached");

        AgentSessionEntry GetJournalEntry()
        {
            Assert.True(journal.TryGet("reserved-attach", out var current));
            return current;
        }
    }

    /**
     * A create whose cleanup stop fails used to leave the reservation forever: CloseSessionAsync
     * throwing skipped RollbackCreate, so attach answered "still being created" and the id could
     * never be created again, and the stop's error REPLACED the failure the user came for.
     * Rollback now runs whether or not the stop worked, and the original error is what answers.
     */
    [SkippableFact]
    public async Task CreateFailure_WithFailingCleanupStop_ReleasesReservation_AndKeepsTheOriginalError()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var service = GetPrivate<AcpService>(handler, "_acp");
        var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");
        await using var client = await ConnectAsync();

        handler.AfterCreateForTest = () => throw new AcpUserFacingException("the agent refused the session");
        service.StopFailureForTest = _ => throw new InvalidOperationException("stop wedged");
        try
        {
            var reply = await RequestAsync(client, "acp.create", new
            {
                sessionId = "cleanup-fail", command, cwd = AppContext.BaseDirectory,
            });

            // The ORIGINAL failure, not the cleanup's InvalidOperationException.
            Assert.Equal("the agent refused the session",
                reply.GetProperty("error").GetProperty("message").GetString());
            // Reservation released: nothing reserved, nothing owned, and a fresh create under
            // the same id is accepted rather than refused as a duplicate.
            Assert.False(journal.TryGet("cleanup-fail", out _));
            Assert.Null(journal.OwnerOf("cleanup-fail"));
        }
        finally
        {
            handler.AfterCreateForTest = null;
            service.StopFailureForTest = null;
        }

        var retry = await RequestAsync(client, "acp.create", new
        {
            sessionId = "cleanup-fail", command, cwd = AppContext.BaseDirectory,
        });
        Assert.False(retry.TryGetProperty("error", out _));
        await ReadUntilAsync(client, "acp.created");
    }

    /// <summary>
    /// Every notification seen on this connection up to and including <paramref name="method"/>,
    /// drawing on what earlier reads already buffered before going back to the socket.
    /// </summary>
    private static bool IsProgress(JsonElement e)
        => e.TryGetProperty("method", out var m) && m.GetString() == "$/progress";

    /// <summary>
    /// Drops a client the way a dead GUI does and waits until the daemon has RELEASED
    /// <paramref name="sessionId"/>. The daemon learns of the drop when its read loop sees EOF and
    /// releases after a bounded drain, neither synchronous with the dispose; until then the dead
    /// client is still the live holder and an immediate <c>acp.attach</c> is refused as held
    /// elsewhere — correctly, but not what these tests are about. Under full-suite load that window
    /// was wide enough to fail them.
    /// </summary>
    private async Task DropAndAwaitReleaseAsync(Conn conn, string sessionId)
    {
        await conn.DisposeAsync();
        var journal = GetPrivate<AgentSessionJournal>(GetPrivate<AcpRpcHandler>(_server, "_acpHandler"), "_journal");
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (journal.OwnerOf(sessionId) is not null)
        {
            Assert.True(DateTime.UtcNow < deadline, $"the daemon never released '{sessionId}' after its client dropped");
            await Task.Delay(25);
        }
    }

    private static async Task<List<JsonElement>> ReadUntilAsync(
        Conn conn, string method)
    {
        static bool Is(JsonElement e, string m)
            => e.TryGetProperty("method", out var x) && x.GetString() == m;

        if (conn.Notifications.Any(e => Is(e, method)))
            return conn.Notifications;

        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (!el.TryGetProperty("method", out _)) continue;
            // $/progress heartbeats are emitted for every in-flight request; they are protocol
            // noise here and must not displace the ordering assertions on real notifications.
            if (IsProgress(el)) continue;
            conn.Notifications.Add(el);
            if (Is(el, method)) return conn.Notifications;
        }
    }

    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;

        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"),
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            p.WaitForExit(5000);
            if (!p.HasExited || p.ExitCode != 0) return null;
        }
        catch { return null; }

        return $"node {script}";
    }

    [SkippableFact]
    public async Task AnAgentSurvivesTheDisconnectOfTheClientThatStartedIt()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        var created = await RequestAsync(first, "acp.create", new
        {
            sessionId = "survive-1",
            correlationId = "corr-1",
            command,
            cwd = AppContext.BaseDirectory,
        });
        Assert.False(created.TryGetProperty("error", out _), "create must succeed");

        // The GUI goes away — a reload, a crash, a dropped VPN. This is the moment that used to
        // kill the agent. The daemon learns of it when its read loop sees EOF and releases after
        // a bounded drain, neither synchronous with the dispose: wait for the release on the same
        // budget every other drop in this class gets (a 5s poll here failed under suite load).
        await DropAndAwaitReleaseAsync(first, "survive-1");

        await using var second = await ConnectAsync();
        var listed = await RequestAsync(second, "acp.list");
        var session = Assert.Single(listed.GetProperty("result").GetProperty("sessions").EnumerateArray(),
            s => s.GetProperty("sessionId").GetString() == "survive-1");
        Assert.False(session.GetProperty("attached").GetBoolean(), "it must be detached, not owned by a dead client");
        Assert.False(session.GetProperty("exited").GetBoolean(), "the agent must still be running");
    }

    [SkippableFact]
    public async Task ReattachingReplaysWhatTheAgentSaidWhileTheGuiWasGone()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        await RequestAsync(first, "acp.create", new
        {
            sessionId = "replay-1",
            correlationId = "corr-1",
            command,
            cwd = AppContext.BaseDirectory,
        });

        // Ask something, wait until the agent has actually begun answering, then vanish mid-turn.
        // Waiting for the first delta is what makes this deterministic rather than a race with
        // the daemon's read loop: it proves the prompt was dispatched, so the rest of the turn is
        // guaranteed to be produced with nobody listening.
        await first.Writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(
            Interlocked.Increment(ref _requestId), "acp.input",
            new { sessionId = "replay-1", content = "while-away" }));
        await ReadUntilAsync(first, "acp.delta");
        await DropAndAwaitReleaseAsync(first, "replay-1");

        var second = await ConnectAsync();
        var attached = await RequestAsync(second, "acp.attach", new
        {
            sessionId = "replay-1",
            correlationId = "corr-2",
        });
        Assert.False(attached.TryGetProperty("error", out _), "attach must succeed");

        // created first, bound to THIS attach's correlation id, then the backlog — the frontend
        // drops notifications for a session it has not been told about, so the order is load
        // bearing, not cosmetic.
        var stream = await ReadUntilAsync(second, "acp.idle");
        var methods = stream
            .Where(e => e.TryGetProperty("method", out _))
            .Select(e => e.GetProperty("method").GetString()!)
            .ToList();

        Assert.Equal("acp.created", methods[0]);
        Assert.Equal("corr-2", stream[0].GetProperty("params").GetProperty("correlationId").GetString());

        var deltas = stream
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "acp.delta")
            .Select(e => e.GetProperty("params").GetProperty("content").GetString() ?? "")
            .ToList();
        Assert.Contains(deltas, d => d.Contains("while-away", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task AReattachedSessionAcceptsInputAgain()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        await RequestAsync(first, "acp.create", new
        {
            sessionId = "usable-1",
            correlationId = "corr-1",
            command,
            cwd = AppContext.BaseDirectory,
        });
        await DropAndAwaitReleaseAsync(first, "usable-1");

        var second = await ConnectAsync();
        await RequestAsync(second, "acp.attach", new { sessionId = "usable-1", correlationId = "corr-2" });

        // Surviving is only half of it — a restored chat the user cannot type into is a
        // screenshot, not a session.
        var sent = await RequestAsync(second, "acp.input",
            new { sessionId = "usable-1", content = "after-reattach" });
        Assert.False(sent.TryGetProperty("error", out _), "input must reach the reattached agent");

        var stream = await ReadUntilAsync(second, "acp.idle");
        var deltas = stream
            .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "acp.delta")
            .Select(e => e.GetProperty("params").GetProperty("content").GetString() ?? "")
            .ToList();
        Assert.Contains(deltas, d => d.Contains("after-reattach", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AttachingASessionThatDoesNotExist_ReportsNotFound()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;

        var response = await RequestAsync(conn, "acp.attach", new { sessionId = "never-existed" });

        Assert.True(response.TryGetProperty("error", out var error));
        // The typed "no such session": the one answer a client may act on by forgetting.
        Assert.Equal(JsonRpcProtocol.SessionGone, error.GetProperty("code").GetInt32());
        Assert.Contains("not found", error.GetProperty("message").GetString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AttachingWithoutASessionId_ReportsInvalidParams()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;

        var response = await RequestAsync(conn, "acp.attach", new { });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Contains("sessionId", error.GetProperty("message").GetString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListingWithNoSessions_AnswersWithAnEmptyList()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;

        var response = await RequestAsync(conn, "acp.list");

        Assert.Empty(response.GetProperty("result").GetProperty("sessions").EnumerateArray());
    }

    // --- A turn must never hold the request chain ---------------------------------------------
    // Every acp.* request for a session is dispatched on one serial chain. acp.input used to
    // await the whole turn before replying, and a turn blocks for as long as a permission prompt
    // goes unanswered — so the permission reply, the abort and the close all queued behind the
    // very turn they were needed to unblock. The first turn (from acp.create) was fired without
    // awaiting, which is why this only ever bit the SECOND prompt and looked intermittent.

    private static string PermissionRequestId(IEnumerable<JsonElement> stream)
    {
        var req = stream.First(e => e.TryGetProperty("method", out var m) && m.GetString() == "acp.permissionRequest");
        var raw = req.GetProperty("params").GetProperty("request").GetString()!;
        return JsonDocument.Parse(raw).RootElement.GetProperty("requestId").GetString()!;
    }

    /// <summary>
    /// The conversation as a chat renders it: the user's turns (<c>user_message_chunk</c> updates)
    /// and the agent's (<c>acp.delta</c>), in order, each run of chunks joined into one turn. An
    /// <c>acp.idle</c> ends a turn, as it ends the streaming message in the chat.
    /// </summary>
    private static List<string> Turns(IEnumerable<JsonElement> stream)
    {
        var turns = new List<string>();
        var ended = true;
        void Add(string who, string text)
        {
            if (!ended && turns[^1].StartsWith(who, StringComparison.Ordinal)) turns[^1] += text;
            else turns.Add(who + text);
            ended = false;
        }
        foreach (var e in stream)
        {
            if (!e.TryGetProperty("method", out var m)) continue;
            if (m.GetString() == "acp.idle") { ended = true; continue; }
            var p = e.GetProperty("params");
            if (m.GetString() == "acp.delta") Add("agent: ", p.GetProperty("content").GetString() ?? "");
            else if (m.GetString() == "acp.update" && p.GetProperty("kind").GetString() == "user_message_chunk")
                Add("user: ", p.GetProperty("update").GetProperty("content").GetProperty("text").GetString() ?? "");
        }
        return turns;
    }

    /// <summary>
    /// A resumed conversation shows both sides, and each turn once. The agent replays the history
    /// on <c>session/load</c> as <c>user_message_chunk</c> + <c>agent_message_chunk</c> (agy 1.5.30
    /// does exactly this; the mock copies it), and the daemon forwards the user's side with the
    /// rest. The prompts typed into a live chat are recorded in the host's transcript as the same
    /// update — never sent back to the window that typed them, which already shows them — so a
    /// reattach replays the user's turns too, where they were asked, and a resumed chat's reattach
    /// replays what the agent replayed, without the host adding a second copy.
    /// </summary>
    [SkippableFact]
    public async Task AResumedConversation_ShowsBothSidesOnce_AndAReattachReplaysTheUsersTurns()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        var expected = new List<string> { "user: first-turn", "agent: Echo: first-turn", "user: second-turn", "agent: Echo: second-turn" };

        await using var owner = await ConnectAsync();
        await RequestAsync(owner, "acp.create", new { sessionId = "two-turns", command, cwd = AppContext.BaseDirectory });
        var live = new List<JsonElement>();
        foreach (var prompt in new[] { "first-turn", "second-turn" })
        {
            await RequestAsync(owner, "acp.input", new { sessionId = "two-turns", content = prompt });
            live.AddRange(await ReadUntilAsync(owner, "acp.idle"));
            owner.Notifications.Clear();
        }
        // Live, the window that typed the prompts gets only the agent's side.
        Assert.Equal(["agent: Echo: first-turn", "agent: Echo: second-turn"], Turns(live));

        var journal = GetPrivate<AgentSessionJournal>(GetPrivate<AcpRpcHandler>(_server, "_acpHandler"), "_journal");
        Assert.True(journal.TryGet("two-turns", out var source));
        var providerId = source.AgentSessionId!;

        // A reattach replays both sides, in order.
        await DropAndAwaitReleaseAsync(owner, "two-turns");
        await using (var again = await ConnectAsync())
        {
            await RequestAsync(again, "acp.attach", new { sessionId = "two-turns", correlationId = "reattach-1" });
            Assert.Equal(expected, Turns(await ReadUntilAsync(again, "acp.attached")));
        }

        // Resumed: the agent's own replay, both sides, once.
        await using var resumed = await ConnectAsync();
        await RequestAsync(resumed, "acp.create", new
        {
            sessionId = "two-turns-resumed", command, cwd = AppContext.BaseDirectory,
            resumeAgentSessionId = providerId, correlationId = "resume-1",
        });
        Assert.Equal(expected, Turns(await ReadUntilAsync(resumed, "acp.idle")));

        // ...and a reattach of the resumed chat replays it once more, not twice.
        await DropAndAwaitReleaseAsync(resumed, "two-turns-resumed");
        await using var third = await ConnectAsync();
        await RequestAsync(third, "acp.attach", new { sessionId = "two-turns-resumed", correlationId = "reattach-2" });
        Assert.Equal(expected, Turns(await ReadUntilAsync(third, "acp.attached")));
    }

    private static List<string> Deltas(IEnumerable<JsonElement> stream) => stream
        .Where(e => e.TryGetProperty("method", out var m) && m.GetString() == "acp.delta")
        .Select(e => e.GetProperty("params").GetProperty("content").GetString() ?? "")
        .ToList();

    [SkippableFact]
    public async Task APermissionAskedByASecondTurn_CanBeAnsweredWhileThatTurnIsRunning()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        await RequestAsync(conn, "acp.create", new
        {
            sessionId = "perm-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });

        // The request that carries the prompt is answered when the agent ACCEPTS it, not when
        // the turn ends — the turn is about to block on us.
        var accepted = await RequestAsync(conn, "acp.input", new { sessionId = "perm-1", content = "/permission" });
        Assert.False(accepted.TryGetProperty("error", out _), "input must be accepted, not awaited to the end");

        var requestId = PermissionRequestId(await ReadUntilAsync(conn, "acp.permissionRequest"));

        // This is the request that used to queue behind acp.input forever.
        var answered = await RequestAsync(conn, "acp.permissionResponse",
            new { sessionId = "perm-1", requestId, optionId = "allow" });
        Assert.False(answered.TryGetProperty("error", out _), "the answer must be delivered");

        var stream = await ReadUntilAsync(conn, "acp.idle");
        // The mock reports the reply's outcome ("ok" for any non-error reply) — see mock-acp.js.
        Assert.Contains(Deltas(stream), d => d.Contains("PERMISSION: ok", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task AbortWhileATurnIsBlockedOnAPermission_EndsTheTurn()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        await RequestAsync(conn, "acp.create", new
        {
            sessionId = "abort-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(conn, "acp.input", new { sessionId = "abort-1", content = "/permission" });
        await ReadUntilAsync(conn, "acp.permissionRequest");

        var aborted = await RequestAsync(conn, "acp.abort", new { sessionId = "abort-1" });
        Assert.False(aborted.TryGetProperty("error", out _));

        // The released permission lets the mock finish its turn; idle proves the chain moved.
        await ReadUntilAsync(conn, "acp.idle");
    }

    [SkippableFact]
    public async Task ASecondPromptWhileOneIsRunning_IsRefusedWithoutDisturbingTheFirst()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        await RequestAsync(conn, "acp.create", new
        {
            sessionId = "busy-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(conn, "acp.input", new { sessionId = "busy-1", content = "/permission" });
        var requestId = PermissionRequestId(await ReadUntilAsync(conn, "acp.permissionRequest"));

        var refused = await RequestAsync(conn, "acp.input", new { sessionId = "busy-1", content = "second" });
        Assert.True(refused.TryGetProperty("error", out var error), "ACP allows one prompt per session");
        Assert.Contains("still answering", error.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        await RequestAsync(conn, "acp.permissionResponse", new { sessionId = "busy-1", requestId, optionId = "allow" });
        var stream = await ReadUntilAsync(conn, "acp.idle");
        Assert.DoesNotContain(Deltas(stream), d => d.Contains("Echo: second", StringComparison.Ordinal));

        // And the session is free again once the first turn ended.
        var next = await RequestAsync(conn, "acp.input", new { sessionId = "busy-1", content = "third" });
        Assert.False(next.TryGetProperty("error", out _));
    }

    [SkippableFact]
    public async Task AnsweringAPermissionThatIsNoLongerWaiting_IsAnError()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        await RequestAsync(conn, "acp.create", new
        {
            sessionId = "stale-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(conn, "acp.input", new { sessionId = "stale-1", content = "/permission" });
        var requestId = PermissionRequestId(await ReadUntilAsync(conn, "acp.permissionRequest"));
        await RequestAsync(conn, "acp.permissionResponse", new { sessionId = "stale-1", requestId, optionId = "allow" });
        await ReadUntilAsync(conn, "acp.idle");

        // A second click on a prompt already answered: the chat has dismissed its dialog, and
        // "ok" would tell it something happened when nothing did.
        var again = await RequestAsync(conn, "acp.permissionResponse", new { sessionId = "stale-1", requestId, optionId = "allow" });
        Assert.True(again.TryGetProperty("error", out var error));
        Assert.Contains("no longer waiting", error.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    // --- Reattach restates what is live ---------------------------------------------------------
    // The replay is history: a permission request in it was answered long ago, an idle in it
    // ended a turn that may since have restarted. acp.attached, after the replay, is the one
    // statement of the present — whether a turn is running, and which prompts still wait.

    [SkippableFact]
    public async Task ReattachingMidTurn_RestatesTheOpenPermissionAndTheRunningTurn()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        await RequestAsync(first, "acp.create", new
        {
            sessionId = "live-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(first, "acp.input", new { sessionId = "live-1", content = "/permission" });
        var requestId = PermissionRequestId(await ReadUntilAsync(first, "acp.permissionRequest"));
        await DropAndAwaitReleaseAsync(first, "live-1");

        var second = await ConnectAsync();
        await using var secondLifetime = second;
        await RequestAsync(second, "acp.attach", new { sessionId = "live-1", correlationId = "corr-2" });
        var stream = await ReadUntilAsync(second, "acp.attached");

        var attached = stream.Last(e => e.GetProperty("method").GetString() == "acp.attached").GetProperty("params");
        Assert.Equal("corr-2", attached.GetProperty("correlationId").GetString());
        Assert.True(attached.GetProperty("busy").GetBoolean(), "the turn is still blocked on the prompt");
        Assert.Contains(requestId, attached.GetProperty("pendingPermissionIds").EnumerateArray().Select(e => e.GetString()));

        // The replayed request precedes it — history first, then the present.
        var order = stream.Select(e => e.GetProperty("method").GetString()).ToList();
        Assert.True(order.IndexOf("acp.permissionRequest") < order.IndexOf("acp.attached"));

        // And the new owner can answer it.
        var answered = await RequestAsync(second, "acp.permissionResponse", new { sessionId = "live-1", requestId, optionId = "allow" });
        Assert.False(answered.TryGetProperty("error", out _));
        await ReadUntilAsync(second, "acp.idle");
    }

    [SkippableFact]
    public async Task ReattachingAnIdleSession_ReportsNothingPending()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var first = await ConnectAsync();
        await RequestAsync(first, "acp.create", new
        {
            sessionId = "idle-1", correlationId = "corr-1", command, cwd = AppContext.BaseDirectory,
        });
        await RequestAsync(first, "acp.input", new { sessionId = "idle-1", content = "/permission" });
        var requestId = PermissionRequestId(await ReadUntilAsync(first, "acp.permissionRequest"));
        await RequestAsync(first, "acp.permissionResponse", new { sessionId = "idle-1", requestId, optionId = "allow" });
        await ReadUntilAsync(first, "acp.idle");
        await DropAndAwaitReleaseAsync(first, "idle-1");

        var second = await ConnectAsync();
        await using var secondLifetime = second;
        await RequestAsync(second, "acp.attach", new { sessionId = "idle-1", correlationId = "corr-2" });
        var stream = await ReadUntilAsync(second, "acp.attached");

        // The answered prompt is replayed (it is history) but not restated as live.
        Assert.Contains(stream, e => e.GetProperty("method").GetString() == "acp.permissionRequest");
        var attached = stream.Last(e => e.GetProperty("method").GetString() == "acp.attached").GetProperty("params");
        Assert.False(attached.GetProperty("busy").GetBoolean());
        Assert.Empty(attached.GetProperty("pendingPermissionIds").EnumerateArray());
    }

    [SkippableFact]
    public async Task AnAgentThatDiesDuringItsHandshake_ReportsAUserFacingError()
    {
        // `node -e "process.exit(3)"` exits before answering initialize — the shape of a CLI
        // that is installed but broken. The error names nothing about the host.
        Skip.If(MockAcpCommand() is null, "Node is unavailable");

        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        var created = await RequestAsync(conn, "acp.create", new
        {
            sessionId = "dead-1", correlationId = "corr-1",
            command = "node -e process.exit(3)", cwd = AppContext.BaseDirectory,
        });

        Assert.True(created.TryGetProperty("error", out _), "the handshake must fail rather than hang");
        var listed = await RequestAsync(conn, "acp.list");
        Assert.DoesNotContain(listed.GetProperty("result").GetProperty("sessions").EnumerateArray(),
            s => s.GetProperty("sessionId").GetString() == "dead-1");
    }

    [SkippableFact]
    public async Task ACommandThatDoesNotExist_IsNamedInTheError()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        var created = await RequestAsync(conn, "acp.create", new
        {
            sessionId = "missing-1", correlationId = "corr-1",
            command = "no-such-acp-agent-xyz", cwd = AppContext.BaseDirectory,
        });

        Assert.True(created.TryGetProperty("error", out var error));
        // The command is the user's own text: naming it is the entire message.
        Assert.Contains("no-such-acp-agent-xyz", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWorkingDirectoryThatDoesNotExist_IsNamedInTheError()
    {
        var conn = await ConnectAsync();
        await using var connLifetime = conn;
        var missing = Path.Combine(AppContext.BaseDirectory, "no-such-dir-" + Guid.NewGuid().ToString("N"));
        var created = await RequestAsync(conn, "acp.create", new
        {
            sessionId = "nodir-1", correlationId = "corr-1", command = "node", cwd = missing,
        });

        Assert.True(created.TryGetProperty("error", out var error));
        Assert.Contains("does not exist", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }
}
