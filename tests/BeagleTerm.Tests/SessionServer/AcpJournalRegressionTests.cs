using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

public sealed class AcpJournalRegressionTests : IAsyncLifetime
{
    private readonly TestTempDir _temp = TestTempDir.Create("acp-journal");
    private string _root => _temp.File("root");
    private TranscriptStore _store = null!;
    private AcpRpcHandler _handler = null!;
    private AgentSessionJournal _journal = null!;
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();

    public Task InitializeAsync()
    {
        _store = new TranscriptStore(_root);
        _handler = new AcpRpcHandler(_clients, _store);
        _journal = (AgentSessionJournal)typeof(AcpRpcHandler)
            .GetField("_journal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_handler)!;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _handler.DisposeAsync();
        foreach (var client in _clients.Values) await client.DisposeAsync();
        // Drain the writer BEFORE disposing the store. TranscriptStore.DisposeAsync waits at most
        // 5s for its queue and then returns with the writer still going; the writer opens, appends
        // to and closes the file once per line, and ConcurrentSendsToOneSession queues 1,600 lines
        // on one transcript. On a loaded Windows runner that outlasted the 5s, and Directory.Delete
        // met the writer's own open FileStream: "The process cannot access the file
        // '9414886b….jsonl'" (sha256 of "chain") after every assertion had passed.
        try { await _store.FlushAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            // A test that disposed the store itself, or a control failure the flush reports: the
            // writer has still drained everything queued before the flush, which is all we need.
        }
        await _store.DisposeAsync();
        // A Windows scanner can hold a just-closed file for a moment: TestTempDir retries, then leaves
        // it to the run root's removal rather than fail a test about ACP delivery on it.
        _temp.Dispose();
    }

    private ServerClient Client(out MemoryStream output)
    {
        output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        _clients[client.Id] = client;
        return client;
    }

    private Task Create(ServerClient client, int id = 1) => _handler.HandleAsync("acp.create", client,
        JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, "acp.create", new
        {
            sessionId = "s", correlationId = $"corr-{id}", command = "no-such-acp-agent-regression",
            cwd = AppContext.BaseDirectory, resumeAgentSessionId = "provider-session",
        }))!, CancellationToken.None);

    private static JsonElement Reply(MemoryStream output, int id = 1) =>
        Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Single(message => message.TryGetProperty("id", out var value) && value.GetInt32() == id);

    private void SendGated(string content)
        => _handler.SurfaceForTest.SendGated("s", "acp.delta", new { sessionId = "s", content });

    /// <summary>The tail of session "s"'s send chain, if it has one.</summary>
    private Task? Chain() => _handler.SurfaceForTest.SendChainForTest("s");

    [Theory]
    [InlineData("owner")]
    [InlineData("foreign")]
    [InlineData("detached")]
    public async Task DuplicateCreate_PreservesExistingOwnerTranscriptAndGate(string caller)
    {
        var owner = Client(out var ownerOutput);
        var other = Client(out var otherOutput);
        var entry = _journal.ReserveCreate("s", owner.Id, "original-command", "original-cwd", out _)!;
        _journal.CommitCreate(entry, "original-provider");
        _handler.MarkCreatedForTest("s");
        _journal.RecordAndResolveOwner("s", "original-transcript");
        if (caller == "detached") _journal.DetachClient(owner.Id);
        var before = entry.Summarize();
        var previousOwner = entry.OwnerClientId;
        await _store.FlushAsync();
        var bytes = await File.ReadAllBytesAsync(_store.PathFor("acp", "s"));

        await Create(caller == "owner" ? owner : other);

        Assert.Equal(JsonRpcProtocol.InvalidParams,
            Reply(caller == "owner" ? ownerOutput : otherOutput).GetProperty("error").GetProperty("code").GetInt32());
        Assert.True(_journal.TryGet("s", out var current));
        Assert.Same(entry, current);
        Assert.Equal(before, current.Summarize());
        Assert.Equal(previousOwner, current.OwnerClientId);
        Assert.True(_handler.IsAnnouncedForTest("s"));
        await _store.FlushAsync();
        Assert.Equal(bytes, await File.ReadAllBytesAsync(_store.PathFor("acp", "s")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentCreate_RejectsDuplicateWithoutChangingInFlightRegistration(bool sameClient)
    {
        var owner = Client(out var ownerOutput);
        var other = Client(out var otherOutput);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _handler.CreateReservedForTest = async () =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            throw new InvalidOperationException("Injected handshake failure");
        };
        var first = Create(owner);
        try
        {
            await entered.Task.WaitAsync(TestTimeouts.Hang);
            Assert.True(_journal.TryGet("s", out var reserved));
            reserved.Record("first-handshake");
            await Create(sameClient ? owner : other, 2).WaitAsync(TestTimeouts.Hang);
            Assert.Equal(JsonRpcProtocol.InvalidParams,
                Reply(sameClient ? ownerOutput : otherOutput, 2).GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(1, calls);
            Assert.True(_journal.TryGet("s", out var current));
            Assert.Same(reserved, current);
            Assert.Equal(owner.Id, current.OwnerClientId);
            Assert.Equal(1, current.Summarize().BufferedNotifications);
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(TestTimeouts.Hang);
        }
        Assert.True(Reply(ownerOutput).TryGetProperty("error", out _));
        Assert.False(_journal.TryGet("s", out _));
        Assert.Null(await _store.LoadAsync("acp", "s"));
    }

    private async Task<AgentSessionEntry> Recover()
    {
        _store.Reset("acp", "s", new TranscriptHeader
        {
            Command = "original-command", Cwd = "original-cwd",
            DaemonInstanceId = "previous-daemon", AgentSessionId = "provider-session",
        }, ["recovered-transcript"]);
        await _store.FlushAsync();
        Assert.Equal(1, _journal.RecoverFromStore(TestTimeouts.Hang));
        Assert.True(_journal.TryGet("s", out var recovered));
        return recovered;
    }

    [Fact]
    public async Task RecoveredCreate_FailedHandshakeRestoresOriginalJournalAndFile()
    {
        var client = Client(out var output);
        var recovered = await Recover();
        recovered.Attach(client.Id);
        var summary = recovered.Summarize();
        var bytes = await File.ReadAllBytesAsync(_store.PathFor("acp", "s"));

        await Create(client);

        Assert.True(Reply(output).TryGetProperty("error", out _));
        Assert.True(_journal.TryGet("s", out var current));
        Assert.Same(recovered, current);
        Assert.Equal(summary, current.Summarize());
        Assert.Equal(client.Id, current.OwnerClientId);
        await _store.FlushAsync();
        Assert.Equal(bytes, await File.ReadAllBytesAsync(_store.PathFor("acp", "s")));
    }

    /// <summary>
    /// The commit used to RESET the file to the new entry's lines, so restarting a recovered chat
    /// erased the conversation it continued. The recorded lines stay, the new ones follow them.
    /// </summary>
    [Fact]
    public async Task RecoveredCreate_CommitAppendsAfterTheRecoveredTranscript_KeepsProviderId()
    {
        var recovered = await Recover();
        var entry = _journal.ReserveCreate("s", "owner", "new-command", "new-cwd", out var previous);
        Assert.NotNull(entry);
        Assert.Same(recovered, previous);
        entry.Record("handshake-event");
        Assert.Equal(new[] { "recovered-transcript" }, (await _store.LoadAsync("acp", "s"))!.Lines);

        _journal.CommitCreate(entry, "provider-session");
        entry.Record("live-event");

        var stored = await _store.LoadAsync("acp", "s");
        Assert.Equal("provider-session", stored!.Header.AgentSessionId);
        Assert.Equal("new-command", stored.Header.Command);
        Assert.Equal(new[] { "recovered-transcript", "handshake-event", "live-event" }, stored.Lines);
        Assert.False(entry.Recovered);
        Assert.Null(entry.ExitedAt);
    }

    [Fact]
    public async Task RecoveredCreate_RejectsForeignOwnerWithoutReplacingEntry()
    {
        var recovered = await Recover();
        recovered.Attach("owner");
        Assert.Null(_journal.ReserveCreate("s", "foreign", null, null, out _));
        Assert.True(_journal.TryGet("s", out var current));
        Assert.Same(recovered, current);
        Assert.Equal("owner", current.OwnerClientId);
    }

    [Fact]
    public async Task RecoveredCreate_RejectedCommitCanRestoreOriginalJournalAndFile()
    {
        var recovered = await Recover();
        var bytes = await File.ReadAllBytesAsync(_store.PathFor("acp", "s"));
        var entry = _journal.ReserveCreate("s", "owner", "new-command", "new-cwd", out var previous);
        Assert.NotNull(entry);
        await _store.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => _journal.CommitCreate(entry, "new-provider"));
        _journal.RollbackCreate(entry, previous);

        Assert.True(_journal.TryGet("s", out var current));
        Assert.Same(recovered, current);
        Assert.Null(entry.Persist);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(_store.PathFor("acp", "s")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReservedCreate_AttachIsRejectedUntilCommitOrRollback(bool commit)
    {
        var recovered = await Recover();
        _journal.Attach("s", "owner");
        var entry = _journal.ReserveCreate("s", "owner", "command", "cwd", out var previous);
        Assert.NotNull(entry);
        Assert.Null(_journal.Attach("s", "owner"));
        Assert.Null(_journal.Attach("s", "other"));
        Assert.Equal("owner", _journal.OwnerOf("s"));
        Assert.Equal("owner", recovered.OwnerClientId);

        if (commit) _journal.CommitCreate(entry, "provider");
        else _journal.RollbackCreate(entry, previous);

        var attached = _journal.Attach("s", "other");
        Assert.Same(commit ? entry : recovered, attached);
        Assert.Equal("other", _journal.OwnerOf("s"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReservedCreate_DetachSurvivesRollback(bool disconnect)
    {
        var recovered = await Recover();
        _journal.Attach("s", "owner");
        var entry = _journal.ReserveCreate("s", "owner", null, null, out var previous);
        Assert.NotNull(entry);

        if (disconnect) _journal.DetachClient("owner");
        else _journal.Detach("s", "owner");
        _journal.RollbackCreate(entry, previous);

        Assert.Null(_journal.OwnerOf("s"));
        Assert.Same(recovered, _journal.Attach("s", "other"));
        Assert.Equal("other", _journal.OwnerOf("s"));
    }

    private sealed class BlockedWriter(MemoryStream output) : StreamWriter(output, new UTF8Encoding(false))
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            await base.WriteLineAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task ExitDuringDrain_FollowsHeldAndQueuedNotificationsAndRetainsPendingSendChain()
    {
        var output = new MemoryStream();
        var writer = new BlockedWriter(output) { AutoFlush = true };
        var client = new ServerClient(new StreamReader(new MemoryStream()), writer);
        _clients[client.Id] = client;
        var entry = _journal.Register("s", client.Id, null, null);
        SendGated("A1");
        SendGated("A2");
        entry.Persist = line =>
        {
            if (!line.Contains("A1", StringComparison.Ordinal)) return Task.CompletedTask;
            SendGated("B");
            _handler.SimulateAgentExitedForTest("s");
            return Task.CompletedTask;
        };
        Task? tail = null;
        try
        {
            _handler.MarkCreatedForTest("s");
            Assert.True(writer.Entered.Task.IsCompleted);
            tail = Chain();
            Assert.NotNull(tail);
            Assert.False(tail.IsCompleted);
            Assert.False(_handler.IsAnnouncedForTest("s"));
            Assert.NotNull(entry.ExitedAt);
        }
        finally
        {
            writer.Release.TrySetResult();
            if (tail is not null) await tail.WaitAsync(TestTimeouts.Hang);
        }
        Assert.Equal(new[] { "A1", "A2", "B", "acp.exited" }, Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(NotificationContent));

        // The record has them in the same order. (An attach before this would have taken the queued ones over: what is
        // queued for an earlier attach is dropped, because the new one replays it.)
        entry.Attach(client.Id);
        long cursor = 0;
        Assert.Equal(new[] { "A1", "A2", "B", "acp.exited" }, entry.TakeReplayBatch(entry.LastAttach, ref cursor)!.Select(NotificationContent));
    }

    private static string? NotificationContent(string line)
    {
        using var json = JsonDocument.Parse(line);
        var message = json.RootElement;
        return message.GetProperty("params").TryGetProperty("content", out var content)
            ? content.GetString() : message.GetProperty("method").GetString();
    }

    [Fact]
    public async Task LateOutputAfterExitDrain_PersistsAndSendsWithoutReannouncing()
    {
        var client = Client(out var output);
        var entry = _journal.Register("s", client.Id, null, null);
        _handler.MarkCreatedForTest("s");
        SendGated("before-exit");
        _handler.SimulateAgentExitedForTest("s");
        if (Chain() is { } exitTail) await exitTail.WaitAsync(TestTimeouts.Hang);
        Assert.False(_handler.IsAnnouncedForTest("s"));

        // The exit drain has returned before the stdout reader delivers this chunk.
        SendGated("late-buffered-output");

        if (Chain() is { } lateTail) await lateTail.WaitAsync(TestTimeouts.Hang);
        var expected = new[] { "before-exit", "acp.exited", "late-buffered-output" };
        Assert.False(_handler.IsAnnouncedForTest("s"));
        Assert.NotNull(entry.ExitedAt);
        Assert.Equal(expected, Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(NotificationContent));
        entry.Attach(client.Id);
        long cursor = 0;
        Assert.Equal(expected, entry.TakeReplayBatch(entry.LastAttach, ref cursor)!.Select(NotificationContent));
        Assert.Equal(expected, (await _store.LoadAsync("acp", "s"))!.Lines.Select(NotificationContent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateOutput_UnknownOrForgottenIdDoesNotLeakIntoNewCreate(bool forgotten)
    {
        var client = Client(out var output);
        if (forgotten)
        {
            _journal.Register("s", client.Id, null, null);
            _handler.MarkCreatedForTest("s");
            _handler.SimulateAgentExitedForTest("s");
            if (Chain() is { } exitTail) await exitTail.WaitAsync(TestTimeouts.Hang);
            await _journal.ForgetAsync("s");
            output.SetLength(0);
            output.Position = 0;
        }
        SendGated("obsolete-output");
        Assert.False(_handler.SurfaceForTest.HasPendingForTest("s"));
        Assert.Empty(output.ToArray());
        Assert.Null(await _store.LoadAsync("acp", "s"));

        var fresh = _journal.ReserveCreate("s", client.Id, null, null, out _);
        Assert.NotNull(fresh);
        SendGated("new-handshake");
        Assert.Empty(output.ToArray());
        Assert.Equal(0, fresh.Summarize().BufferedNotifications);
        Assert.False(_handler.IsAnnouncedForTest("s"));
        _journal.CommitCreate(fresh, "new-provider");
        _handler.MarkCreatedForTest("s");
        await Chain()!.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(new[] { "new-handshake" }, Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(NotificationContent));
        Assert.Equal(new[] { "new-handshake" }, (await _store.LoadAsync("acp", "s"))!.Lines.Select(NotificationContent));
    }

    [Fact]
    public async Task LateOutput_AfterFailedResumeDoesNotChangeRecoveredJournal()
    {
        var recovered = await Recover();
        var summary = recovered.Summarize();
        var reserved = _journal.ReserveCreate("s", "owner", null, null, out var previous);
        Assert.NotNull(reserved);
        _handler.SimulateAgentExitedForTest("s");
        _journal.RollbackCreate(reserved, previous);

        SendGated("failed-agent-buffered-output");

        Assert.Equal(summary, recovered.Summarize());
        Assert.Equal(new[] { "recovered-transcript" }, (await _store.LoadAsync("acp", "s"))!.Lines);
        Assert.False(_handler.SurfaceForTest.HasPendingForTest("s"));
        Assert.False(_handler.IsAnnouncedForTest("s"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExit_SaysWhyAndWhatToStartOver_AndWhetherTheServerTookItAlong(bool stopping)
    {
        var client = Client(out var output);
        _journal.Register("s", client.Id, "opencode", "/src");
        _handler.MarkCreatedForTest("s");
        _store.DaemonStopping = stopping;

        _handler.SimulateAgentExitedForTest("s", 3);

        if (Chain() is { } tail) await tail.WaitAsync(TestTimeouts.Hang);
        using var exit = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Single());
        var said = exit.RootElement.GetProperty("params");
        Assert.Equal(3, said.GetProperty("exitCode").GetInt32());
        Assert.Equal("opencode", said.GetProperty("command").GetString());
        Assert.Equal("/src", said.GetProperty("cwd").GetString());
        Assert.Equal(stopping, said.TryGetProperty("serverStopping", out var flag) && flag.ValueKind == JsonValueKind.True);
    }

    [Fact]
    public async Task ExitBeforeCreated_DrainsHeldNotificationsAndKeepsCreateCorrelation()
    {
        var client = Client(out var output);
        _journal.Register("s", client.Id, null, null);
        _handler.SurfaceForTest.SetCreatingCorrelationForTest("s", "handshake-correlation");
        SendGated("held");

        _handler.SimulateAgentExitedForTest("s");

        if (Chain() is { } tail) await tail.WaitAsync(TestTimeouts.Hang);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { "held", "acp.exited" }, lines.Select(NotificationContent));
        using var exit = JsonDocument.Parse(lines[1]);
        Assert.Equal("handshake-correlation", exit.RootElement.GetProperty("params").GetProperty("correlationId").GetString());
        Assert.False(_handler.IsAnnouncedForTest("s"));
    }

    [Fact]
    public async Task MarkCreated_ConcurrentAndReentrantNotificationsStayBehindHeldBatch()
    {
        var client = Client(out var output);
        var entry = _journal.Register("s", client.Id, null, null);
        SendGated("A1");
        SendGated("A2");
        var producerFinished = false;
        Task? producer = null;
        entry.Persist = line =>
        {
            if (!line.Contains("A1", StringComparison.Ordinal)) return Task.CompletedTask;
            // A producer on another thread must finish without waiting for the drain's lock.
            producer = Task.Run(() => SendGated("B"));
            producerFinished = producer.Wait(TestTimeouts.Hang);
            SendGated("C");
            return Task.CompletedTask;
        };

        _handler.MarkCreatedForTest("s");
        if (producer is not null) await producer.WaitAsync(TestTimeouts.Hang);
        await Chain()!.WaitAsync(TestTimeouts.Hang);
        Assert.True(producerFinished, "The drain must not hold a lock across notification delivery");
        entry.Attach(client.Id);
        long cursor = 0;
        var replay = entry.TakeReplayBatch(entry.LastAttach, ref cursor)!;
        static string? Content(string line) => JsonDocument.Parse(line).RootElement
            .GetProperty("params").GetProperty("content").GetString();
        Assert.Equal(new[] { "A1", "A2", "B", "C" }, replay.Select(Content));
        Assert.Equal(new[] { "A1", "A2", "B", "C" }, Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Content));
    }

    /// <summary>
    /// Attaches are serialised per (client, session) by the dispatcher, so a "replay already in
    /// flight" for the SAME client is never a replay still running — it is one an earlier attach
    /// opened and abandoned (its handler failed between the claim and the drain). That branch
    /// answered without an <c>acp.created</c> for the retry's correlation id, so the chat stayed
    /// on "Starting…", and left the replay window open, so every live notification after it was
    /// buffered and never sent. A retried attach is announced under its own id, replays, states
    /// what is live, and closes the window.
    /// </summary>
    [Fact]
    public async Task AnAttachAfterAnAbandonedReplay_IsAnnouncedReplayedAndReopensLiveDelivery()
    {
        var client = Client(out var output);
        _handler.SeedAttachedJournalSessionForTest("s", client.Id);
        _handler.MarkCreatedForTest("s");
        _journal.DetachClient(client.Id);
        _journal.RecordAndResolveOwner("s",
            JsonRpcProtocol.SerializeNotification("acp.delta", new { sessionId = "s", content = "history" }));
        // The abandoned attempt: claimed, window opened, never drained.
        _journal.Attach("s", client.Id);

        await _handler.HandleAsync("acp.attach", client, JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(7, "acp.attach", new { sessionId = "s", correlationId = "corr-retry" }))!,
            CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        _handler.SendToOwnerForTest("s", "acp.delta", new { sessionId = "s", content = "live" });

        var methods = await WaitForLinesAsync(output, lines => lines.Any(l => l.Contains("\"live\"", StringComparison.Ordinal)));
        var created = methods.FindIndex(l => l.Contains("acp.created", StringComparison.Ordinal)
                                             && l.Contains("corr-retry", StringComparison.Ordinal));
        Assert.True(created >= 0, "the retry must be announced under its own correlation id");
        var history = methods.FindIndex(l => l.Contains("\"history\"", StringComparison.Ordinal));
        var attached = methods.FindIndex(l => l.Contains("acp.attached", StringComparison.Ordinal));
        var live = methods.FindIndex(l => l.Contains("\"live\"", StringComparison.Ordinal));
        Assert.True(created < history && history < attached && attached < live,
            string.Join("\n", methods));
    }

    /// <summary>
    /// The closing <c>acp.attached</c> is the one statement of what is live, and the chat treats
    /// what precedes it as history. It was written after the replay window had closed, so a live
    /// notification raised in between went straight out on the send chain and overtook it: a live
    /// idle arriving first was taken for history, then <c>attached{busy:true}</c> put the spinner
    /// back up for a turn that had already ended. It is written inside the window now, and what
    /// arrived meanwhile follows it.
    /// </summary>
    [Fact]
    public async Task ALiveNotificationRaisedAsTheReplayEnds_FollowsTheClosingAttached()
    {
        var client = Client(out var output);
        _handler.SeedAttachedJournalSessionForTest("s", client.Id);
        _handler.MarkCreatedForTest("s");
        _journal.DetachClient(client.Id);
        _journal.RecordAndResolveOwner("s",
            JsonRpcProtocol.SerializeNotification("acp.delta", new { sessionId = "s", content = "history" }));
        _handler.SurfaceForTest.BeforeAttachedForTest = sessionId =>
            _handler.SendToOwnerForTest(sessionId, "acp.idle", new { sessionId });

        await _handler.HandleAsync("acp.attach", client, JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(9, "acp.attach", new { sessionId = "s", correlationId = "c" }))!,
            CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        var lines = await WaitForLinesAsync(output, ls => ls.Any(l => l.Contains("acp.idle", StringComparison.Ordinal)));
        var attached = lines.FindIndex(l => l.Contains("acp.attached", StringComparison.Ordinal));
        var idle = lines.FindIndex(l => l.Contains("acp.idle", StringComparison.Ordinal));
        Assert.True(attached >= 0 && attached < idle, string.Join("\n", lines));
        Assert.Equal(1, lines.Count(l => l.Contains("acp.idle", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A notice (a turn's fold, the queue, a settled question) is not in the transcript and went to whoever held the
    /// chat, on the send chain: raised during an attach it reached the window ahead of <c>acp.created</c>, before the
    /// chat was bound, or ahead of the statement that then told an older state. Before the statement it is dropped,
    /// because the statement tells it.
    /// </summary>
    [Fact]
    public async Task ANoticeRaisedWhileTheAttachReplays_IsLeftToTheClosingAttached()
    {
        var output = new HookedStream();
        output.OnLine["acp.created"] = () => _handler.SurfaceForTest.SendUnjournaled("s", "acp.queue", new { sessionId = "s", n = "early" });

        var lines = await AttachAsync(output, "history");

        Assert.Equal(["acp.created", "history", "acp.attached"], lines.Skip(1).Select(NoticeName));
        // The window is closed again: the next one goes out at once.
        _handler.SurfaceForTest.SendUnjournaled("s", "acp.queue", new { sessionId = "s", n = "later" });
        lines = await WaitForLinesAsync(output, ls => ls.Any(l => l.Contains("later", StringComparison.Ordinal)));
        Assert.DoesNotContain(lines, l => l.Contains("early", StringComparison.Ordinal));
    }

    /// <summary>What is raised while the closing statement goes out is not in it: it follows, in the order raised.</summary>
    [Fact]
    public async Task NoticesRaisedWhileTheStatementGoesOut_FollowIt_InOrderWithTheRecordedOnes()
    {
        var output = new HookedStream();
        output.OnLine["acp.attached"] = () =>
        {
            var surface = _handler.SurfaceForTest;
            surface.SendUnjournaled("s", "acp.queue", new { sessionId = "s", n = 1 });
            SendGated("one");
            SendGated("two");
            surface.Announce("s", "acp.permissionResolved", new { sessionId = "s", n = 2 });
            surface.SendUnjournaled("s", "acp.turnFold", new { sessionId = "s", n = 3 });
            SendGated("three");
        };

        var lines = await AttachAsync(output, "history");

        Assert.Equal(["acp.created", "history", "acp.attached", "acp.queue", "one", "two", "acp.permissionResolved", "acp.turnFold", "three"],
            lines.Skip(1).Select(NoticeName));
    }

    /// <summary>
    /// A window that goes away while the statement is written takes what was held with it: the next attach states how
    /// things stand, and an old notice behind that statement would undo it.
    /// </summary>
    [Fact]
    public async Task ANoticeHeldForAnAttachThatEnded_IsNotSentToTheNextOne()
    {
        var first = new HookedStream();
        var client = Client(first);
        first.OnLine["acp.attached"] = () =>
        {
            _handler.SurfaceForTest.SendUnjournaled("s", "acp.queue", new { sessionId = "s", n = "old" });
            _journal.DetachClient(client.Id);
        };
        await AttachAsync(first, "history", client);
        Assert.DoesNotContain(await WaitForLinesAsync(first, _ => true), l => l.Contains("old", StringComparison.Ordinal));

        var lines = await AttachAsync(new HookedStream(), history: null);
        Assert.Equal(["acp.created", "history", "acp.attached"], lines.Skip(1).Select(NoticeName));
    }

    /// <summary>
    /// A window that reloads attaches again on the connection it had. The line being written to it goes out before the
    /// attach is answered: behind <c>acp.created</c> the chat would show it, and once more from the transcript. A line
    /// still queued comes from the transcript only.
    /// </summary>
    [Fact]
    public async Task WhatWasOnItsWayWhenTheWindowAttachesAgain_IsShownOnce()
    {
        var output = new HookedStream();
        var client = HolderWithTwoLinesOnTheirWay(output, out var release);

        var attach = StartAttach(client);
        Assert.False(attach.IsCompleted);
        release.SetResult();
        await attach.WaitAsync(TestTimeouts.Hang);
        if (Chain() is { } tail) await tail.WaitAsync(TestTimeouts.Hang);

        var lines = await WaitForLinesAsync(output, _ => true);
        Assert.Equal("first", NoticeName(lines[0]));
        Assert.Equal(["acp.created", "first", "second", "acp.attached"], lines.Skip(2).Select(NoticeName));
    }

    /// <summary>
    /// A window that attaches while another client's write is stuck is answered at once (that write may take its whole
    /// send timeout), and what was queued for the other client is not written any more. When the first client takes the
    /// chat back, it waits for its own stuck line and then has the rest from the transcript, once.
    /// </summary>
    [Fact]
    public async Task ATakeover_DoesNotWaitForTheOtherWindowsLines_AndNoLineIsShownTwice()
    {
        var output = new HookedStream();
        var first = HolderWithTwoLinesOnTheirWay(output, out var release);
        _journal.DetachClient(first.Id);

        var otherOutput = new HookedStream();
        var other = Client(otherOutput);
        await StartAttach(other).WaitAsync(TestTimeouts.Hang);
        var otherLines = await WaitForLinesAsync(otherOutput, _ => true);
        Assert.Equal(["acp.created", "first", "second", "acp.attached"], otherLines.Skip(1).Select(NoticeName));

        var back = StartAttach(first, takeover: other.Id);
        Assert.False(back.IsCompleted);
        release.SetResult();
        await back.WaitAsync(TestTimeouts.Hang);
        if (Chain() is { } tail) await tail.WaitAsync(TestTimeouts.Hang);

        var lines = await WaitForLinesAsync(output, _ => true);
        Assert.Equal("first", NoticeName(lines[0]));
        Assert.Equal(["acp.created", "first", "second", "acp.attached"], lines.Skip(2).Select(NoticeName));
    }

    /// <summary>The same when the exited sweep has put a recovered entry in the chat's place in between.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // and the chat closed after that: the journal has no entry left to ask
    public async Task ALineQueuedBeforeTheExitedSweep_IsNotShownAgain_AfterTheNextAttach(bool closed)
    {
        var first = HolderWithTwoLinesOnTheirWay(new HookedStream(), out var release);
        _journal.DetachClient(first.Id);
        var output = new HookedStream();
        var client = Client(output);
        await StartAttach(client).WaitAsync(TestTimeouts.Hang);
        SendGated("third"); // behind the other client's stuck write

        _journal.MarkExited("s");
        Assert.Equal(1, _journal.PruneExited(DateTime.UtcNow.AddMinutes(1)));
        await StartAttach(client).WaitAsync(TestTimeouts.Hang);
        if (closed) await _journal.ForgetAsync("s").WaitAsync(TestTimeouts.Hang);
        release.SetResult();
        if (Chain() is { } tail) await tail.WaitAsync(TestTimeouts.Hang);

        var lines = await WaitForLinesAsync(output, _ => true);
        Assert.Equal(["acp.created", "first", "second", "acp.attached"], lines.Skip(1).Take(4).Select(NoticeName));
        Assert.Equal(["acp.created", "first", "second", "third", "acp.attached"], lines.Skip(6).Select(NoticeName));
    }

    /// <summary>The sweep leaves a chat alone while an attach is being answered from it: what comes then is held there.</summary>
    [Fact]
    public void TheExitedSweep_WaitsForAnAttachToBeAnswered()
    {
        _journal.Register("s", "first", null, null);
        _journal.MarkExited("s");
        var entry = _journal.Attach("s", "second")!;

        Assert.Equal(0, _journal.PruneExited(DateTime.UtcNow.AddMinutes(1)));
        Assert.Null(_journal.OwnerOrHold("s", "a queue notice"));

        entry.CancelReplay(entry.LastAttach);
        Assert.Equal(1, _journal.PruneExited(DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal("second", _journal.OwnerOrHold("s", "a queue notice"));
    }

    /// <summary>A watching phone hears a question before its answer, however fast the holder answers.</summary>
    [Fact]
    public async Task AWatcher_HearsAQuestionBeforeItsAnswer()
    {
        var output = new HookedStream();
        var holder = Client(output);
        _handler.SeedAttachedJournalSessionForTest("s", holder.Id);
        _handler.MarkCreatedForTest("s");
        var phoneOutput = new HookedStream();
        await _handler.HandleAsync("acp.watch", Client(phoneOutput), JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(4, "acp.watch", new { sessionId = "s", correlationId = "w" }))!, CancellationToken.None);

        Task answered = Task.CompletedTask;
        output.OnLine["acp.permissionRequest"] = () => answered = Task.Run(() =>
            _handler.SurfaceForTest.Announce("s", "acp.permissionResolved", new { sessionId = "s", requestId = "r1" }));
        output.OnLine["acp.permissionRequest"] += () =>
            Assert.True(SpinWait.SpinUntil(() => Told().Contains("acp.permissionResolved"), TestTimeouts.Hang));
        _handler.SurfaceForTest.SendGated("s", "acp.permissionRequest", new { sessionId = "s", requestId = "r1" });
        await answered.WaitAsync(TestTimeouts.Hang);

        await WaitForLinesAsync(phoneOutput, _ => Told().Count == 2);
        Assert.Equal(["acp.permissionRequest", "acp.permissionResolved"], Told());

        List<string> Told() => Encoding.UTF8.GetString(phoneOutput.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(l => new[] { "acp.permissionRequest", "acp.permissionResolved" }.Where(m => l.Contains($"\"{m}\"", StringComparison.Ordinal))).ToList();
    }

    /// <summary>A client holding chat "s", with "first" being written to it until <paramref name="release"/> and "second" queued.</summary>
    private ServerClient HolderWithTwoLinesOnTheirWay(HookedStream output, out TaskCompletionSource release)
    {
        var client = Client(output);
        _handler.SeedAttachedJournalSessionForTest("s", client.Id);
        _handler.MarkCreatedForTest("s");
        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.HoldAfter = ("first", release.Task);
        SendGated("first");
        SendGated("second");
        return client;
    }

    private Task StartAttach(ServerClient client, string? takeover = null) =>
        _handler.HandleAsync("acp.attach", client, JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(9, "acp.attach", new { sessionId = "s", correlationId = "c", takeover }))!,
            CancellationToken.None);

    /// <summary>
    /// The queue hands the agent a prompt while a window attaches. The transcript keeps it as a user message, which
    /// behind <c>acp.attached</c> would show it a second time after the queue's own <c>sent</c>: what is recorded there
    /// reaches the window as it would live, and names the item, so the window can tell.
    /// </summary>
    [Fact]
    public async Task AQueuedPromptSentWhileTheStatementGoesOut_ReachesTheWindowInItsLiveForm()
    {
        var item = new ChatQueueItem { Id = "q1", Text = "queued words", CreatedAt = DateTimeOffset.UtcNow };
        var output = new HookedStream();
        output.OnLine["acp.attached"] = () =>
        {
            PublishQueue(item);
            PromptSent("queued words");
            PromptSent("typed words");
        };

        var lines = await AttachAsync(output, "history");

        Assert.Equal(["acp.created", "history", "acp.attached", "acp.queue", "acp.prompted", "acp.update"], lines.Skip(1).Select(NoticeName));
        Assert.Equal((null, item.Id), PromptIds(lines[^2]));
        // Without an id the chat would take it for its own and not show it: it comes as the transcript has it.
        Assert.Contains("typed words", lines[^1], StringComparison.Ordinal);

        // The transcript keeps the conversation's own form.
        var again = await AttachAsync(new HookedStream(), history: null);
        Assert.Equal(["acp.created", "history", "acp.update", "acp.update", "acp.attached"], again.Skip(1).Select(NoticeName));
    }

    /// <summary>The turn of a typed prompt drains the queue when it ends, still in the context the prompt was sent in.</summary>
    [Fact]
    public async Task AQueuedPrompt_DoesNotCarryTheIdOfThePromptWhoseTurnDrainedTheQueue()
    {
        var sending = (AsyncLocal<string?>)typeof(AcpRpcHandler).GetField("_sendingPromptId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_handler)!;
        var output = new HookedStream();
        output.OnLine["acp.attached"] = () =>
        {
            sending.Value = "typed-1";
            PromptSent("typed words");
            PublishQueue(new ChatQueueItem { Id = "q1", Text = "queued words", CreatedAt = DateTimeOffset.UtcNow });
            PromptSent("queued words");
        };

        var lines = await AttachAsync(output, "history");

        Assert.Equal(("typed-1", null), PromptIds(lines[^3]));
        Assert.Equal((null, "q1"), PromptIds(lines[^1]));
    }

    /// <summary>A question asked and answered between the last of the replay and the statement: its end follows it.</summary>
    [Fact]
    public async Task AQuestionSettledJustBeforeTheStatement_IsNotLeftOpen()
    {
        _handler.SurfaceForTest.BeforeAttachedForTest = _ =>
        {
            SendGated("question");
            _handler.SurfaceForTest.Announce("s", "acp.permissionResolved", new { sessionId = "s" });
        };

        var lines = await AttachAsync(new HookedStream(), "history");

        Assert.Equal(["acp.created", "history", "acp.attached", "question", "acp.permissionResolved"], lines.Skip(1).Select(NoticeName));
    }

    /// <summary>A window that takes nothing while the statement goes out must not make the daemon keep more than the transcript.</summary>
    [Fact]
    public void WhatIsKeptForTheWindow_LeavesWithTheTranscriptsOwnLines()
    {
        var entry = new AgentSessionEntry("s", null, null);
        var window = entry.Attach("c");
        long cursor = 0;
        Assert.Empty(entry.TakeReplayBatch(window, ref cursor)!);
        for (var i = 0; i < AgentTranscriptLimits.MaxEntries + 100; i++) entry.Record("r", out _, live: "l");

        var kept = (Dictionary<long, string>)typeof(AgentSessionEntry).GetField("_liveForms", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(entry)!;
        Assert.Equal(AgentTranscriptLimits.MaxEntries, kept.Count);
    }

    private void PromptSent(string text)
    {
        var acp = typeof(AcpRpcHandler).GetField("_acp", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_handler)!;
        ((Action<string, string>)typeof(BeagleTerm.Acp.AcpService)
            .GetField("PromptSent", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(acp)!)("s", text);
    }

    private void PublishQueue(ChatQueueItem sent) =>
        typeof(AcpRpcHandler).GetMethod("PublishQueue", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_handler, ["s", ChatQueueSnapshot.Empty, sent]);

    private static (string? Prompt, string? Queued) PromptIds(string line)
    {
        var sent = JsonDocument.Parse(line).RootElement.GetProperty("params");
        return (Id("promptId"), Id("queuedId"));
        string? Id(string name) => sent.TryGetProperty(name, out var id) ? id.GetString() : null;
    }

    /// <summary>Attaches a new client to chat "s" (made on first use) and returns the lines it was sent, the reply first.</summary>
    private async Task<List<string>> AttachAsync(HookedStream output, string? history, ServerClient? client = null)
    {
        client ??= Client(output);
        foreach (var holder in _clients.Keys) _journal.DetachClient(holder);
        if (history is not null)
        {
            _handler.SeedAttachedJournalSessionForTest("s", client.Id);
            _handler.MarkCreatedForTest("s");
            _journal.DetachClient(client.Id);
            SendGated(history);
        }
        await _handler.HandleAsync("acp.attach", client, JsonRpcProtocol.TryParseRequest(
            JsonRpcProtocol.SerializeRequest(9, "acp.attach", new { sessionId = "s", correlationId = "c" }))!,
            CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        // Anything that went round the attach is on the chat's chain.
        if (Chain() is { } tail) await tail.WaitAsync(TestTimeouts.Hang);
        return await WaitForLinesAsync(output, _ => true);
    }

    private ServerClient Client(MemoryStream output)
    {
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        _clients[client.Id] = client;
        return client;
    }

    /// <summary>A delta's content, and any other notification's method.</summary>
    private static string NoticeName(string line)
    {
        var message = JsonDocument.Parse(line).RootElement;
        var method = message.GetProperty("method").GetString()!;
        return method == "acp.delta" ? message.GetProperty("params").GetProperty("content").GetString()! : method;
    }

    /// <summary>A client's stream that runs something the moment a line naming a method is written, once.</summary>
    private sealed class HookedStream : MemoryStream
    {
        public Dictionary<string, Action> OnLine { get; } = [];
        /// <summary>The first write with this text does not finish before the task does.</summary>
        public (string Text, Task Until)? HoldAfter { get; set; }

        private Task Held(ReadOnlySpan<byte> bytes)
        {
            if (HoldAfter is not { } hold || !Encoding.UTF8.GetString(bytes).Contains(hold.Text, StringComparison.Ordinal)) return Task.CompletedTask;
            HoldAfter = null;
            return hold.Until;
        }

        private void Hook(ReadOnlySpan<byte> bytes)
        {
            var text = Encoding.UTF8.GetString(bytes);
            foreach (var method in OnLine.Keys.Where(m => text.Contains($"\"{m}\"", StringComparison.Ordinal)).ToList())
                if (OnLine.Remove(method, out var run)) run();
        }

        public override void Write(byte[] buffer, int offset, int count) { base.Write(buffer, offset, count); Hook(buffer.AsSpan(offset, count)); }
        public override void Write(ReadOnlySpan<byte> buffer) { base.Write(buffer); Hook(buffer); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Write(buffer, offset, count);
            return Held(buffer.AsSpan(offset, count));
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Write(buffer.Span);
            return new ValueTask(Held(buffer.Span));
        }
    }

    /// <summary>
    /// A permission request is part of the stream like any other update: the agent asks it about
    /// the tool call it just announced. It bypassed the created-gate, so during the gate's drain it
    /// could overtake the very <c>tool_call</c> it was about — or reach a chat that had not bound
    /// the session yet and be dropped, leaving the agent blocked on a question nobody saw.
    /// </summary>
    [Fact]
    public async Task APermissionRequest_StaysBehindTheCreatedGate_InOrder()
    {
        var client = Client(out var output);
        _journal.Register("s", client.Id, null, null);
        SendGated("tool-call");

        var acp = (BeagleTerm.Acp.AcpService)typeof(AcpRpcHandler)
            .GetField("_acp", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_handler)!;
        var permissionRequested = (Action<string, string>)typeof(BeagleTerm.Acp.AcpService)
            .GetField("PermissionRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(acp)!;
        permissionRequested("s", """{"requestId":"r1"}""");

        Assert.Empty(output.ToArray());
        _handler.MarkCreatedForTest("s");
        if (Chain() is { } tail) await tail.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new[] { "tool-call", "acp.permissionRequest" }, Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(NotificationContent));
    }

    private static async Task<List<string>> WaitForLinesAsync(MemoryStream output, Func<List<string>, bool> done)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (true)
        {
            var lines = Encoding.UTF8.GetString(output.ToArray())
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (done(lines)) return lines;
            Assert.True(DateTime.UtcNow < deadline, "never delivered:\n" + string.Join("\n", lines));
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ConcurrentSendsToOneSession_AreEachDeliveredExactlyOnce()
    {
        // _sendChains used AddOrUpdate with side-effecting factories: under contention a losing
        // attempt still started (or chained) its write, so a notification could reach the client
        // twice. Hammer one session's chain from many threads and count what arrives.
        var owner = Client(out var output);
        _handler.SeedAttachedJournalSessionForTest("chain", owner.Id);
        const int threads = 8, perThread = 200, total = threads * perThread;

        using var start = new Barrier(threads);
        var senders = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
        {
            start.SignalAndWait();
            for (var i = 0; i < perThread; i++)
                _handler.SendToOwnerForTest("chain", "acp.delta",
                    new { sessionId = "chain", content = $"{t}:{i}" });
        })).ToArray();
        await Task.WhenAll(senders);

        string[] Lines() => Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (Lines().Length < total && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(200); // anything duplicated would land in this window

        var contents = Lines().Select(l => NotificationContent(l)!).ToList();
        Assert.Equal(total, contents.Count);
        Assert.Equal(total, contents.Distinct().Count());
        // Per-producer order survives the chain: each thread's deltas arrive in the order sent.
        foreach (var t in Enumerable.Range(0, threads))
        {
            var mine = contents.Where(c => c.StartsWith($"{t}:", StringComparison.Ordinal))
                .Select(c => int.Parse(c[(c.IndexOf(':') + 1)..])).ToList();
            Assert.Equal(Enumerable.Range(0, perThread), mine);
        }
    }
}
