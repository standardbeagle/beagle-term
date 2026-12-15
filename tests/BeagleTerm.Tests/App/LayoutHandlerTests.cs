using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for LayoutHandler: the inbound desktop:* command surface that
/// drives the authoritative <see cref="LayoutService"/>. Read requests (restore /
/// requestLayout) reply directly; mutating commands are verified against the
/// service's in-memory snapshot and persisted store state.
/// </summary>
public class LayoutHandlerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SessionStore _store;
    private readonly LayoutService _layout;
    private readonly RecordingTransport _transport;
    private readonly LayoutHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _handlers = new();

    public LayoutHandlerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"beagleterm-layouth-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _store = new SessionStore(TempStore.Migrated(Path.Combine(_tempDir, "sessions.db")));
        _layout = new LayoutService(_store);

        _transport = new RecordingTransport();
        var sender = new MessageSender(_transport, JsonOptions());
        _handler = new LayoutHandler(sender, _layout);
        _handler.Register((type, h) => _handlers[type] = h);
    }

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    /// <summary>The GUI's outbound serializer settings, shared by every handler built here.</summary>
    private static JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private async Task Invoke(string type, string payloadJson)
        => await _handlers[type](JsonDocument.Parse(payloadJson).RootElement);

    private ParsedMessage Last()
    {
        Assert.NotEmpty(_transport.Messages);
        var doc = JsonDocument.Parse(_transport.Messages[^1]);
        return new ParsedMessage(
            doc.RootElement.GetProperty("type").GetString()!,
            doc.RootElement.GetProperty("payload"));
    }

    // -- Registration ---------------------------------------------------------

    [Fact]
    public void Register_RegistersAllCommands()
    {
        foreach (var type in new[]
        {
            "desktop:restore", "desktop:create", "desktop:close",
            "desktop:rename", "desktop:reorder", "desktop:setActive", "desktop:addProcess",
            "desktop:removeProcess", "desktop:setForeground", "desktop:updateProcess",
            "desktop:reattach", "desktop:shutdown", "desktop:recordAttachment", "desktop:forgetAttachment",
        })
            Assert.True(_handlers.ContainsKey(type), $"Missing handler for '{type}'");
    }

    /// <summary>
    /// The bulk snapshot push was a migration-window compatibility route with no remaining sender.
    /// A full replace is also the one operation that cannot coexist with a shared store — it
    /// deleted everything it was not told about — so it must not come back quietly.
    /// </summary>
    [Fact]
    public void Register_DoesNotRegisterTheLegacyBulkReplace()
        => Assert.False(_handlers.ContainsKey("desktop:layout-changed"));

    /// <summary>
    /// Swept as a dead message: nothing in the frontend or SDK ever sent it, and nothing consumes
    /// the <c>desktop:layout</c> broadcast it answered with — every layout mutation is
    /// optimistic-local plus a granular command. Only this file used to send it.
    /// </summary>
    [Fact]
    public void Register_DoesNotRegisterRequestLayout()
        => Assert.False(_handlers.ContainsKey("desktop:requestLayout"));

    // -- Reads ----------------------------------------------------------------

    [Fact]
    public async Task Restore_EmptyDb_ReturnsOneDefaultDesktop()
    {
        await Invoke("desktop:restore", "{}");
        var msg = Last();
        Assert.Equal("desktop:restored", msg.Type);
        var desktops = msg.Payload.GetProperty("desktops");
        Assert.Equal(1, desktops.GetArrayLength());
        Assert.True(desktops[0].GetProperty("isActive").GetBoolean());
    }

    /// <summary>
    /// desktop:restore is a correlated request: the reply has to echo the ids so the frontend can
    /// settle it through rpc.ts, with a silence deadline and a retry. Before this it was an
    /// uncorrelated broadcast answered by a one-shot subscriber that waited forever.
    /// </summary>
    [Fact]
    public async Task Restore_EchoesTheRequestIds()
    {
        await Invoke("desktop:restore", """{ "correlationId": "corr-r1" }""");
        var msg = Last();
        Assert.Equal("desktop:restored", msg.Type);
        Assert.Equal("corr-r1", msg.Payload.GetProperty("correlationId").GetString());
    }

    /// <summary>
    /// GetLayout reads SQLite, and the documented default is two processes sharing one
    /// sessions.db, so a throw (SQLITE_BUSY) is routine rather than exotic. It used to escape into
    /// the dispatcher's catch-all, which stamps the ids of a payload that carried none: the window
    /// stayed empty forever, with no error and nothing to retry.
    /// </summary>
    [Fact]
    public async Task Restore_WhenTheLayoutCannotBeRead_RepliesRestoreErrorWithTheIds()
    {
        // A disposed store is the cheapest real failure: every read throws below the handler.
        var brokenDir = Path.Combine(_tempDir, "broken");
        Directory.CreateDirectory(brokenDir);
        var brokenStore = new SessionStore(Path.Combine(brokenDir, "sessions.db"));
        var brokenLayout = new LayoutService(brokenStore);
        brokenStore.Dispose();

        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        var transport = new RecordingTransport();
        new LayoutHandler(new MessageSender(transport, JsonOptions()), brokenLayout)
            .Register((type, h) => handlers[type] = h);

        await handlers["desktop:restore"](
            JsonDocument.Parse("""{ "correlationId": "corr-r2" }""").RootElement);

        using var doc = JsonDocument.Parse(Assert.Single(transport.Messages));
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("desktop:restore:error", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("corr-r2", payload.GetProperty("correlationId").GetString());
        // Allowlisted text, never the exception's own message (AGENTS.md security requirement 3).
        Assert.Equal(LayoutHandler.RestoreFailed, payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// The E2E seam produces the identical failure reply, so a Playwright run can exercise the
    /// error + retry UI that a SQLITE_BUSY cannot be provoked into producing on demand. The flag
    /// is injected rather than read from the environment here: the env var is captured into a
    /// static once per process, which a test must not depend on mutating.
    /// </summary>
    [Fact]
    public async Task Restore_WithTheE2eFailureSeam_RepliesTheSameRestoreError()
    {
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        var transport = new RecordingTransport();
        new LayoutHandler(new MessageSender(transport, JsonOptions()), _layout, failRestore: true)
            .Register((type, h) => handlers[type] = h);

        await handlers["desktop:restore"](
            JsonDocument.Parse("""{ "correlationId": "corr-r3" }""").RootElement);

        using var doc = JsonDocument.Parse(Assert.Single(transport.Messages));
        Assert.Equal("desktop:restore:error", doc.RootElement.GetProperty("type").GetString());
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("corr-r3", payload.GetProperty("correlationId").GetString());
        Assert.Equal(LayoutHandler.RestoreFailed, payload.GetProperty("error").GetString());
    }

    // -- Mutations that throw -------------------------------------------------

    /// <summary>
    /// A layout mutation that throws (SQLITE_BUSY from a second process on the same sessions.db)
    /// is answered on <c>{method}:error</c> with every id the request carried — the only thing that
    /// lets the window that changed its layout optimistically learn the change did not land — and
    /// never the exception's own text. Dispatched through the real <see cref="MessageDispatcher"/>.
    /// </summary>
    [Theory]
    [InlineData("desktop:rename", """{ "id": "d1", "name": "Renamed", "correlationId": "corr-m1", "desktopId": "d1" }""")]
    [InlineData("desktop:removeProcess", """{ "processId": "p1", "correlationId": "corr-m1", "desktopId": "d1" }""")]
    [InlineData("desktop:forgetAttachment", """{ "id": "a1", "correlationId": "corr-m1", "desktopId": "d1" }""")]
    public async Task Mutation_WhenTheLayoutThrows_IsAnsweredWithTheRequestsIds(string type, string payloadJson)
    {
        var brokenDir = Path.Combine(_tempDir, $"broken-{Guid.NewGuid():N}");
        Directory.CreateDirectory(brokenDir);
        var brokenStore = new SessionStore(Path.Combine(brokenDir, "sessions.db"));
        var brokenLayout = new LayoutService(brokenStore);
        brokenStore.Dispose();

        var transport = new RecordingTransport();
        using var dispatcher = new MessageDispatcher(transport);
        new LayoutHandler(dispatcher.Sender, brokenLayout)
            .Register((t, h) => dispatcher.RegisterHandler(t, h));

        transport.Receive($$"""{ "type": "{{type}}", "payload": {{payloadJson}} }""");

        var raw = await transport.WaitFor(m => Parse(m).Type == $"{type}:error");
        var payload = Parse(raw).Payload;
        Assert.Equal("corr-m1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("d1", payload.GetProperty("desktopId").GetString());
        Assert.Equal(LayoutHandler.LayoutWriteFailed, payload.GetProperty("error").GetString());
        // Whatever the store said stays in the log; the database file is never named on the wire.
        Assert.DoesNotContain("sessions.db", raw);
    }

    /// <summary>
    /// A layout command is SQLite I/O, and the dispatcher calls handlers on the transport read
    /// thread. With the database locked by another process the handler used to hold that thread
    /// for the whole busy wait — every later message, keystrokes included, behind it. The handler
    /// must hand back a pending task at once, then answer the failure when the wait gives up.
    /// </summary>
    [Fact]
    public async Task Mutation_AgainstALockedDatabase_DoesNotHoldTheCaller_AndReportsTheFailure()
    {
        await Invoke("desktop:create", """{ "id": "d1", "name": "Main" }""");
        // The give-up path, without the production 5s wait in front of it.
        _store.OverrideBusyTimeoutForTests(1);

        using var holder = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(_tempDir, "sessions.db")};Pooling=False");
        holder.Open();
        using (var begin = holder.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
        }

        var pending = _handlers["desktop:rename"](JsonDocument.Parse(
            """{ "id": "d1", "name": "Renamed", "correlationId": "corr-lock" }""").RootElement);
        // Returned without running the write: the store is locked, so a write on this thread
        // could not have finished yet.
        Assert.False(pending.IsCompleted);

        await pending.WaitAsync(TestTimeouts.Hang);
        using (var rollback = holder.CreateCommand())
        {
            rollback.CommandText = "ROLLBACK";
            rollback.ExecuteNonQuery();
        }

        var payload = Parse(await _transport.WaitFor(m => Parse(m).Type == "desktop:rename:error")).Payload;
        Assert.Equal("corr-lock", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Commands_RunInArrivalOrder_EvenWhenNotAwaitedOneByOne()
    {
        await Invoke("desktop:create", """{ "id": "d1", "name": "Main" }""");

        var add = _handlers["desktop:addProcess"](JsonDocument.Parse("""
            { "desktopId": "d1", "process": { "id": "p1", "name": "PS1", "type": "powershell" } }
            """).RootElement);
        var update = _handlers["desktop:updateProcess"](JsonDocument.Parse(
            """{ "processId": "p1", "cwd": "/srv" }""").RootElement);
        await Task.WhenAll(add, update).WaitAsync(TestTimeouts.Hang);

        Assert.Equal("/srv", _layout.GetLayout().Desktops.Single(d => d.Id == "d1").Processes.Single().Cwd);
    }

    [Fact]
    public async Task Mutation_WithACorrelationId_IsAnswered_AndWithoutOne_IsNot()
    {
        await Invoke("desktop:create", """{ "id": "d1", "name": "Main" }""");
        Assert.Empty(_transport.Messages);

        await Invoke("desktop:rename", """{ "id": "d1", "name": "Renamed", "correlationId": "corr-ok" }""");
        var msg = Last();
        Assert.Equal("desktop:rename:result", msg.Type);
        Assert.Equal("corr-ok", msg.Payload.GetProperty("correlationId").GetString());
    }

    // -- Restore round trip ---------------------------------------------------

    [Fact]
    public async Task Restore_RoundtripsActiveAndForeground()
    {
        await Invoke("desktop:create", """{ "id": "d1", "name": "Main" }""");
        await Invoke("desktop:create", """{ "id": "d2", "name": "Secondary" }""");
        await Invoke("desktop:addProcess", """
        { "desktopId": "d1", "process": { "id": "p1", "name": "PS1", "type": "powershell", "sourceKind": "local" } }
        """);
        await Invoke("desktop:addProcess", """
        { "desktopId": "d1", "process": { "id": "p2", "name": "PS2", "type": "powershell", "sourceKind": "local" } }
        """);
        await Invoke("desktop:setForeground", """{ "desktopId": "d1", "processId": "p1" }""");
        await Invoke("desktop:setActive", """{ "id": "d1" }""");

        await Invoke("desktop:restore", "{}");
        var msg = Last();
        var desktops = msg.Payload.GetProperty("desktops").EnumerateArray().ToList();
        var d1 = desktops.Single(d => d.GetProperty("id").GetString() == "d1");
        var d2 = desktops.Single(d => d.GetProperty("id").GetString() == "d2");
        Assert.True(d1.GetProperty("isActive").GetBoolean());
        Assert.False(d2.GetProperty("isActive").GetBoolean());
        var procs = d1.GetProperty("processes");
        Assert.True(procs[0].GetProperty("isForeground").GetBoolean());
        Assert.False(procs[1].GetProperty("isForeground").GetBoolean());
    }

    // -- Commands -------------------------------------------------------------

    [Fact]
    public async Task Create_AddsDesktopAndActivates()
    {
        var before = _layout.GetLayout().Desktops.Count;
        await Invoke("desktop:create", """{ "name": "Work" }""");
        var layout = _layout.GetLayout();
        Assert.Equal(before + 1, layout.Desktops.Count);
        Assert.Equal("Work", layout.Desktops.Single(d => d.Id == layout.ActiveDesktopId).Name);
    }

    [Fact]
    public async Task Rename_ChangesName()
    {
        var id = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:rename", $$"""{ "id": "{{id}}", "name": "Renamed" }""");
        Assert.Equal("Renamed", _layout.GetLayout().Desktops[0].Name);
    }

    /// <summary>
    /// Closing a tab DETACHES it. It used to delete the desktop, which left its sessions running
    /// in the daemon with nothing pointing at them — work you could neither see nor stop.
    /// </summary>
    [Fact]
    public async Task Close_DetachesRatherThanDeleting()
    {
        var first = _layout.GetLayout().Desktops[0].Id;
        var second = _layout.CreateDesktop("B");

        await Invoke("desktop:close", $$"""{ "id": "{{second}}" }""");

        var layout = _layout.GetLayout();
        // Still there, and still holding everything it had — just not a tab.
        var detached = Assert.Single(layout.Desktops, d => d.Id == second);
        Assert.NotNull(detached.DetachedAt);
        Assert.Single(layout.Desktops, d => d.DetachedAt is null);
        Assert.Equal(first, layout.ActiveDesktopId);
    }

    [Fact]
    public async Task Close_OfTheLastTab_AdoptsTheReplacementTheGuiRendered()
    {
        var only = _layout.GetLayout().Desktops[0].Id;

        await Invoke("desktop:close",
            $$"""{ "id": "{{only}}", "replacementId": "gui-tab", "replacementName": "Desktop 2" }""");

        var layout = _layout.GetLayout();
        var attached = Assert.Single(layout.Desktops, d => d.DetachedAt is null);
        Assert.Equal("gui-tab", attached.Id);
        Assert.Equal("gui-tab", layout.ActiveDesktopId);
    }

    /// <summary>
    /// B6a: the close carries what was live and blocked in the desktop, and the detached list
    /// (desktop:restored) hands it back, so the Closed-here row can say "1 agent was working".
    /// </summary>
    [Fact]
    public async Task Close_KeepsTheCloseSummary_AndRestoreReturnsIt()
    {
        _layout.GetLayout();
        var second = _layout.CreateDesktop("B");

        await Invoke("desktop:close", $$"""
            { "id": "{{second}}",
              "closeSummary": { "live": { "agent": 1, "terminal": 2, "task": 0 }, "blocked": { "agent": 1 } } }
            """);
        await Invoke("desktop:restore", """{ "correlationId": "r1" }""");

        var msg = Last();
        Assert.Equal("desktop:restored", msg.Type);
        var desktop = msg.Payload.GetProperty("desktops").EnumerateArray()
            .Single(d => d.GetProperty("id").GetString() == second);
        var summary = desktop.GetProperty("closeSummary");
        Assert.Equal(1, summary.GetProperty("live").GetProperty("agent").GetInt32());
        Assert.Equal(2, summary.GetProperty("live").GetProperty("terminal").GetInt32());
        // A zero count is not stored: an absent kind means zero.
        Assert.False(summary.GetProperty("live").TryGetProperty("task", out _));
        Assert.Equal(1, summary.GetProperty("blocked").GetProperty("agent").GetInt32());

        // An attached desktop has none.
        var attached = msg.Payload.GetProperty("desktops").EnumerateArray()
            .First(d => d.GetProperty("id").GetString() != second);
        Assert.False(attached.TryGetProperty("closeSummary", out var none) && none.ValueKind != JsonValueKind.Null);
    }

    /// <summary>
    /// The tab has already left the window when desktop:close is sent, so a summary the backend
    /// cannot accept must never refuse the close: the desktop is detached without one.
    /// </summary>
    [Theory]
    [InlineData("""[1, 2]""")]
    [InlineData("""{ "live": { "Agent!": 1 } }""")]
    [InlineData("""{ "live": { "agent": -1 } }""")]
    [InlineData("""{ "live": { "agent": 1.5 } }""")]
    [InlineData("""{ "blocked": { "agent": 100001 } }""")]
    [InlineData("""{ "live": "agent" }""")]
    public async Task Close_WithAMalformedSummary_StillDetaches_WithoutOne(string summaryJson)
    {
        _layout.GetLayout();
        var second = _layout.CreateDesktop("B");

        await Invoke("desktop:close", $$"""{ "id": "{{second}}", "correlationId": "c1", "closeSummary": {{summaryJson}} }""");

        Assert.Equal("desktop:close:result", Last().Type);
        var detached = Assert.Single(_layout.GetLayout().Desktops, d => d.Id == second);
        Assert.NotNull(detached.DetachedAt);
        Assert.Null(detached.CloseSummary);
    }

    [Fact]
    public async Task Reattach_BringsADetachedDesktopBack()
    {
        _layout.GetLayout();
        var second = _layout.CreateDesktop("B");
        await Invoke("desktop:close", $$"""{ "id": "{{second}}" }""");

        await Invoke("desktop:reattach", $$"""{ "id": "{{second}}" }""");

        var layout = _layout.GetLayout();
        Assert.Null(Assert.Single(layout.Desktops, d => d.Id == second).DetachedAt);
        Assert.Equal(second, layout.ActiveDesktopId);

        // The tab is rebuilt client-side from a restore-shaped reply naming that ONE desktop.
        // Nothing renders the desktop:layout broadcast, so without this the Detached entry
        // vanished and no tab appeared.
        var reply = _transport.Messages
            .Select(m => JsonDocument.Parse(m))
            .Last(d => d.RootElement.GetProperty("type").GetString() == "desktop:reattached");
        var payload = reply.RootElement.GetProperty("payload");
        Assert.Equal(second, payload.GetProperty("id").GetString());
        var only = Assert.Single(payload.GetProperty("desktops").EnumerateArray());
        Assert.Equal(second, only.GetProperty("id").GetString());
        // Null fields are dropped on the wire, so "attached" is absent-or-null.
        Assert.False(only.TryGetProperty("detachedAt", out var detachedAt)
            && detachedAt.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task Reattach_EchoesTheRequestsCorrelationId()
    {
        _layout.GetLayout();
        var second = _layout.CreateDesktop("B");
        await Invoke("desktop:close", $$"""{ "id": "{{second}}" }""");

        await Invoke("desktop:reattach", $$"""{ "id": "{{second}}", "correlationId": "corr-reattach" }""");

        var msg = Last();
        Assert.Equal("desktop:reattached", msg.Type);
        Assert.Equal("corr-reattach", msg.Payload.GetProperty("correlationId").GetString());
        Assert.Equal(second, msg.Payload.GetProperty("id").GetString());
    }

    /// <summary>
    /// The frontend rebuilds the tab from <c>desktop:reattached</c>. Sending it for a desktop that
    /// was never detached replaced the live tab with a restore of itself, so a no-op reattach is
    /// answered with an error, not a reply that looks like success.
    /// </summary>
    [Fact]
    public async Task Reattach_AlreadyAttached_RepliesErrorNotReattached()
    {
        var only = _layout.GetLayout().Desktops[0].Id;
        _transport.Messages.Clear();

        await Invoke("desktop:reattach", $$"""{ "id": "{{only}}", "correlationId": "corr-noop" }""");

        var msg = Assert.Single(_transport.Messages.Select(Parse));
        Assert.Equal("desktop:reattach:error", msg.Type);
        Assert.Equal(LayoutHandler.ReattachAlreadyAttached, msg.Payload.GetProperty("error").GetString());
        Assert.Equal("corr-noop", msg.Payload.GetProperty("correlationId").GetString());
        Assert.DoesNotContain(_transport.Messages.Select(Parse), m => m.Type == "desktop:reattached");
    }

    [Fact]
    public async Task Reattach_UnknownDesktop_RepliesErrorNotReattached()
    {
        _layout.GetLayout();
        _transport.Messages.Clear();

        await Invoke("desktop:reattach", """{ "id": "no-such-desktop", "correlationId": "corr-missing" }""");

        var msg = Assert.Single(_transport.Messages.Select(Parse));
        Assert.Equal("desktop:reattach:error", msg.Type);
        Assert.Equal(LayoutHandler.ReattachUnknownDesktop, msg.Payload.GetProperty("error").GetString());
        Assert.Equal("corr-missing", msg.Payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Reattach_MissingId_RepliesError()
    {
        _layout.GetLayout();
        _transport.Messages.Clear();

        await Invoke("desktop:reattach", """{ "correlationId": "corr-noid" }""");

        var msg = Assert.Single(_transport.Messages.Select(Parse));
        Assert.Equal("desktop:reattach:error", msg.Type);
        Assert.Equal("corr-noid", msg.Payload.GetProperty("correlationId").GetString());
    }

    private static ParsedMessage Parse(string raw)
    {
        var doc = JsonDocument.Parse(raw);
        return new ParsedMessage(
            doc.RootElement.GetProperty("type").GetString()!,
            doc.RootElement.GetProperty("payload"));
    }

    [Fact]
    public async Task Shutdown_RemovesTheDesktop()
    {
        var first = _layout.GetLayout().Desktops[0].Id;
        var second = _layout.CreateDesktop("B");

        await Invoke("desktop:shutdown", $$"""{ "id": "{{second}}" }""");

        var layout = _layout.GetLayout();
        Assert.Single(layout.Desktops);
        Assert.Equal(first, layout.Desktops[0].Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_AfterReload_WaitsForStopAndRetainsOnFailure(bool fail)
    {
        var id = _layout.CreateDesktop("Detached");
        _layout.AddProcess(id, new DesktopProcess { Id = "owner", DesktopId = id, Name = "PS", Type = "powershell" });
        _layout.DetachDesktop(id);
        var reloaded = new LayoutService(_store);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new LayoutHandler(new MessageSender(_transport, JsonOptions()), reloaded,
            stopDesktop: async (desktop, bindings, _, _) =>
            {
                Assert.Equal(id, desktop.Id);
                Assert.Equal("owner", Assert.Single(desktop.Processes).Id);
                Assert.NotNull(desktop.DetachedAt);
                Assert.Empty(bindings);
                await stopped.Task.WaitAsync(TestTimeouts.Hang);
                return DesktopStopOutcome.None;
            });
        handler.Register((type, h) => _handlers[type] = h);
        var shutdown = Invoke("desktop:shutdown", $$"""{"id":"{{id}}","correlationId":"stop-1"}""");
        Assert.Contains(reloaded.GetLayout().Desktops, d => d.Id == id);
        if (fail) stopped.SetException(new IOException("private-host-detail"));
        else stopped.SetResult();
        await shutdown;
        Assert.Equal(fail, reloaded.GetLayout().Desktops.Any(d => d.Id == id));
        Assert.Equal(fail ? "desktop:shutdown:error" : "desktop:shutdown:result", Last().Type);
        Assert.Equal("stop-1", Last().Payload.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("private-host-detail", _transport.Messages[^1]);
    }

    /// <summary>
    /// A failed stop keeps the desktop so the user can retry. A host that cannot be reached — a
    /// decommissioned VM — or a legacy chat record whose daemon is gone makes every retry fail
    /// after the full connect deadline, so the user-confirmed <c>force</c> path must forget the
    /// rows it could not verify. Without it the desktop was retained forever.
    /// </summary>
    [Fact]
    public async Task Shutdown_ForceForgetsTheDesktopAfterAFailedStop()
    {
        var id = _layout.CreateDesktop("Unreachable");
        _layout.AddProcess(id, new DesktopProcess { Id = "owner", DesktopId = id, Name = "PS", Type = "powershell" });
        var handler = new LayoutHandler(new MessageSender(_transport, JsonOptions()), _layout,
            stopDesktop: (_, _, _, _) => throw new IOException("host unreachable"));
        handler.Register((type, h) => _handlers[type] = h);

        await Invoke("desktop:shutdown", $$"""{"id":"{{id}}","correlationId":"stop-1"}""");
        Assert.Equal("desktop:shutdown:error", Last().Type);
        Assert.Contains(_layout.GetLayout().Desktops, d => d.Id == id);
        Assert.DoesNotContain("host unreachable", _transport.Messages[^1]);

        await Invoke("desktop:shutdown", $$"""{"id":"{{id}}","force":true}""");
        Assert.Equal("desktop:shutdown:result", Last().Type);
        Assert.DoesNotContain(_layout.GetLayout().Desktops, d => d.Id == id);
    }

    [Fact]
    public async Task Shutdown_DoesNotForgetWorkAddedDuringStop()
    {
        var id = _layout.CreateDesktop("Changing");
        var handler = new LayoutHandler(new MessageSender(_transport, JsonOptions()), _layout,
            stopDesktop: (_, _, _, _) =>
            {
                _layout.AddProcess(id, new DesktopProcess { Id = "new-work", DesktopId = id, Name = "PS", Type = "powershell" });
                return Task.FromResult(DesktopStopOutcome.None);
            });
        handler.Register((type, h) => _handlers[type] = h);
        await Invoke("desktop:shutdown", $$"""{"id":"{{id}}"}""");
        Assert.Equal("desktop:shutdown:error", Last().Type);
        Assert.Contains(_layout.GetLayout().Desktops, d => d.Id == id);
    }

    [Fact]
    public async Task Shutdown_ForwardsOnlyBindingsForThisDesktop()
    {
        var id = _layout.CreateDesktop("Raw");
        _layout.AddProcess(id, new DesktopProcess { Id = "raw", DesktopId = id, Name = "PTY", Type = "pty" });
        var called = false;
        var handler = new LayoutHandler(new MessageSender(_transport, JsonOptions()), _layout,
            stopDesktop: (_, bindings, _, _) =>
            {
                Assert.Equal(new DesktopProcessBinding("raw", "live-session", null), Assert.Single(bindings));
                called = true;
                return Task.FromResult(DesktopStopOutcome.None);
            });
        handler.Register((type, h) => _handlers[type] = h);
        await Invoke("desktop:shutdown", $$"""{"id":"{{id}}","bindings":[{"id":"raw","sessionId":"live-session"}]}""");
        Assert.True(called);
        Assert.Equal("desktop:shutdown:result", Last().Type);
    }

    /// <summary>
    /// A binding for a process this layout snapshot does not know about is a race with
    /// addProcess (the frontend already knows about a process that has not finished persisting),
    /// not a malformed request. Rejecting the whole shutdown over it used to throw away every
    /// other binding too; it must be ignored (and logged) instead.
    /// </summary>
    [Fact]
    public async Task Shutdown_IgnoresUnknownBindings_RatherThanRejectingTheWholeRequest()
    {
        var id = _layout.CreateDesktop("Raw");
        _layout.AddProcess(id, new DesktopProcess { Id = "raw", DesktopId = id, Name = "PTY", Type = "pty" });
        List<DesktopProcessBinding>? seen = null;
        var handler = new LayoutHandler(new MessageSender(_transport, JsonOptions()), _layout,
            stopDesktop: (_, bindings, _, _) =>
            {
                seen = bindings.ToList();
                return Task.FromResult(DesktopStopOutcome.None);
            });
        handler.Register((type, h) => _handlers[type] = h);

        await Invoke("desktop:shutdown", $$"""
            {"id":"{{id}}","bindings":[
                {"id":"foreign","sessionId":"live-session"},
                {"id":"raw","sessionId":"other-session"}
            ]}
            """);

        Assert.Equal("desktop:shutdown:result", Last().Type);
        Assert.Equal(new DesktopProcessBinding("raw", "other-session", null), Assert.Single(seen!));
    }

    [Fact]
    public async Task Shutdown_AllowsExitNotificationsToRemoveStoppedRows()
    {
        var id = _layout.CreateDesktop("Exiting");
        _layout.AddProcess(id, new DesktopProcess { Id = "exiting", DesktopId = id, Name = "PTY", Type = "pty" });
        var handler = new LayoutHandler(new MessageSender(_transport, JsonOptions()), _layout,
            stopDesktop: (_, _, _, _) =>
            {
                _layout.RemoveProcess("exiting");
                return Task.FromResult(DesktopStopOutcome.None);
            });
        handler.Register((type, h) => _handlers[type] = h);
        await Invoke("desktop:shutdown", $$"""{"id":"{{id}}"}""");
        Assert.Equal("desktop:shutdown:result", Last().Type);
        Assert.DoesNotContain(_layout.GetLayout().Desktops, d => d.Id == id);
    }

    [Fact]
    public async Task SetActive_ChangesActiveDesktop()
    {
        var first = _layout.GetLayout().Desktops[0].Id;
        var second = _layout.CreateDesktop("B");
        await Invoke("desktop:setActive", $$"""{ "id": "{{first}}" }""");
        Assert.Equal(first, _layout.GetLayout().ActiveDesktopId);
    }

    [Fact]
    public async Task AddProcess_ThenSetForeground_ThenRemove()
    {
        var d = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "p1", "name": "PS", "type": "powershell" } }
        """);
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "p2", "name": "PTY", "type": "pty" } }
        """);
        Assert.Equal(2, _layout.GetLayout().Desktops[0].Processes.Count);

        await Invoke("desktop:setForeground", $$"""{ "desktopId": "{{d}}", "processId": "p2" }""");
        Assert.Equal("p2", _layout.GetLayout().Desktops[0].ForegroundProcessId);

        await Invoke("desktop:removeProcess", """{ "processId": "p2" }""");
        var desktop = _layout.GetLayout().Desktops[0];
        Assert.Single(desktop.Processes);
        Assert.Equal("p1", desktop.ForegroundProcessId);
    }

    /// <summary>
    /// A desktop-level PTY's argv crosses the wire both ways as a string array — in on
    /// <c>desktop:addProcess</c>, out on <c>desktop:restore</c> — so a restart relaunches it with
    /// the arguments it was started with rather than a whitespace-split command.
    /// </summary>
    [Fact]
    public async Task AddProcess_Args_RoundTripThroughRestore()
    {
        var d = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "tile", "name": "pwsh", "type": "pty",
          "command": "pwsh", "args": ["-NoLogo", "-Command", "Write-Output 'a b'"] } }
        """);

        Assert.Equal(
            ["-NoLogo", "-Command", "Write-Output 'a b'"],
            _layout.GetLayout().Desktops[0].Processes.Single(p => p.Id == "tile").Args);

        await Invoke("desktop:restore", "{}");
        var proc = Last().Payload.GetProperty("desktops")[0].GetProperty("processes").EnumerateArray()
            .Single(p => p.GetProperty("id").GetString() == "tile");
        Assert.Equal(
            ["-NoLogo", "-Command", "Write-Output 'a b'"],
            proc.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray());
    }

    [Fact]
    public async Task AddProcess_ArgsWithANonString_IsNotRecorded()
    {
        var d = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "tile", "name": "x", "type": "pty",
          "command": "x", "args": ["-a", 3] } }
        """);

        Assert.Null(_layout.GetLayout().Desktops[0].Processes.Single(p => p.Id == "tile").Args);
    }

    [Fact]
    public async Task UpdateProcess_ChangesState()
    {
        var d = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "p1", "name": "PS", "type": "powershell" } }
        """);
        await Invoke("desktop:updateProcess", """{ "processId": "p1", "state": "exited" }""");
        Assert.Equal("exited", _layout.GetLayout().Desktops[0].Processes[0].State);
    }

    /// <summary>A rename used to stay in the frontend: the process came back under its old name.</summary>
    [Fact]
    public async Task UpdateProcess_Rename_IsPersisted_AndABlankNameChangesNothing()
    {
        var d = _layout.GetLayout().Desktops[0].Id;
        await Invoke("desktop:addProcess", $$"""
        { "desktopId": "{{d}}", "process": { "id": "p1", "name": "PS", "type": "powershell" } }
        """);
        await Invoke("desktop:updateProcess", """{ "processId": "p1", "name": "build box" }""");
        await Invoke("desktop:updateProcess", """{ "processId": "p1", "name": "  " }""");

        Assert.Equal("build box", new LayoutService(_store).GetLayout().Desktops[0].Processes[0].Name);
    }

    private sealed record ParsedMessage(string Type, JsonElement Payload);

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly List<string> _messages = new();
        /// <summary>A snapshot: layout commands now answer from a pool thread.</summary>
        public List<string> Messages { get { lock (_messages) return new(_messages); } }
        public event Action<string>? MessageReceived;
        public void Send(string message) { lock (_messages) _messages.Add(message); }

        /// <summary>The first message matching <paramref name="match"/>, waiting a bounded time for it.</summary>
        public async Task<string> WaitFor(Func<string, bool> match)
        {
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (true)
            {
                var found = Messages.FirstOrDefault(match);
                if (found is not null) return found;
                if (DateTime.UtcNow > deadline) throw new TimeoutException("expected message never arrived");
                await Task.Delay(20);
            }
        }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        internal void Suppress() => MessageReceived?.Invoke("");
        /// <summary>Delivers an inbound frame, as the socket would, to whatever dispatcher is attached.</summary>
        internal void Receive(string message) => MessageReceived?.Invoke(message);
    }
}
