using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Read-only terminals fed from a stream (docs/features/readonly-terminals.md): <c>process.createReadonly</c>
/// and <c>process.feed</c> over a real <see cref="ManagedProcess"/> and <see cref="FeedConnection"/> — the
/// screen, the watch, attach painting, the input refusal, the throttle, the end, and who may feed.
/// </summary>
public sealed class ReadonlyTerminalTests : IDisposable
{
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly ProcessRpcHandler _handler;
    private readonly List<ManagedProcess> _made = [];
    private long _nextId = 100;

    public ReadonlyTerminalTests()
    {
        _handler = new ProcessRpcHandler(new(), _clients) { WatchIntervalForTest = TimeSpan.FromMilliseconds(10) };
        _handler.CreateFeedOverride = (sm, command, cols, rows) =>
        {
            var model = new ProcessModel
            {
                Id = "ro-" + Guid.NewGuid().ToString("N")[..10], SessionManagerId = sm, Kind = ProcessKind.Pty,
                Command = command, Name = command, StartedAt = DateTime.UtcNow, Cols = cols, Rows = rows,
            };
            var managed = new ManagedProcess(model, new FeedConnection(), _handler.OnProcessExited, hasScreen: true);
            lock (_made) _made.Add(managed);
            return managed;
        };
    }

    public void Dispose()
    {
        lock (_made) foreach (var m in _made) m.Dispose();
    }

    // ---- rig ----------------------------------------------------------------------------------------------

    private sealed class Capture : Stream
    {
        private readonly StringBuilder _text = new();
        private readonly object _lock = new();
        public string[] Lines() { lock (_lock) return _text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries); }
        public override void Write(byte[] b, int o, int c) { lock (_lock) _text.Append(Encoding.UTF8.GetString(b, o, c)); }
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) { Write(b, o, c); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> m, CancellationToken ct = default)
        {
            lock (_lock) _text.Append(Encoding.UTF8.GetString(m.Span));
            return ValueTask.CompletedTask;
        }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override void Flush() { } public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0; public override void SetLength(long v) { }
    }

    private sealed record Conn(ServerClient Client, Func<string[]> Lines);

    private Conn Connect()
    {
        var capture = new Capture();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(capture, new UTF8Encoding(false)) { AutoFlush = true });
        _clients[client.Id] = client;
        return new Conn(client, capture.Lines);
    }

    /// <summary>Calls <paramref name="method"/> and returns its reply (the line carrying this request's id).</summary>
    private async Task<JsonElement> CallAsync(Conn c, string method, object args)
    {
        var id = Interlocked.Increment(ref _nextId);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, args))!;
        await _handler.HandleAsync(method, c.Client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        foreach (var line in c.Lines())
        {
            var root = JsonDocument.Parse(line).RootElement;
            if (root.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.GetInt64() == id)
                return root.Clone();
        }
        throw new Xunit.Sdk.XunitException($"no reply to {method}");
    }

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r)
            ? r.GetString() : null;

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    private async Task<string> CreateAsync(Conn c, object? extra = null)
    {
        var args = new Dictionary<string, object?> { ["sessionManagerId"] = "sm-cli", ["cols"] = 40, ["rows"] = 6, ["title"] = "web" };
        if (extra is not null)
            foreach (var p in extra.GetType().GetProperties()) args[p.Name] = p.GetValue(extra);
        var reply = await CallAsync(c, "process.createReadonly", args);
        var result = reply.GetProperty("result");
        Assert.True(result.GetProperty("readonly").GetBoolean());
        return result.GetProperty("processId").GetString()!;
    }

    private async Task<JsonElement> FeedAsync(Conn c, string id, string text, bool eof = false) =>
        await CallAsync(c, "process.feed", eof ? new { processId = id, data = B64(text), eof = true } : new { processId = id, data = B64(text) });

    private async Task<string> ScreenAsync(string id)
    {
        var reader = Connect();
        var reply = await CallAsync(reader, "process.preview", new { processIds = new[] { id } });
        return reply.GetRawText();
    }

    private async Task<string> ScreenWhenAsync(string id, string text)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        string screen;
        do
        {
            screen = await ScreenAsync(id);
            if (screen.Contains(text, StringComparison.Ordinal)) return screen;
            await Task.Delay(10);
        } while (Environment.TickCount64 < deadline);
        return screen;
    }

    private async Task<JsonElement> ActivityRowAsync(string id)
    {
        var reply = await CallAsync(Connect(), "process.listActivity", new { });
        return reply.GetProperty("result").GetProperty("processes").EnumerateArray()
            .First(r => r.GetProperty("processId").GetString() == id).Clone();
    }

    private static List<string> Output(Conn c) => c.Lines()
        .Select(l => JsonDocument.Parse(l).RootElement)
        .Where(r => r.TryGetProperty("method", out var m) && m.GetString() == "process.output")
        .Select(r => Encoding.UTF8.GetString(Convert.FromBase64String(r.GetProperty("params").GetProperty("data").GetString()!)))
        .ToList();

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (!done() && Environment.TickCount64 < deadline) await Task.Delay(10);
        Assert.True(done(), what);
    }

    private ManagedProcess Made(string id) { lock (_made) return _made.Single(m => m.Id == id); }

    // ---- create, feed, read, watch ------------------------------------------------------------------------

    [Fact]
    public async Task ACreatedTerminal_ShowsWhatIsFed_ToReadWatchAndTheList()
    {
        var feeder = Connect();
        var id = await CreateAsync(feeder);

        var watcher = Connect();
        var watch = await CallAsync(watcher, "process.watch", new { processId = id });
        Assert.StartsWith("w-", watch.GetProperty("result").GetProperty("watchId").GetString());

        var fed = await FeedAsync(feeder, id, "\u001b[32mserver listening\u001b[0m on :3000\r\n");
        Assert.Equal(id, fed.GetProperty("result").GetProperty("processId").GetString());
        Assert.False(fed.GetProperty("result").GetProperty("ended").GetBoolean());

        Assert.Contains("server listening on :3000", await ScreenWhenAsync(id, "server listening"), StringComparison.Ordinal);
        await UntilAsync(() => watcher.Lines().Any(l => l.Contains("process.watchEvent") && l.Contains("server listening")),
            "the watch streams the fed screen");

        var row = await ActivityRowAsync(id);
        Assert.True(row.GetProperty("readonly").GetBoolean());
        Assert.Equal("web", row.GetProperty("command").GetString());
        Assert.False(row.TryGetProperty("ended", out _), "a live feed is not ended");
    }

    [Fact]
    public async Task Attach_And_Reattach_PaintTheCurrentScreen_FedBeforeAnyoneAttached()
    {
        var feeder = Connect();
        var id = await CreateAsync(feeder);
        for (var i = 1; i <= 30; i++) await FeedAsync(feeder, id, $"\u001b[2J\u001b[Hframe {i}");
        await ScreenWhenAsync(id, "frame 30");

        var first = Connect();
        var attached = await CallAsync(first, "process.attach", new { processId = id });
        Assert.False(attached.TryGetProperty("error", out _), attached.GetRawText());
        await UntilAsync(() => Output(first).Any(o => o.Contains("frame 30")), "attach paints the screen fed before it");
        Assert.DoesNotContain(Output(first), o => o.Contains("frame 29"));

        _handler.DetachClientProcesses(first.Client);
        await FeedAsync(feeder, id, "\r\nafter the detach");
        await ScreenWhenAsync(id, "after the detach");

        var second = Connect();
        var reattached = await CallAsync(second, "process.attach", new { processId = id });
        Assert.False(reattached.TryGetProperty("error", out _), reattached.GetRawText());
        await UntilAsync(() => string.Concat(Output(second)).Contains("after the detach"), "reattach paints the current screen");
        Assert.Contains("frame 30", string.Concat(Output(second)), StringComparison.Ordinal);
    }

    // ---- input is refused ---------------------------------------------------------------------------------

    [Fact]
    public async Task Input_IsRefused_FromTheWindowAndFromAnyoneElse_AndNothingIsWritten()
    {
        var feeder = Connect();
        var id = await CreateAsync(feeder);
        await FeedAsync(feeder, id, "steady\r\n");
        await ScreenWhenAsync(id, "steady");

        var window = Connect();
        Assert.True(window.Client.TryDeclareWindow());
        var agent = Connect();
        foreach (var who in new[] { window, agent, feeder })
        {
            var refused = await CallAsync(who, "process.input", new { processId = id, data = B64("rm -rf /\r") });
            var error = refused.GetProperty("error");
            Assert.Equal("read-only", error.GetProperty("data").GetProperty("code").GetString());
        }

        var managed = Made(id);
        Assert.True(managed.IsReadOnly);
        Assert.Throws<ReadOnlyTerminalException>(() => managed.WriteInput(B64("x")));
        Assert.Throws<ReadOnlyTerminalException>(() => managed.Feed!.WriterStream.Write("y"u8));
        var outcome = await _handler.Input.WriteAsync(managed, InputPayload.Line("hello", submit: true),
            InputPolicy.TypedMessage(false), caller: null, CancellationToken.None);
        Assert.False(outcome.Written);
        Assert.Equal(InputOutcome.ReadOnly, outcome.Reason);
        Assert.DoesNotContain("rm -rf", await ScreenAsync(id), StringComparison.Ordinal);
    }

    // ---- throttle and bounds ------------------------------------------------------------------------------

    [Fact]
    public async Task AFlood_IsThrottledAtTheBuffer_NeverHeldWithoutBound()
    {
        // No reader: the terminal's read loop is "behind" for good, as it is under a window that stopped acking.
        using var feed = new FeedConnection();
        var chunk = new byte[FeedConnection.MaxChunkBytes];
        Task<FeedConnection.FeedResult>? parked = null;
        for (var i = 0; i < 64; i++)
        {
            var next = feed.FeedAsync(chunk, CancellationToken.None);
            if (!next.IsCompleted) { parked = next; break; }
            Assert.Equal(FeedConnection.FeedResult.Accepted, await next);
        }
        Assert.NotNull(parked);
        Assert.True(feed.BufferedBytes <= FeedConnection.PauseBytes + FeedConnection.MaxChunkBytes,
            $"held {feed.BufferedBytes} bytes");
        await Task.Delay(50);
        Assert.False(parked!.IsCompleted, "a feed waits while the buffer is full");

        // The terminal reads: room again, and the parked feed is taken.
        var sink = new byte[FeedConnection.PauseBytes];
        var drained = 0;
        while (drained < FeedConnection.PauseBytes / 2)
            drained += await feed.ReaderStream.ReadAsync(sink.AsMemory(drained)).AsTask().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(FeedConnection.FeedResult.Accepted, await parked.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task AnOversizedOrMalformedFeed_IsRefused_BeforeAnythingIsTaken()
    {
        var feeder = Connect();
        var id = await CreateAsync(feeder);
        var big = Convert.ToBase64String(new byte[FeedConnection.MaxChunkBytes + 1]);
        Assert.Equal("too-large", Reason(await CallAsync(feeder, "process.feed", new { processId = id, data = big })));
        Assert.Equal("bad-input", Reason(await CallAsync(feeder, "process.feed", new { processId = id, data = "not base64!" })));
        Assert.Equal(0, Made(id).Feed!.FedBytes);
    }

    [Fact]
    public async Task AFeederThatGoesAway_WhileItsFeedIsParked_IsCancelled_NotLeft()
    {
        using var feed = new FeedConnection();
        var chunk = new byte[FeedConnection.MaxChunkBytes];
        while (feed.FeedAsync(chunk, CancellationToken.None) is { IsCompleted: true }) { }
        using var gone = new CancellationTokenSource();
        var parked = feed.FeedAsync(chunk, gone.Token);
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parked.WaitAsync(TestTimeouts.Hang));
    }

    // ---- ending -------------------------------------------------------------------------------------------

    [Fact]
    public async Task WhenTheFeederDisconnects_TheTerminalStays_WithItsFinalScreen_MarkedEnded()
    {
        var feeder = Connect();
        var id = await CreateAsync(feeder);
        await FeedAsync(feeder, id, "last words\r\n");
        await ScreenWhenAsync(id, "last words");

        _handler.CleanupClient(feeder.Client.Id);

        var row = await ActivityRowAsync(id);
        Assert.Equal("idle", row.GetProperty("state").GetString());
        Assert.Equal(ManagedProcess.FeedEndedEvidence, row.GetProperty("evidence").GetString());
        Assert.True(row.GetProperty("ended").GetBoolean());
        Assert.True(_handler.TryGetLiveProcess(id, out _), "kept: still live, never reaped");
        Assert.Contains("last words", await ScreenAsync(id), StringComparison.Ordinal);

        // It is closed like any terminal (nobody holds it).
        var killed = await CallAsync(Connect(), "process.kill", new { processId = id });
        Assert.True(killed.GetProperty("result").GetProperty("killed").GetBoolean());
        await UntilAsync(() => !_handler.TryGetLiveProcess(id, out _), "killed");
        Assert.Equal(FeedConnection.KilledExitCode, Made(id).Model.ExitCode);
    }

    /// <summary>A kill wakes the reader, which can see the end before the kill has raised the exit: it is a kill all the same.</summary>
    [Fact]
    public async Task AKill_ExitsAsKilled_WhoeverRaisesTheExitFirst()
    {
        for (var i = 0; i < 20_000; i++)
        {
            var feed = new FeedConnection();
            var read = feed.ReaderStream.ReadAsync(new byte[1]).AsTask();
            feed.Kill();
            Assert.Equal(0, await read);
            Assert.Equal(FeedConnection.KilledExitCode, feed.ExitCode);
        }
    }

    [Fact]
    public async Task CloseOnEnd_ExitsWithZero_OnlyAfterEveryByteIsOnTheScreen()
    {
        var feeder = Connect();
        var id = await CreateAsync(feeder, new { onEnd = "close" });
        var watcher = Connect();
        await CallAsync(watcher, "process.watch", new { processId = id });

        var reply = await FeedAsync(feeder, id, "goodbye\r\n", eof: true);
        Assert.True(reply.GetProperty("result").GetProperty("ended").GetBoolean());

        await UntilAsync(() => watcher.Lines().Any(l => l.Contains("\"exit\"")), "the watch sees the exit");
        var lines = string.Join("\n", watcher.Lines());
        Assert.True(lines.IndexOf("goodbye", StringComparison.Ordinal) < lines.IndexOf("\"exit\"", StringComparison.Ordinal),
            "the last bytes are on the screen before the exit");
        Assert.Equal(0, Made(id).Model.ExitCode);
        // Ended, or already gone from the index: either way nothing more is taken.
        Assert.Contains(Reason(await FeedAsync(feeder, id, "too late")), new[] { "ended", "not-found" });
    }

    /// <summary>
    /// A terminal stays in the index until its exit has been told. A feed that lands meanwhile is told the feed has
    /// ended, never that this is a real terminal to type into; anyone but the feeder is refused as before.
    /// </summary>
    [Fact]
    public async Task AFeedWhileTheTerminalIsExiting_IsToldTheFeedHasEnded()
    {
        var feeder = Connect();
        var id = await CreateAsync(feeder, new { onEnd = "close" });
        var between = new TaskCompletionSource<(string?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Runs inside the exit, before the terminal leaves the index; the exit goes on once the feed is answered.
        _handler.ExitObserved = (_, _) =>
        {
            try
            {
                Assert.True(_handler.HasProcess(id), "the terminal is still in the index");
                between.TrySetResult((Reason(FeedAsync(feeder, id, "too late").GetAwaiter().GetResult()),
                    Reason(FeedAsync(Connect(), id, "spoof").GetAwaiter().GetResult())));
            }
            catch (Exception ex) { between.TrySetException(ex); }
        };

        await FeedAsync(feeder, id, "goodbye\r\n", eof: true);

        Assert.Equal(("ended", "not-feeder"), await between.Task.WaitAsync(TestTimeouts.Hang));
    }

    // ---- who may feed -------------------------------------------------------------------------------------

    [Fact]
    public async Task OnlyTheCreator_MayFeed_TheConnection_OrTheTerminalItsTokenProves()
    {
        var creatorPid = "creator-" + Guid.NewGuid().ToString("N")[..8];
        var otherPid = "other-" + Guid.NewGuid().ToString("N")[..8];
        var token = ProcessTokens.Issue(creatorPid);
        var otherToken = ProcessTokens.Issue(otherPid);
        try
        {
            var creator = Connect();
            var reply = await CallAsync(creator, "process.createReadonly",
                new { sessionManagerId = "sm-cli", callerToken = token });
            var id = reply.GetProperty("result").GetProperty("processId").GetString()!;

            var stranger = Connect();
            Assert.Equal("not-feeder", Reason(await FeedAsync(stranger, id, "spoof")));
            Assert.Equal("not-feeder", Reason(await CallAsync(stranger, "process.feed",
                new { processId = id, data = B64("spoof"), callerToken = otherToken, @as = creatorPid })));

            // The same terminal, proved by its token, on another connection: allowed.
            var sameTerminal = Connect();
            var ok = await CallAsync(sameTerminal, "process.feed", new { processId = id, data = B64("mine\r\n"), callerToken = token });
            Assert.False(ok.TryGetProperty("error", out _), ok.GetRawText());
            Assert.DoesNotContain("spoof", await ScreenWhenAsync(id, "mine"), StringComparison.Ordinal);

            // A real terminal is not fed this way.
            Assert.Equal("not-found", Reason(await FeedAsync(creator, "ghost", "x")));
        }
        finally
        {
            ProcessTokens.Revoke(creatorPid);
            ProcessTokens.Revoke(otherPid);
        }
    }

    // ---- redaction ----------------------------------------------------------------------------------------

    [Fact]
    public async Task AProcessToken_InTheFedStream_IsMasked_InTheScreenAndWhatAWindowIsSent()
    {
        var livePid = "live-" + Guid.NewGuid().ToString("N")[..8];
        var token = ProcessTokens.Issue(livePid);
        try
        {
            var feeder = Connect();
            var id = await CreateAsync(feeder);
            var window = Connect();
            await CallAsync(window, "process.attach", new { processId = id });

            // Split across two feeds, as a token printed by a dev server could be.
            await FeedAsync(feeder, id, $"TOKEN={token[..20]}");
            await FeedAsync(feeder, id, $"{token[20..]} end\r\n");
            var screen = await ScreenWhenAsync(id, " end");
            Assert.Contains(ProcessTokens.Placeholder[..10], screen, StringComparison.Ordinal);
            Assert.DoesNotContain(token[..12], screen, StringComparison.Ordinal);
            Assert.DoesNotContain(token[^12..], screen, StringComparison.Ordinal);

            await UntilAsync(() => string.Concat(Output(window)).Contains(" end"), "the window is sent the line");
            var sent = string.Concat(Output(window));
            Assert.DoesNotContain(token[..12], sent, StringComparison.Ordinal);
            Assert.DoesNotContain(token[^12..], sent, StringComparison.Ordinal);
        }
        finally
        {
            ProcessTokens.Revoke(livePid);
        }
    }

    // ---- bounds on creation -------------------------------------------------------------------------------

    [Fact]
    public async Task ACreate_NamesAValidEnd_AndAFeedOfAnOrdinaryTerminal_IsNotReadonly()
    {
        var c = Connect();
        Assert.Equal("bad-on-end", Reason(await CallAsync(c, "process.createReadonly", new { sessionManagerId = "sm-cli", onEnd = "explode" })));

        var model = new ProcessModel
        {
            Id = "shell-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm", Kind = ProcessKind.Pty,
            Command = "sh", Name = "sh", StartedAt = DateTime.UtcNow, Cols = 40, Rows = 6,
        };
        var shell = new ManagedProcess(model, new QuietPty(), onExited: null, hasScreen: true);
        lock (_made) _made.Add(shell);
        _handler.SeedProcessForTest(shell);
        Assert.Equal("not-readonly", Reason(await FeedAsync(c, shell.Id, "x")));
        Assert.False(shell.IsReadOnly);
    }

    // ---- known after a restart: the daemon's reserved tag ----------------------------------------------

    [Fact]
    public async Task EveryReadonlyTerminal_CarriesTheReservedTag_WhichNoClientMaySetOrRemove()
    {
        var feeder = Connect();
        var id = await CreateAsync(feeder, new { tags = new[] { "team:dev" } });
        Assert.Equal(new[] { ProcessRpcHandler.ReadonlyTag, "team:dev" }, _handler.TagsOf(id));

        // The tag is the daemon's statement; a client can neither take it off nor put it on.
        var other = Connect();
        Assert.Equal("bad-tags", Reason(await CallAsync(other, "process.tag", new { processId = id, remove = new[] { ProcessRpcHandler.ReadonlyTag } })));
        Assert.Equal("bad-tags", Reason(await CallAsync(feeder, "process.createReadonly",
            new { sessionManagerId = "sm-cli", tags = new[] { ProcessRpcHandler.ReadonlyTag } })));

        // `clear` takes the client's tags and leaves the daemon's.
        var cleared = await CallAsync(other, "process.tag", new { processId = id, clear = true, add = new[] { "role:web" } });
        Assert.Equal(new[] { ProcessRpcHandler.ReadonlyTag, "role:web" },
            cleared.GetProperty("result").GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray());

        // A desktop row bound to it gives back what it recorded, and the reserved tag stays.
        _handler.AdoptRecordedTags(id, ["team:dev"]);
        Assert.Contains(ProcessRpcHandler.ReadonlyTag, _handler.TagsOf(id));
    }

    [Fact]
    public async Task ARowOnceBoundToAReadonlyTerminal_NeverMarksARealOne()
    {
        var model = new ProcessModel
        {
            Id = "shell-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm", Kind = ProcessKind.Pty,
            Command = "sh", Name = "sh", StartedAt = DateTime.UtcNow, Cols = 40, Rows = 6,
        };
        var shell = new ManagedProcess(model, new QuietPty(), onExited: null, hasScreen: true);
        lock (_made) _made.Add(shell);
        _handler.SeedProcessForTest(shell);
        var c = Connect();
        Assert.Equal("bad-tags", Reason(await CallAsync(c, "process.tag", new { processId = shell.Id, add = new[] { ProcessRpcHandler.ReadonlyTag } })));

        // A restart's new process bound to the row a read-only terminal left: the row's other tags come back, that one never.
        _handler.AdoptRecordedTags(shell.Id, [ProcessRpcHandler.ReadonlyTag, "team:dev"]);
        Assert.Equal(new[] { "team:dev" }, _handler.TagsOf(shell.Id));
        await Task.CompletedTask;
    }

    [Fact]
    public void AnAddonsTag_FromADonorThatLetClientsSetIt_IsNotTakenOver()
    {
        var handed = new BeagleTerm.SessionServer.LiveUpgrade.HandedProcess
        {
            Id = "p1", SessionManagerId = "sm1", Pid = 1, MasterFd = 0, Command = "bash", Tags = ["addon:ai-usage", "team:dev"],
        };
        Assert.Equal(["team:dev"], ProcessRpcHandler.TagsHandedOver(handed)!);
        Assert.Equal(["addon:ai-usage", "team:dev"], ProcessRpcHandler.TagsHandedOver(handed with { AddonTagsReserved = true })!);
        var service = handed with { Tags = ["service:lane", "service-outside:lane", "team:dev"], AddonTagsReserved = true };
        Assert.Equal(["team:dev"], ProcessRpcHandler.TagsHandedOver(service)!);
        Assert.Equal(service.Tags, ProcessRpcHandler.TagsHandedOver(service with { ServiceTagsReserved = true })!);
        var test = handed with { Tags = ["history-test:1", "team:dev"], AddonTagsReserved = true, ServiceTagsReserved = true };
        Assert.Equal(["team:dev"], ProcessRpcHandler.TagsHandedOver(test)!);
        Assert.Equal(test.Tags, ProcessRpcHandler.TagsHandedOver(test with { HistoryTestTagsReserved = true })!);
    }

    [Fact]
    public async Task AnAddonsTag_IsTheDaemons_NoClientMayPutItOnOrTakeItOff()
    {
        // The add-on supervisor adopts and ends processes by this tag: a client that could add it would have the
        // supervisor end or adopt any terminal, and one that could remove it would have it start a second copy.
        var model = new ProcessModel
        {
            Id = "shell-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm", Kind = ProcessKind.Pty,
            Command = "sh", Name = "sh", StartedAt = DateTime.UtcNow, Cols = 40, Rows = 6,
        };
        var shell = new ManagedProcess(model, new QuietPty(), onExited: null, hasScreen: true);
        lock (_made) _made.Add(shell);
        _handler.SeedProcessForTest(shell);
        var c = Connect();
        Assert.Equal("bad-tags", Reason(await CallAsync(c, "process.tag", new { processId = shell.Id, add = new[] { "addon:ai-usage" } })));
        Assert.Equal("bad-tags", Reason(await CallAsync(c, "process.tag", new { processId = shell.Id, remove = new[] { "addon:ai-usage" } })));
        Assert.Empty(_handler.TagsOf(shell.Id));

        // A spawn's tags: refused from every client, taken from the daemon's own (the supervisor's spawn).
        var spawn = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, "process.spawn", new { tags = new[] { "addon:ai-usage" } }))!;
        Assert.Null(ProcessRpcHandler.ReadTags(spawn, "tags").Tags);
        Assert.Equal(new[] { "addon:ai-usage" }, ProcessRpcHandler.ReadTags(spawn, "tags", daemonSelf: true).Tags!);
        await using var self = new global::BeagleTerm.SessionServer.Shutdown.DaemonSelfClient(null);
        Assert.True(self.Client.IsDaemonSelf);
        Assert.False(c.Client.IsDaemonSelf);

        // A desktop row never makes a terminal an add-on.
        _handler.AdoptRecordedTags(shell.Id, ["addon:ai-usage", "team:dev"]);
        Assert.Equal(new[] { "team:dev" }, _handler.TagsOf(shell.Id));
    }

    // ---- the window is told -------------------------------------------------------------------------------

    [Fact]
    public async Task TheWindowHearsItIsReadonly_BeforeItDrawsAnything_AndThenThatItsFeedEnded()
    {
        var window = Connect();
        Assert.True(window.Client.TryDeclareWindow());
        var feeder = Connect();
        var id = await CreateAsync(feeder);
        using var publisher = new ActivityPublisher(_handler, TimeSpan.FromHours(1));

        publisher.Poll(DateTime.UtcNow);
        var first = await ActivityForAsync(window, id, 1);
        Assert.True(first.GetProperty("readonly").GetBoolean());
        Assert.False(first.TryGetProperty("ended", out var e0) && e0.ValueKind == JsonValueKind.True);

        _handler.CleanupClient(feeder.Client.Id);
        publisher.Poll(DateTime.UtcNow);
        var second = await ActivityForAsync(window, id, 2);
        Assert.True(second.GetProperty("readonly").GetBoolean());
        Assert.True(second.GetProperty("ended").GetBoolean());
        Assert.Equal(ManagedProcess.FeedEndedEvidence, second.GetProperty("evidence").GetString());
    }

    /// <summary>The <paramref name="nth"/> <c>process.activity</c> the client heard about <paramref name="id"/>.</summary>
    private static async Task<JsonElement> ActivityForAsync(Conn c, string id, int nth)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (true)
        {
            var heard = c.Lines().Select(l => JsonDocument.Parse(l).RootElement)
                .Where(r => r.TryGetProperty("method", out var m) && m.GetString() == "process.activity")
                .Select(r => r.GetProperty("params"))
                .Where(p => p.GetProperty("processId").GetString() == id).ToList();
            if (heard.Count >= nth) return heard[nth - 1];
            if (Environment.TickCount64 > deadline) throw new Xunit.Sdk.XunitException($"heard {heard.Count} process.activity for {id}, wanted {nth}");
            await Task.Delay(10);
        }
    }

    private sealed class QuietPty : Porta.Pty.IPtyConnection
    {
        private volatile bool _ended;
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<Porta.Pty.PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int milliseconds) => _ended;
        public void Dispose() => _ended = true;
    }
}
