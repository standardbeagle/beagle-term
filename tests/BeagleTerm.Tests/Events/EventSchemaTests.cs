using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Events;

/// <summary>
/// What the daemon puts on the wire is held to <c>tests/fixtures/event-schema.v1.json</c>, the file
/// <c>events_schema_test.go</c> holds beaglectl to. Events come from the real producers, serialised as the
/// wire serialises them. This validator implements only the subset the fixture's <c>$comment</c> lists.
/// </summary>
public sealed class EventSchemaTests
{
    private static JsonElement Schema()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "event-schema.v1.json"))).RootElement;
    }

    internal static JsonElement OnTheWire(BeagleEvent e) =>
        JsonDocument.Parse(JsonRpcProtocol.SerializeValue(e.Wire())).RootElement.Clone();

    // ---- the subset validator ---------------------------------------------------------------

    private static void Validate(JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        if (schema.TryGetProperty("const", out var c) && c.GetRawText() != value.GetRawText())
            errors.Add($"{path}: is {value.GetRawText()}, must be {c.GetRawText()}");
        if (schema.TryGetProperty("enum", out var en) && !en.EnumerateArray().Any(x => x.GetRawText() == value.GetRawText()))
            errors.Add($"{path}: {value.GetRawText()} is not one of the enum");
        if (schema.TryGetProperty("type", out var t))
        {
            var types = t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Select(x => x.GetString()!).ToArray() : [t.GetString()!];
            if (!types.Any(ty => IsType(ty, value)))
            {
                errors.Add($"{path}: {value.ValueKind} is not {string.Join("|", types)}");
                return;
            }
        }
        if (value.ValueKind == JsonValueKind.Null) return;
        if (schema.TryGetProperty("pattern", out var p) && value.ValueKind == JsonValueKind.String
            && !Regex.IsMatch(value.GetString()!, p.GetString()!))
            errors.Add($"{path}: '{value.GetString()}' does not match {p.GetString()}");
        if (schema.TryGetProperty("minimum", out var min) && value.ValueKind == JsonValueKind.Number && value.GetDouble() < min.GetDouble())
            errors.Add($"{path}: below {min}");
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var req))
                foreach (var r in req.EnumerateArray())
                    if (!value.TryGetProperty(r.GetString()!, out _)) errors.Add($"{path}: missing '{r.GetString()}'");
            var props = schema.TryGetProperty("properties", out var ps) ? ps : default;
            foreach (var prop in value.EnumerateObject())
            {
                if (props.ValueKind == JsonValueKind.Object && props.TryGetProperty(prop.Name, out var sub))
                    Validate(sub, prop.Value, path + "." + prop.Name, errors);
                else if (schema.TryGetProperty("additionalProperties", out var ap) && ap.ValueKind == JsonValueKind.False)
                    errors.Add($"{path}: unexpected '{prop.Name}'");
            }
        }
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var i = 0;
            foreach (var item in value.EnumerateArray()) Validate(items, item, $"{path}[{i++}]", errors);
        }
    }

    private static bool IsType(string type, JsonElement v) => type switch
    {
        "object" => v.ValueKind == JsonValueKind.Object,
        "array" => v.ValueKind == JsonValueKind.Array,
        "string" => v.ValueKind == JsonValueKind.String,
        "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _),
        "number" => v.ValueKind == JsonValueKind.Number,
        "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => v.ValueKind == JsonValueKind.Null,
        _ => throw new InvalidOperationException("the fixture uses a type the validator does not know: " + type),
    };

    /// <summary>The schema's complaints about one wire event; other suites hold their producers to it too.</summary>
    internal static List<string> ErrorsOf(JsonElement e)
    {
        var schema = Schema();
        var errors = new List<string>();
        Validate(schema, e, "$", errors);
        if (e.TryGetProperty("type", out var type) && e.TryGetProperty("data", out var data)
            && schema.GetProperty("dataByType").TryGetProperty(type.GetString()!, out var dataSchema))
            Validate(dataSchema, data, "$.data", errors);
        return errors;
    }

    // ---- the tests ----------------------------------------------------------------------------

    [Fact]
    public void TheSchemasTypes_AreTheDaemonsTypes()
    {
        var schema = Schema();
        var listed = schema.GetProperty("properties").GetProperty("type").GetProperty("enum").EnumerateArray().Select(x => x.GetString()!);
        Assert.Equal(EventTypes.Catalog.Order(), listed.Order());
        Assert.Equal(EventTypes.Catalog.Order(), schema.GetProperty("dataByType").EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public void TheExamples_Validate_AndTheValidatorRejectsWhatItShould()
    {
        foreach (var example in Schema().GetProperty("examples").EnumerateArray())
            Assert.Empty(ErrorsOf(example));

        var bad = JsonDocument.Parse("""{"v":2,"id":"x","at":-1,"source":{},"type":"nope","subject":{"paneId":"3","extra":1},"data":null}""").RootElement;
        var errors = ErrorsOf(bad);
        foreach (var needle in new[] { "$.v", "$.id", "$.at", "daemonInstanceId", "$.type", "$.subject.paneId", "'extra'" })
            Assert.Contains(errors, e => e.Contains(needle));
    }

    [Fact]
    public async Task WhatTheProducersEmit_Validates()
    {
        var bus = new EventBus();
        var events = new List<BeagleEvent>();

        // A custom event, through events.emit.
        var live = new HashSet<string> { "p1" };
        var rpc = new EventRpcHandler(bus, live.Contains);
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink) { AutoFlush = true });
        using (var doc = JsonDocument.Parse("""{"name":"build.done","payload":{"ok":true}}"""))
            await rpc.HandleAsync("events.emit", client, new JsonRpcRequest(1, "events.emit", doc.RootElement.Clone()), CancellationToken.None);

        // An operation finishing, and a process exiting.
        var store = new OperationStore();
        var processes = new ProcessRpcHandler(new(), new ConcurrentDictionary<string, ServerClient>(), operations: store) { Bus = bus };
        var operations = new OperationRpcHandler(store, processes, new ConcurrentDictionary<string, ServerClient>()) { Bus = bus };
        store.Begin("process", "p2", "sm1", "make");
        store.Complete("p2", 0, null);
        processes.OnProcessExited("sm1", "p2", 0);

        // A pane opening and closing, with its tags on the subject and a desktop resolved.
        var panes = new PaneRegistry();
        panes.Changed = (pid, pane, opened) => bus.Emit(opened ? EventTypes.PaneOpened : EventTypes.PaneClosed,
            new EventSubject(pid, PaneRegistry.PaneId(pane.Number), "sm1", "d-1", ["team:refactor"]),
            new { window = PaneRegistry.WindowId(pane.Window), title = pane.Title });
        panes.Bind("p3", 4, 2, "build");
        panes.Forget("p3");

        // A lease granted, one queued behind it, and both released when the holder's terminal goes.
        var table = new BeagleTerm.SessionServer.Fleet.FleetLeaseTable(null, [new("basebox-win", "e2e-windows")]);
        using (var fleet = new BeagleTerm.SessionServer.Fleet.FleetRpcHandler(table, null, new DesktopChangeFeed(), _ => true, _ => "claude") { Bus = bus })
        {
            var holder = new BeagleTerm.SessionServer.Fleet.FleetHolder("local", "p4", "claude");
            table.Request(holder, "basebox-win", "e2e run");
            table.Request(holder, "e2e-windows", null);
            fleet.OnProcessGone("p4");
        }

        // A build recognised, updated with a diagnostic, and finished failed.
        var checks = new BeagleTerm.SessionServer.Checks.CheckRpcHandler(
            new BeagleTerm.SessionServer.Checks.CheckTracker(new BeagleTerm.SessionServer.Checks.CheckStore(), _ => "/repo")) { Bus = bus };
        var check = checks.Store.Begin(new BeagleTerm.SessionServer.Checks.CheckRun
        {
            Id = "chk-1", Kind = "build", Tool = "dotnet", Command = "dotnet build -p:Secret=COMMAND-LINE-MUST-NOT-LEAK", RepoRoot = "/repo",
            ProcessId = "p5", SessionManagerId = "sm1", StartedAt = DateTime.UtcNow,
        });
        checks.Store.Update(check.Id, new(1, 0, 0, 0, 0), [new("a.cs", 1, 1, "error", "CS1", "DIAGNOSTIC-TEXT-MUST-NOT-LEAK")], [], false);
        checks.Store.Finish(check.Id, "failed", 1);
        // A reservation in a (fake) tman: waiting, admitted, then cancelled by the user and ended.
        var launcher = new BeagleTerm.Tests.Fleet.FleetAllocationRpcTests.FakeLauncher();
        using var alloc = await BeagleTerm.Tests.Fleet.FleetAllocationRpcTests.NewAllocations(launcher);
        using (var allocating = new BeagleTerm.SessionServer.Fleet.FleetRpcHandler(null, null, new DesktopChangeFeed(), _ => true, _ => "claude",
            allocations: alloc) { Bus = bus })
        {
            var window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(new MemoryStream()) { AutoFlush = true });
            Assert.True(window.TryDeclareWindow());
            using (var doc = JsonDocument.Parse("""{"kind":"build"}"""))
                await allocating.HandleAsync("fleet.reserve", window, new JsonRpcRequest(2, "fleet.reserve", doc.RootElement.Clone()), CancellationToken.None);
            var hold = Assert.Single(alloc.Holds.List());
            launcher.Last().Say("tman: holding 2 cores in default");
            using (var doc = JsonDocument.Parse($$"""{"allocationId":"{{hold.Id}}","force":"user"}"""))
                await allocating.HandleAsync("fleet.cancel", window, new JsonRpcRequest(3, "fleet.cancel", doc.RootElement.Clone()), CancellationToken.None);
        }
        Assert.Contains(bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetWaiting);
        Assert.Contains(bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetAdmitted);
        Assert.Contains(bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetEnded);
        Assert.Contains(bus.Recent(EventFilter.Everything), e => e.Type == EventTypes.FleetCancelled);

        events.AddRange(bus.Recent(EventFilter.Everything));
        Assert.Contains(events, e => e.Type == EventTypes.CheckStarted);
        Assert.Contains(events, e => e.Type == EventTypes.CheckUpdated);
        Assert.Contains(events, e => e.Type == EventTypes.CheckFinished);
        // Events never carry a command line or terminal output. The needles must be text nothing else on the
        // wire can spell: the wire carries this process's daemon instance id (32 random hex digits) and the
        // machine name, and the diagnostic used to be "bad" -- all three hex digits, so ~0.7% of test processes
        // drew an instance id containing it and failed here with nothing leaked.
        Assert.DoesNotContain(events.Where(e => e.Type.StartsWith("check.", StringComparison.Ordinal)),
            e => JsonRpcProtocol.SerializeValue(e.Wire()).Contains("MUST-NOT-LEAK", StringComparison.Ordinal));
        Assert.Contains(events, e => e.Type == EventTypes.Custom);
        Assert.Contains(events, e => e.Type == EventTypes.OperationFinished);
        Assert.Contains(events, e => e.Type == EventTypes.ProcessExited);
        Assert.Contains(events, e => e.Type == EventTypes.PaneClosed);
        Assert.Contains(events, e => e.Type == EventTypes.FleetQueued);
        Assert.Contains(events, e => e.Type == EventTypes.FleetLeased);
        Assert.Contains(events, e => e.Type == EventTypes.FleetReleased);
        foreach (var e in events)
        {
            var errors = ErrorsOf(OnTheWire(e));
            Assert.True(errors.Count == 0, e.Type + ": " + string.Join("; ", errors));
        }
        GC.KeepAlive(operations);
    }
}
