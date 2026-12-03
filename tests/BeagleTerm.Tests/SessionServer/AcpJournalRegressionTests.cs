using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

public sealed class AcpJournalRegressionTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagleterm-tests", "acp-journal-" + Guid.NewGuid().ToString("N"));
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
        DeleteRoot();
    }

    /// <summary>
    /// Removes the temp root. A Windows scanner can open a just-closed file for a moment, so a
    /// sharing violation is retried briefly and then left behind: a stray temp directory is not a
    /// fact about ACP delivery, and failing the test on it would say otherwise.
    /// </summary>
    private void DeleteRoot()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 10) return;
                Thread.Sleep(50);
            }
        }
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
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(_journal.TryGet("s", out var reserved));
            reserved.Record("first-handshake");
            await Create(sameClient ? owner : other, 2).WaitAsync(TimeSpan.FromSeconds(5));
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
            await first.WaitAsync(TimeSpan.FromSeconds(5));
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
        Assert.Equal(1, _journal.RecoverFromStore());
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
            if (!line.Contains("A1", StringComparison.Ordinal)) return;
            SendGated("B");
            _handler.SimulateAgentExitedForTest("s");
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
            entry.Attach(client.Id);
            long cursor = 0;
            var replay = entry.TakeReplayBatch(client.Id, ref cursor);
            Assert.Equal(new[] { "A1", "A2", "B", "acp.exited" }, replay.Select(NotificationContent));
        }
        finally
        {
            writer.Release.TrySetResult();
            if (tail is not null) await tail.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(new[] { "A1", "A2", "B", "acp.exited" }, Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(NotificationContent));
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
        if (Chain() is { } exitTail) await exitTail.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(_handler.IsAnnouncedForTest("s"));

        // The exit drain has returned before the stdout reader delivers this chunk.
        SendGated("late-buffered-output");

        if (Chain() is { } lateTail) await lateTail.WaitAsync(TimeSpan.FromSeconds(5));
        var expected = new[] { "before-exit", "acp.exited", "late-buffered-output" };
        Assert.False(_handler.IsAnnouncedForTest("s"));
        Assert.NotNull(entry.ExitedAt);
        Assert.Equal(expected, Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(NotificationContent));
        entry.Attach(client.Id);
        long cursor = 0;
        Assert.Equal(expected, entry.TakeReplayBatch(client.Id, ref cursor).Select(NotificationContent));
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
            if (Chain() is { } exitTail) await exitTail.WaitAsync(TimeSpan.FromSeconds(5));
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
        await Chain()!.WaitAsync(TimeSpan.FromSeconds(5));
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

    [Fact]
    public async Task ExitBeforeCreated_DrainsHeldNotificationsAndKeepsCreateCorrelation()
    {
        var client = Client(out var output);
        _journal.Register("s", client.Id, null, null);
        _handler.SurfaceForTest.SetCreatingCorrelationForTest("s", "handshake-correlation");
        SendGated("held");

        _handler.SimulateAgentExitedForTest("s");

        if (Chain() is { } tail) await tail.WaitAsync(TimeSpan.FromSeconds(5));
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
            if (!line.Contains("A1", StringComparison.Ordinal)) return;
            // A producer on another thread must finish without waiting for the drain's lock.
            producer = Task.Run(() => SendGated("B"));
            producerFinished = producer.Wait(TimeSpan.FromSeconds(5));
            SendGated("C");
        };

        _handler.MarkCreatedForTest("s");
        if (producer is not null) await producer.WaitAsync(TimeSpan.FromSeconds(5));
        await Chain()!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(producerFinished, "The drain must not hold a lock across notification delivery");
        entry.Attach(client.Id);
        long cursor = 0;
        var replay = entry.TakeReplayBatch(client.Id, ref cursor);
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
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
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
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        var lines = await WaitForLinesAsync(output, ls => ls.Any(l => l.Contains("acp.idle", StringComparison.Ordinal)));
        var attached = lines.FindIndex(l => l.Contains("acp.attached", StringComparison.Ordinal));
        var idle = lines.FindIndex(l => l.Contains("acp.idle", StringComparison.Ordinal));
        Assert.True(attached >= 0 && attached < idle, string.Join("\n", lines));
        Assert.Equal(1, lines.Count(l => l.Contains("acp.idle", StringComparison.Ordinal)));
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
        if (Chain() is { } tail) await tail.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "tool-call", "acp.permissionRequest" }, Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(NotificationContent));
    }

    private static async Task<List<string>> WaitForLinesAsync(MemoryStream output, Func<List<string>, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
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
        var deadline = DateTime.UtcNow.AddSeconds(10);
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
