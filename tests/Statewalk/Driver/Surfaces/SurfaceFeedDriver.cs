using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/surface-feed-race.kdl: SurfaceRpcHandler with one surface of a terminal's program, and a window that listens.
///
/// Bindings: draws = surface.post from the program under the same id; closes = surface.close from the window. What the store
/// has to say about each (its Changed and Removed) waits here until drawingSaid, drawingUnsaid, closeSaid or closeUnsaid.
/// Observed: the store, and the last surface.changed or surface.removed the window was sent.
/// </summary>
sealed class SurfaceFeedDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-surface-in-two-hands";
    private const string Program = "p-program", Id = "plan";

    private readonly Dictionary<string, Queue<Action>> _waiting = new(StringComparer.Ordinal);
    private readonly HashSet<string> _said = new(StringComparer.Ordinal);
    private string? _making;
    private string _token = "";
    private DaemonOverFiles _daemon = null!;
    private Peer _program = null!;

    public async Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(directory);
        _daemon = new DaemonOverFiles(Path.Combine(directory, "posts.db"));
        _daemon.Terminal(Program, "claude");
        _program = _daemon.NewPeer();
        _token = ProcessTokens.Issue(Program);
        if (Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "surface.list", new JsonObject { ["subscribe"] = true })) is { } deaf) return deaf;
        if (await PostAsync() is { Result: not "done" } refused) return refused;

        var store = _daemon.Surfaces.Store;
        var (changed, removed) = (store.Changed!, store.Removed!);
        store.Changed = r => Later(() => changed(r));
        store.Removed = (owner, id, reason) => Later(() => removed(owner, id, reason));
        return null;
    }

    private void Later(Action word)
    {
        if (_making is { } who) _waiting[who].Enqueue(word);
        else word();
    }

    private async Task<Reply> PostAsync() => Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _program, "surface.post", new JsonObject
    {
        ["as"] = Program, [ProcessTokens.Param] = _token, ["id"] = Id, ["kind"] = "markdown", ["placement"] = "panel",
        ["data"] = new JsonObject { ["markdown"] = "# Plan" },
    })) ?? Reply.Done();

    public void Dispose() => _daemon?.Dispose();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "draws": return await MakeAsync("drawing", PostAsync);
            case "closes":
                return await MakeAsync("close", async () => Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "surface.close",
                    new JsonObject { ["by"] = "user", ["ownerProcessId"] = Program, ["id"] = Id })) ?? Reply.Done());
            case "drawingSaid" or "drawingUnsaid": return Say("drawing");
            case "closeSaid" or "closeUnsaid": return Say("close");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> MakeAsync(string who, Func<Task<Reply>> change)
    {
        _waiting[_making = who] = new Queue<Action>();
        try { return await change(); }
        finally { _making = null; }
    }

    private Reply Say(string who)
    {
        if (!_waiting.TryGetValue(who, out var words) || words.Count == 0) return Reply.Fault($"the {who} had nothing to say");
        while (words.TryDequeue(out var word)) word();
        _said.Add(who);
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Surface" => Reply.Ok(_daemon.Surfaces.Store.Get(Program, Id) is null ? "Gone" : "There"),
        "Window" => Reply.Ok(_daemon.Window.Notices.Select(n => n.GetProperty("method").GetString())
            .LastOrDefault(m => m is "surface.changed" or "surface.removed") switch
            {
                "surface.changed" => "Shows",
                "surface.removed" => "ShowsNot",
                _ => "Unheard",
            }),
        "Drawing" or "Close" => Reply.Ok(_said.Contains(instance) ? "Said" : _waiting.ContainsKey(instance) ? "Made" : "Idle"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
