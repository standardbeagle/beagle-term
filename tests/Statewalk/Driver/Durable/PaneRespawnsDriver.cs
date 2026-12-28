using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/pane-respawns.kdl against the real <see cref="TileStarts"/>, called as ProcessRpcHandler.HandlePaneRespawn calls it:
/// respawn = Replacing the pane's process; takesPane = Replaced, then Finish; comesToNothing = Finish alone. Observed: what a
/// desktop's shutdown asks, <see cref="TileStarts.Of"/>.
/// </summary>
sealed class PaneRespawnsDriver : IScenarioDriver
{
    public const string Fixture = "a-pane-respawned-twice";
    private const string Tile = "tile", Old = "old";

    private readonly TileStarts _starts = new() { RowProcess = _ => (Old, null), RowTile = id => id == Old ? Tile : null };
    private readonly Dictionary<string, (string State, TileStarts.Start? Start)> _respawns = new(StringComparer.Ordinal);

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose() { }

    public Task<Reply> PerformAsync(Request r)
    {
        var id = r.Instance!;
        switch (r.Action)
        {
            case "respawn":
                _respawns[id] = ("Starting", _starts.Replacing(Old, id));
                break;
            case "takesPane" or "takesPaneFirst":
                _starts.Replaced(Old, "new-" + id, id);
                _respawns[id].Start?.StartedAs("new-" + id);
                End(id, "Pane");
                break;
            case "comesToNothing" or "comesToNothingFirst":
                End(id, "Nothing");
                break;
            default: return Task.FromResult(Reply.Unsupported($"no binding for {r.Machine}.{r.Action}"));
        }
        return Task.FromResult(Reply.Done());
    }

    private void End(string id, string state)
    {
        _respawns[id].Start?.Finish(abandoned: true);
        _respawns[id] = (state, null);
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Respawn" => Reply.Ok(_respawns.TryGetValue(instance, out var respawn) ? respawn.State : "NotAsked"),
        "Tile" => Reply.Ok(_starts.Of(Tile).UnderWay ? "UnderWay" : "Settled"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });
}
