using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.Store;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/one-console.kdl against a daemon's desktops: a DesktopRpcHandler over a LayoutService on a desktops.db in a
/// temp directory, never the user's. The older build is the store alone: it writes the rows and the waiting command as
/// that build did, before the handler exists.
///
/// The environment's own rule, stood in for here: one daemon owns the desktops, so the older build acts only before the
/// start and this build's requests are answered only after it.
///
/// Bindings:
///   openInOlderBuild     the shell's row, written to the store beside the CLI's
///   acceptInOlderBuild   the command, waiting in `same`'s own order in the store
///   start                the LayoutService over that store (again: a restarted daemon)
///   add                  desktop.addProcess
///   forget               desktop.forgetSpareShell
/// Observed: desktop.list (each row's role and the CLI's machines) and desktop.consoleRead; before the start, the store.
/// </summary>
sealed class OneConsoleDriver : IScenarioDriver
{
    public const string Fixture = "older-desktop-with-a-console";

    private const string Cli = "cli", Same = "same", Far = "far", FarHost = "dev@farhost", Line = "line";

    private readonly string _dir;
    private readonly SessionStore _store;
    private readonly string _desktop;
    private readonly Peer _user = new();
    /// <summary>The shells that were made: one without a row now is gone, not absent.</summary>
    private readonly HashSet<string> _added = new(StringComparer.Ordinal);
    private DesktopRpcHandler? _handler;

    public OneConsoleDriver(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        _store = new SessionStore(Path.Combine(dir, "desktops.db"));
        var layout = new LayoutService(_store, keepsAWindowTab: false);
        _desktop = layout.CreateDesktop("statewalk");
        layout.AddProcess(_desktop, Shell(Cli));
        layout.EnsureConsole(Cli, "local", ConsoleSettings.PsBash);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private DesktopProcess Shell(string id) => new()
    {
        Id = id, DesktopId = _desktop, Name = id, Type = "powershell", State = "running", SessionKey = "session-" + id,
        SourceKind = id == Far ? "ssh" : "local", SourceUri = id == Far ? $"workspace://{FarHost}" : null,
    };

    public async Task<Reply> PerformAsync(Request r)
    {
        var id = r.Instance!;
        // One daemon owns the desktops at a time: before the start nobody answers this build's requests, and after it the
        // older build has been replaced.
        if (r.Action is "add" or "forget" && _handler is null) return Reply.Refused("not-running", "no daemon of this build answers yet");
        if (r.Action is "openInOlderBuild" or "acceptInOlderBuild" && _handler is not null)
            return Reply.Refused("replaced", "the older daemon has been replaced");
        switch (r.Action)
        {
            case "openInOlderBuild":
                _added.Add(id);
                _store.UpsertDesktopProcess(Shell(id));
                return Reply.Done();
            case "acceptInOlderBuild":
                return _store.AcceptConsoleCommand(Same, Line, "local", "make", ConsolePlaces.Inline, DateTime.UtcNow) is null
                    ? Reply.Refused("unknown-console", "the older build has no second window to accept in") : Reply.Done();
            case "start":
                _handler = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false));
                return Reply.Done();
            case "add":
            {
                _added.Add(id);
                var shell = Shell(id);
                return Answer(await CallAsync("desktop.addProcess", new JsonObject
                {
                    ["desktopId"] = _desktop,
                    ["process"] = new JsonObject
                    {
                        ["id"] = shell.Id, ["type"] = shell.Type, ["name"] = shell.Name, ["sessionKey"] = shell.SessionKey,
                        ["sourceKind"] = shell.SourceKind, ["sourceUri"] = shell.SourceUri,
                    },
                }));
            }
            case "forget":
                return Answer(await CallAsync("desktop.forgetSpareShell", new JsonObject { ["consoleId"] = Cli, ["processId"] = id }));
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private Task<JsonElement> CallAsync(string method, JsonObject args) => Rpc.CallAsync(_handler!, _user, method, args);

    private static Reply Answer(JsonElement frame) => Rpc.Refusal(frame) ?? Reply.Done();

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Daemon") return Reply.Ok(_handler is null ? "Stopped" : "Up");
        if (_handler is null) return Reply.Ok(Stored(machine, instance));

        var listed = await CallAsync("desktop.list", new JsonObject());
        if (Rpc.Refusal(listed) is { } refused) return Reply.Fault($"desktop.list refused: {refused.Code}");
        var rows = listed.GetProperty("result").GetProperty("desktops").EnumerateArray()
            .Single(d => d.GetProperty("id").GetString() == _desktop).GetProperty("processes").EnumerateArray().ToList();
        var hosts = _store.GetDesktopProcess(Cli)!.Console!.Hosts;
        if (machine == "Line") return Reply.Ok(await LineAsync(hosts));

        var row = rows.FirstOrDefault(p => p.GetProperty("id").GetString() == instance);
        if (row.ValueKind == JsonValueKind.Undefined) return Reply.Ok(_added.Contains(instance) ? "Gone" : "Absent");
        if (row.GetProperty("role").GetString() != CliRoles.MachineShell) return Reply.Ok("Window");
        if (row.GetProperty("sessionKey").GetString() != "session-" + instance) return Reply.Ok("Other(another session)");
        return Reply.Ok(hosts.SingleOrDefault(h => h.ProcessId == instance) switch
        {
            null => "Other(no machine names it)",
            { Closed: true } => "Spare",
            _ => "Machine",
        });
    }

    private string Stored(string machine, string instance)
    {
        if (machine == "Line") return _store.ReadConsoleQueue(Same).Count == 0 ? "None" : "Held";
        return _store.GetDesktopProcess(instance) is null ? "Absent" : "Window";
    }

    private async Task<string> LineAsync(IReadOnlyList<ConsoleHost> hosts)
    {
        if (_store.ReadConsoleQueue(Same).Count > 0) return "Held";
        var read = await CallAsync("desktop.consoleRead", new JsonObject { ["consoleId"] = Cli });
        if (Rpc.Refusal(read) is { } refused) return $"Other({refused.Code})";
        var line = read.GetProperty("result").GetProperty("result").GetProperty("queue").EnumerateArray()
            .FirstOrDefault(e => e.GetProperty("requestId").GetString() == Line);
        if (line.ValueKind == JsonValueKind.Undefined) return "None";
        var host = line.GetProperty("hostKey").GetString();
        return line.GetProperty("state").GetString() == ConsoleQueueStates.Waiting && hosts.Any(h => !h.Closed && h.HostKey == host)
            ? "Queued" : "Other(not waiting on an open machine)";
    }
}
