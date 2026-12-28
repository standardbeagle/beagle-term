using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Surfaces;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/tbl-pick.kdl: one terminal of a daemon (<see cref="DaemonOverFiles"/>) whose program published a table and waits
/// for the rows the user ticks in it, as <c>bctl widget pick</c> does: its <c>surface.waitPick</c> is in flight for as long
/// as it waits, each saying whether it knows of a window.
///
/// Bindings: use = surface.usePick from the window; dismiss* = surface.close {by: user}; closeDesktop =
/// <see cref="SurfaceStore.ClosePicksOf"/>, which DesktopRpcHandler calls; cancel = surface.cancelPick; windowCloses = the window's client cleaned up,
/// windowOpens = surface.list {subscribe, window}; dropped cancels the request in flight, as a connection that goes does; upgrade
/// = the table exported from one daemon and imported in the next, which the program asks before the window is back; restart = the next daemon without it. hour and lapse move
/// the clock of <see cref="SurfaceStore.PickGrace"/>.
/// Observed: the table's record (Wait while it stands, Button), else surface.waitPick's answer (Wait, Rows). What the
/// program was told is held to the same answer: another is <c>HeardWrong</c>.
/// </summary>
sealed class TblPickDriver : IScenarioDriver
{
    public const string Fixture = "a-table-that-waits-for-ticks";
    private const string Name = "tbl";

    /// <summary>Longer than any answer that is due; one that does not come is seen as a program that still waits.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly PostsFile _file;
    private readonly string _terminal = "sw-tbl-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly FakeTimeProvider _clock = new();
    private readonly List<DaemonOverFiles> _daemons = [];
    private Peer? _window;
    private string _pick = "";
    private bool _knowsWindow;
    private Flight? _wait;
    private CancellationTokenSource? _connection;
    private string? _heard;

    public TblPickDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = new PostsFile(directory);
        _token = ProcessTokens.Issue(_terminal);
        NextDaemon();
    }

    private DaemonOverFiles Daemon => _daemons[^1];
    private SurfaceStore Store => Daemon.Surfaces.Store;

    private void NextDaemon()
    {
        _daemons.Add(new DaemonOverFiles(_file.Path));
        Store.PickClock = _clock;
        Daemon.Terminal(_terminal, "pwsh");
    }

    public void Dispose()
    {
        _connection?.Cancel();
        foreach (var d in _daemons) d.Dispose();
        ProcessTokens.Revoke(_terminal);
    }

    public async Task<Reply?> StartAsync()
    {
        await OpenWindowAsync();
        var rows = new JsonArray();
        for (var i = 0; i < 3; i++) rows.Add(new JsonObject { ["id"] = $"{i}", ["cells"] = new JsonObject { ["name"] = $"p{i}" } });
        var frame = await ProgramAsync("surface.publish", new JsonObject
        {
            ["name"] = Name, ["carrier"] = "prompt", ["pick"] = true,
            ["document"] = new JsonObject { ["kind"] = "table", ["title"] = "Get-Process", ["columns"] = new JsonArray("name"), ["rows"] = rows },
        });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"surface.publish refused: {refused.Code}");
        var result = frame.GetProperty("result");
        _pick = result.GetProperty("surface").GetProperty("pick").GetProperty("id").GetString()!;
        _knowsWindow = result.GetProperty("window").GetBoolean();
        await AskAsync();
        return null;
    }

    private Task<JsonElement> ProgramAsync(string method, JsonObject args)
    {
        args[ProcessTokens.Param] = _token;
        return Rpc.CallAsync(Daemon.Surfaces, Daemon.NewPeer(), method, args);
    }

    private Task<JsonElement> UserAsync(string method, JsonObject args) => Rpc.CallAsync(Daemon.Surfaces, Daemon.Window, method, args);

    private async Task OpenWindowAsync()
    {
        _window = Daemon.NewPeer();
        await Rpc.CallAsync(Daemon.Surfaces, _window, "surface.list", new JsonObject { ["subscribe"] = true, ["window"] = true });
    }

    private JsonObject WaitArgs(int waitMs) => new()
    {
        [ProcessTokens.Param] = _token, ["name"] = Name, ["pickId"] = _pick, ["window"] = _knowsWindow, ["waitMs"] = waitMs,
    };

    /// <summary>
    /// The program's next request, on a connection of its own. Back once the daemon holds it or has answered: before that
    /// nobody waits, and a clock moved by the next step would end the wait as abandoned.
    /// </summary>
    private async Task AskAsync()
    {
        _connection = new CancellationTokenSource();
        var (surfaces, args) = (Daemon.Surfaces, WaitArgs(60_000));
        _wait = Flight.Send("program", (peer, gone) => Rpc.CallAsync(surfaces, peer, "surface.waitPick", args, gone), Daemon.NewPeer(), _connection.Token);
        var sent = Stopwatch.StartNew();
        while (!Store.IsWaitedOn(_pick) && !_wait.Reply.IsCompleted)
        {
            if (sent.Elapsed > Bound) throw new TimeoutException("surface.waitPick did not reach the daemon");
            await Task.Delay(1);
        }
    }

    /// <summary>The program takes the answer that is due and, while the wait stands, asks again.</summary>
    private async Task HearAsync()
    {
        if (_wait is not { } wait) return;
        await Task.WhenAny(wait.Reply, Task.Delay(Bound));
        if (wait.Result is not { } said) return;
        _knowsWindow = said.GetProperty("window").GetBoolean();
        if (said.GetProperty("state").GetString() == SurfacePick.Waiting) { await AskAsync(); return; }
        (_heard, _wait) = (Said(said), null);
    }

    private async Task DropAsync()
    {
        _connection?.Cancel();
        // Gone for the daemon only once it has let the request go.
        if (_wait is { } wait) await Task.WhenAny(wait.Reply, Task.Delay(Bound));
        _wait = null;
    }

    /// <summary>What an answer names, or null: the daemon leaves out what it has no value for.</summary>
    private static string? Part(JsonElement answer, string key) =>
        !answer.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null ? null
        : v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();

    private static string Said(JsonElement answer) => string.Join(' ', new[] { "state", "reason", "rows" }.Select(k => Part(answer, k) ?? "-"));

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "use":
                // In another order than the table's.
                var used = await UserAsync("surface.usePick", new JsonObject
                {
                    ["ownerProcessId"] = _terminal, ["id"] = Name, ["pickId"] = _pick, ["rows"] = new JsonArray("2", "0"),
                });
                if (Rpc.Refusal(used) is { } refused) return refused;
                await HearAsync();
                return Reply.Done();
            case "dismiss" or "dismissAfter":
                var closed = await UserAsync("surface.close", new JsonObject { ["ownerProcessId"] = _terminal, ["id"] = Name, ["by"] = "user" });
                if (Rpc.Refusal(closed) is { } open) return open;
                if (r.Action == "dismiss") await HearAsync();
                return Reply.Done();
            case "closeDesktop":
                Store.ClosePicksOf([_terminal]);
                await HearAsync();
                return Reply.Done();
            case "cancel":
                if (Rpc.Refusal(await ProgramAsync("surface.cancelPick", new JsonObject { ["name"] = Name, ["pickId"] = _pick })) is { } not) return not;
                await HearAsync();
                return Reply.Done();
            case "hour":
                _clock.Advance(TimeSpan.FromHours(1));
                return Reply.Done();
            case "lapse":
                _clock.Advance(TimeSpan.FromSeconds(46));
                return Reply.Done();
            case "upgrade" or "restart":
                var handed = r.Action == "upgrade" ? Store.ExportOwner(_terminal) : null;
                var (waited, window, expected) = (_wait is not null, _window is not null, r.Action == "upgrade" && Store.HasWindow);
                await DropAsync();
                NextDaemon();
                if (expected) Store.ExpectWindow();
                if (handed is not null) Store.ImportOwner(handed);
                // The program is back before the window: it must not hear that the user closed it.
                if (waited && handed is not null && (await ProgramAsync("surface.waitPick", WaitArgs(0))).GetProperty("result").GetProperty("window").GetBoolean() != _knowsWindow)
                    return Reply.Fault("after the upgrade the program is told of a window that came or went, and none did");
                if (window) await OpenWindowAsync();
                if (!waited) return Reply.Done();
                await AskAsync();
                if (r.Action == "restart") await HearAsync();
                return Reply.Done();
            case "windowCloses":
                Daemon.Surfaces.CleanupClient(_window!.Client.Id);
                _window = null;
                await HearAsync();
                return Reply.Done();
            case "windowOpens":
                await OpenWindowAsync();
                await HearAsync();
                return Reply.Done();
            case "dropped":
                await DropAsync();
                return Reply.Done();
            case "asksAgain":
                // What it knows of a window may be old by now; it is told at once.
                _knowsWindow = Store.HasWindow;
                await AskAsync();
                return Reply.Done();
            case "hearsRows" or "hearsTheEnd":
                await AskAsync();
                await HearAsync();
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private bool Offered => Store.Get(_terminal, Name)?.Pick is { Stands: true };

    /// <summary>How an ended wait is answered. Never asked of one that stands: a request that waits is what keeps it.</summary>
    private async Task<JsonElement> EndAsync() => (await ProgramAsync("surface.waitPick", WaitArgs(0))).GetProperty("result");

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Button":
                return Reply.Ok(Offered ? "Offered" : "Withdrawn");
            case "Window":
                return Reply.Ok((_wait is not null ? _knowsWindow : Store.HasWindow) ? "Open" : "Gone");
            case "Program" when _wait is { } wait:
                return Reply.Ok(wait.Reply.IsCompleted ? "Answered" : "Waits");
            case "Program":
                return Reply.Ok(_heard is null ? "Away" : _heard == Said(await EndAsync()) ? "Heard" : "HeardWrong");
        }
        if (Offered) return Reply.Ok(machine == "Wait" ? "Waiting" : "None");
        var end = await EndAsync();
        if (machine == "Rows")
            return Reply.Ok(Part(end, "rows") switch { null => "None", """["0","2"]""" => "Kept", var rows => "Kept" + rows });
        var table = Store.Get(_terminal, Name) is not null;
        return Reply.Ok((Part(end, "state"), Part(end, "reason")) switch
        {
            (SurfacePick.Returned, _) => table ? "Returned" : "ReturnedThenClosed",
            (SurfacePick.Cancelled, "abandoned") => "Abandoned",
            (SurfacePick.Cancelled, _) => "Cancelled",
            (SurfaceStore.PickClosed, "dismissed") => "Dismissed",
            (SurfaceStore.PickClosed, "desktop-closed") => table ? "DesktopClosed" : "Other(no table)",
            (SurfaceStore.PickUnknown, _) => "Lost",
            var (state, reason) => $"Other({state} {reason})",
        });
    }
}
