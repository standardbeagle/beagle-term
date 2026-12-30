using BeagleTerm.SessionServer.Shutdown;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/upgrade-needs-its-record.kdl: a real session server with a terminal that moves and a program that cannot (its pipes are the
/// server's own), and real upgrades of it (<see cref="HandoverHost"/>). Linux only.
///
/// Bindings:
///   fill, room-again    a folder that is not empty in the place of the ledger's file, so that no save can replace it; and the file back
///   hand-on, refuse     <c>UpgradeAsync</c> to a new server, as far as it goes. The program that cannot move is then ended by the
///                       driver, as the old server's exit ends it (that server's process is the driver's own)
///   try-again           the time a refusal over a save lasts passes, and the server is asked whether anything is still not saved
/// Observed: who has the terminal; whether the program runs, and once it has ended what the next daemon reads of it in the ledger's file;
/// and <c>notSaved</c> of <c>server.shutdownPreview</c>. That an upgrade is asked for is the driver's: a server that refused one
/// Waits until the driver asks again.
/// </summary>
sealed class UpgradeNeedsItsRecordDriver : IScenarioDriver
{
    public const string Fixture = "a-server-with-a-chat-that-cannot-move";

    private readonly HandoverHost _host = new();
    private bool _full, _refused;
    private long _later;
    private string _moves = "", _stays = "";

    private string Ledger => Path.Combine(_host.StateRoot, ShutdownLedger.FileName);
    private string Aside => Ledger + ".aside";

    public async Task<Reply?> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return Reply.Unsupported("a terminal moves by its descriptor on Linux only");
        _host.Old.TicksForTests = () => Environment.TickCount64 + _later;
        await _host.Old.StartAsync();
        var window = await _host.ConnectAsync(_host.Old, window: true);
        _moves = await _host.SpawnAsync(window, "cat", []);
        _stays = await _host.SpawnAsync(window, "cat", [], terminal: false);
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "fill":
                if (File.Exists(Ledger)) File.Move(Ledger, Aside);
                Directory.CreateDirectory(Ledger);
                File.WriteAllText(Path.Combine(Ledger, "full"), "");
                _full = true;
                return Reply.Done();
            case "room-again":
                Directory.Delete(Ledger, recursive: true);
                if (File.Exists(Aside)) File.Move(Aside, Ledger);
                _full = false;
                return Reply.Done();
            case "hand-on" or "refuse":
            {
                var outcome = await _host.UpgradeAsync();
                if (outcome.Upgraded) await _host.KillAsync(_host.Old, _stays);
                _refused = !outcome.Upgraded;
                if (outcome.Upgraded != (r.Action == "refuse")) return Reply.Done();
                return Reply.Refused(outcome.Upgraded ? "moved" : outcome.Stage ?? "failed", outcome.Reason ?? "");
            }
            case "try-again":
                _later += (long)TimeSpan.FromMinutes(31).TotalMilliseconds;
                if (_host.Old.NotSavedForUpgrade() is { } still) return Reply.Refused("not-saved", still);
                _refused = false;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance) => Reply.Ok(machine switch
    {
        "Disk" => _full ? "Full" : "Works",
        "Server" => (_host.Old.HandedOver, HandoverHost.Has(_host.Old, _moves), HandoverHost.Has(_host.New, _moves)) switch
        {
            (true, false, true) => "HandedOn",
            (false, true, false) => await _host.Old.AnswersHereAsync(CancellationToken.None) is not true ? "Unreachable" : _refused ? "Waits" : "Serving",
            var (over, old, next) => $"Mixed(handed over: {over}, the old one has the terminal: {old}, the new one: {next})",
        },
        "Chat" => HandoverHost.Has(_host.Old, _stays) ? "Runs"
            // As a later daemon reads it: every server here has this process's instance id.
            : new ShutdownLedger(Ledger, "next").Peek(_stays) is null ? "EndedUnrecorded" : "EndedOnRecord",
        "Reason" => await NotSavedAsync() is { } why ? why.StartsWith(ShutdownLedger.NotSavedWords, StringComparison.Ordinal) ? "Said" : $"SaysOtherwise({why})" : "Quiet",
        _ => $"no observation for {machine}",
    });

    private async Task<string?> NotSavedAsync()
    {
        var server = _host.Old.HandedOver ? _host.New! : _host.Old;
        var asks = await _host.ConnectAsync(server, window: true);
        var preview = HandoverHost.Result(await asks.RequestAsync("server.shutdownPreview", new { liveUpgrade = true }, HandoverHost.Bound), "server.shutdownPreview");
        await asks.DisposeAsync();
        return preview.TryGetProperty("notSaved", out var why) ? why.GetString() : null;
    }

    public void Dispose() => _host.Dispose();
}
