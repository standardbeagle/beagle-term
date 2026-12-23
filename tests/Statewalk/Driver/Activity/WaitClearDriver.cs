using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/needs-you-clear-race.kdl against one claude terminal and the daemons that hold it in turn, each a
/// ProcessRpcHandler with its own activity tick (ActivityPublisher), on one test clock. A hand-over is the donor's
/// DescribeForHandover through the manifest's JSON into the next one's RestoreActivity and AdoptHandedOver, as a live
/// upgrade does it.
///
/// Bindings:
///   asks           a Notification hook with the words "Allow?", and a tick
///   asksAgain      "y" typed by the window that holds the terminal, then the same hook with the same words, and a tick
///   replaces       the same hook with the words "Delete it?", nothing typed, and a tick
///   reportsAgain   the same hook with the same words, nothing typed, and a tick
///   see            process.listActivity from a window: the ask it is shown
///   clearLands     process.setAttention {processId, clear: the ask seen}
///   handsOver      the hand-over, a minute later
/// Observed: the terminal's `attention` in process.listActivity, asked over a new connection every time (a reload or a
/// reconnect): which ask it names, and whether that one is cleared.
/// </summary>
sealed class WaitClearDriver : IScenarioDriver
{
    public const string Fixture = "a-cleared-ask";

    /// <summary>One daemon's half: its handler, its tick and the terminal as it holds it.</summary>
    private sealed record Holder(ProcessRpcHandler Processes, ActivityPublisher Publisher, ManagedProcess Term,
        ConcurrentDictionary<string, ServerClient> Clients, Peer Window, Peer Self);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _id = "sw-clear-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly List<Holder> _all = [];
    private readonly Dictionary<string, (string State, long Ask)> _clears = [];
    private Holder _now;
    private long? _first;

    public WaitClearDriver()
    {
        _token = ProcessTokens.Issue(_id);
        _now = NewHolder();
        _now.Processes.SeedProcessForTest(_now.Term);
        _now.Processes.SeedOwnerForTest(_id, _now.Window.Client.Id);
        _now.Publisher.Poll(Now);
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private Holder NewHolder()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var processes = new ProcessRpcHandler(new(), clients) { ActivityClock = _time };
        var publisher = new ActivityPublisher(processes);
        var window = new Peer(clients);
        window.Client.TryDeclareWindow();
        var term = new ManagedProcess(new ProcessModel
        {
            Id = _id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, new FeedPty(pid: 1), onExited: null, hasScreen: true) { ProcessTable = () => [], StatusClock = _time };
        term.AttachAndStartReading(window.Client);
        var holder = new Holder(processes, publisher, term, clients, window, new Peer(clients));
        _all.Add(holder);
        return holder;
    }

    public void Dispose()
    {
        ProcessTokens.Revoke(_id);
        foreach (var h in _all)
        {
            h.Publisher.Dispose();
            try { h.Term.Dispose(); } catch (Exception) { }
        }
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        switch (r.Action)
        {
            case "asks":
                if (await AskAsync() is { } a) return a;
                _first = (await AttentionAsync())?.Ask;
                return _first is null ? Reply.Fault("the terminal asks and no ask is named") : Reply.Done();
            case "reportsAgain":
                return await AskAsync() ?? Reply.Done();
            case "replaces":
                return await AskAsync("Delete it?") ?? Reply.Done();
            case "asksAgain":
            {
                var typed = await Rpc.CallAsync(_now.Processes, _now.Window, "process.input",
                    new JsonObject { ["processId"] = _id, ["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("y")), ["window"] = true });
                if (Rpc.Refusal(typed) is { } b) return b;
                return await AskAsync() ?? Reply.Done();
            }
            case "see":
                if (await AttentionAsync() is not { Ask: { } shown }) return Reply.Fault("no ask to see");
                _clears[r.Instance!] = ("Seen", shown);
                return Reply.Done();
            case "clearLands":
            {
                var frame = await Rpc.CallAsync(_now.Processes, _now.Window, "process.setAttention",
                    new JsonObject { ["processId"] = _id, ["clear"] = _clears[r.Instance!].Ask, ["window"] = true });
                if (Rpc.Refusal(frame) is { } c) return c;
                _now.Publisher.Poll(Now);
                _clears[r.Instance!] = ("Landed", _clears[r.Instance!].Ask);
                return Reply.Done();
            }
            case "handsOver":
            {
                _time.Advance(TimeSpan.FromMinutes(1));
                _now.Publisher.Poll(Now);
                var described = _now.Processes.DescribeForHandover(_now.Term, 0, -1, screen: null);
                var handed = JsonSerializer.Deserialize<HandedProcess>(JsonSerializer.Serialize(described, HandoverManifest.Json), HandoverManifest.Json)!;
                var next = NewHolder();
                _time.Advance(TimeSpan.FromSeconds(1));
                next.Term.RestoreActivity(handed.Activity, Now);
                using (next.Publisher.HoldTicks()) next.Processes.AdoptHandedOver(next.Term, handed);
                next.Processes.SeedOwnerForTest(_id, next.Window.Client.Id);
                next.Publisher.Poll(Now);
                _now = next;
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply?> AskAsync(string words = "Allow?")
    {
        var frame = await Rpc.CallAsync(_now.Processes, _now.Self, "process.reportActivity", new JsonObject
        {
            ["processId"] = _id, ["callerToken"] = _token, ["hook"] = ClaudeHookScope.Agent,
            ["state"] = ActivityClassifier.NeedsInput, ["lifecycle"] = "hook:Notification", ["event"] = "Notification", ["evidence"] = words,
        });
        if (Rpc.Refusal(frame) is { } refused) return refused;
        _now.Publisher.Poll(Now);
        return null;
    }

    private async Task<(string State, long? Ask, bool Cleared)?> AttentionAsync()
    {
        var window = new Peer(_now.Clients);
        window.Client.TryDeclareWindow();
        try
        {
            var frame = await Rpc.CallAsync(_now.Processes, window, "process.listActivity", new JsonObject { ["window"] = true });
            if (Rpc.Refusal(frame) is not null) return null;
            var row = frame.GetProperty("result").GetProperty("processes").EnumerateArray()
                .FirstOrDefault(p => p.GetProperty("processId").GetString() == _id);
            if (row.ValueKind == JsonValueKind.Undefined) return null;
            var state = row.GetProperty("state").GetString() ?? "";
            if (!row.TryGetProperty("attention", out var at) || at.ValueKind != JsonValueKind.Object) return (state, null, false);
            var ask = at.GetProperty("ask");
            return (state, ask.ValueKind == JsonValueKind.Number ? ask.GetInt64() : null, at.GetProperty("cleared").GetBoolean());
        }
        finally { _now.Clients.TryRemove(window.Client.Id, out _); }
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Upgrade") return Reply.Ok(_all.Count switch { 1 => "First", _ => "Second" });
        if (machine == "Clear") return Reply.Ok(_clears.TryGetValue(instance, out var c) ? c.State : "Idle");
        if (await AttentionAsync() is not { } now) return Reply.Fault("the terminal is not listed");
        if (now.Ask is not { } ask) return now.State == ActivityClassifier.NeedsInput ? Reply.Fault("it waits and names no ask") : Reply.Ok("None");
        // A clear hides the ask; it never changes what the terminal is.
        if (now.State != ActivityClassifier.NeedsInput) return Reply.Ok($"Other({now.State})");
        return Reply.Ok((now.Cleared ? "Cleared" : "") + (ask == _first ? "A" : "B"));
    }
}
