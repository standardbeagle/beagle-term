using System.Text.Json;
using BeagleTerm.SessionServer.Addons;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>This host's tman as the runner of its services (<see cref="IServiceRunner"/>).</summary>
internal sealed class FleetServiceRuns(FleetAllocations fleet, TimeProvider? time = null) : IServiceRunner
{
    /// <summary>What <c>tman run</c> is given with a restart rule: the program's time to save and leave.</summary>
    internal const string StopGrace = "10s";

    /// <summary>A stop waits for the grace, and for tman to say so after it.</summary>
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(20);

    /// <summary>How long a start waits for the first poll of a tman that already answered a listing.</summary>
    internal static readonly TimeSpan PollWithin = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private volatile bool _restarts;
    private volatile bool _recycles;
    private DateTimeOffset? _listed;

    private TmanCaps? Caps => fleet.Poller(fleet.LocalMachine)?.Last?.Caps;

    public bool Restarts
    {
        get
        {
            if (!FleetAllocations.WrapEnabled || Missing) return false;
            if (Caps is { HasTman: true } caps) _restarts = CanRestart(caps);
            return _restarts;
        }
    }

    public bool Recycles
    {
        get
        {
            if (!Restarts) return false;
            if (Caps is { HasTman: true } caps) _recycles = CanRecycle(caps);
            return _recycles;
        }
    }

    /// <summary>The same for the rules it is recycled by.</summary>
    internal static bool CanRecycle(TmanCaps caps) => CanRestart(caps) && caps.Recycle;

    /// <summary>Whether a service's command line may carry a restart rule: the one place that says so.</summary>
    internal static bool CanRestart(TmanCaps caps) => caps.RunService && caps.Restart;

    /// <summary>What a spawn does not put under tman (<see cref="ProcessRpcHandler"/>'s fleet part): an agent has a slot instead.</summary>
    public bool Takes(string command, IReadOnlyList<string> args) => !FleetAllocations.BookedElsewhere(command, args)
        && !ActivityClassifier.IsAgentProgram(ActivityClassifier.ProgramName(command)?.ToLowerInvariant())
        && !WindowsShells.WindowsShellCommand.Is(command);

    public bool Missing => Caps?.State == "no-tman";

    public bool RestartsSoon => FleetAllocations.WrapEnabled && !Restarts && Caps is not { HasTman: true } && _listed is { } at && _time.GetUtcNow() - at < PollWithin;

    public string RunName(string service) =>
        new LaunchBooking.Service(SupervisedKind.Service.Node + "-" + AddonRules.Key(service), null, null).RunName(BeagleTerm.Utilities.BeagleTermPaths.InstanceName);

    public async Task<IReadOnlyList<ServiceRun>?> ListAsync(CancellationToken ct)
    {
        if (fleet.Poller(fleet.LocalMachine) is not { } poller) return null;
        var r = await poller.Run(poller.Transport, ["list", "--all", "--json", "--label", "owner=beagleterm"], FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        if (r.Verdict(viaSsh: false) != "ok" || r.ExitCode != 0 || r.TooLarge || Parse(r.Stdout, out var restarts) is not { } runs) return null;
        if (restarts) _listed ??= _time.GetUtcNow();
        return runs;
    }

    public async Task<bool> StopAsync(string runId, CancellationToken ct)
    {
        if (fleet.Poller(fleet.LocalMachine) is not { } poller) return false;
        var r = await poller.Run(poller.Transport, ["kill", runId, "--reason", "stopped in BeagleTerm"], StopWait, ct).ConfigureAwait(false);
        return TmanExec.KillOutcome(r.ExitCode) != TmanKillOutcome.Failed;
    }

    /// <summary>Null for anything that is not a whole listing: a run missing from it must mean that there is none.</summary>
    internal static IReadOnlyList<ServiceRun>? Parse(string json, out bool restarts)
    {
        restarts = false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) return null;
            restarts = doc.RootElement.TryGetProperty("features", out var f) && f.ValueKind == JsonValueKind.Array
                && f.EnumerateArray().Any(w => w.ValueKind == JsonValueKind.String && w.ValueEquals("restart"));
            var list = new List<ServiceRun>();
            foreach (var r in runs.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object || Text(r, "name") is not { Length: > 0 and <= 256 } name) continue; // a service's run has a name
                var live = Text(r, "state") is not "exited";
                if (Text(r, "id") is not { Length: > 0 and <= 128 } id || (When(r, "startedAt") ?? When(r, "queuedAt")) is not { } started)
                {
                    if (live) return null; // something runs under that name, and nothing can be said of it
                    continue;
                }
                var s = r.TryGetProperty("supervised", out var sv) && sv.ValueKind == JsonValueKind.Object ? sv : (JsonElement?)null;
                var exit = s is { } e && e.TryGetProperty("lastExit", out var le) && le.ValueKind == JsonValueKind.Object ? le : (JsonElement?)null;
                list.Add(new ServiceRun(id, name, live, started, When(r, "endedAt"), Whole(r, "exitCode"),
                    CrashLoop: Text(r, "endReason") == "crash-loop", Cut: Text(r, "killReason") is not null,
                    s is not { } v || Text(v, "state") is not { } state ? null : new SupervisedRun(state, When(v, "restartAt"), Whole(v, "crashes") ?? 0,
                        exit is { } x1 ? When(x1, "at") : null, exit is { } x2 ? Whole(x2, "exitCode") : null, exit is { } x3 ? Text(x3, "output") : null,
                        exit is { } x4 ? Text(x4, "reason") : null, Whole(v, "recycles") ?? 0, RecycledOf(v), LeakOf(v)),
                    When(r, "restartedAt")));
            }
            return list;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; } // the latter: text that is no Unicode
    }

    private static Recycled? RecycledOf(JsonElement v) =>
        v.TryGetProperty("lastRecycle", out var r) && r.ValueKind == JsonValueKind.Object && When(r, "at") is { } at
            ? new Recycled(at, Reason(r), Mb(r, "memBeforeMb"), Mb(r, "memAfterMb")) : null;

    private static ServiceLeak? LeakOf(JsonElement v) =>
        v.TryGetProperty("leak", out var l) && l.ValueKind == JsonValueKind.Object && When(l, "at") is { } at
            ? new ServiceLeak(at, Reason(l), l.TryGetProperty("mbPerHour", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetDouble(out var d) && d is > 0 and < 1e9 ? d : null) : null;

    /// <summary>One of tman's words, never a text of somebody else's.</summary>
    private static string Reason(JsonElement o) => Text(o, "reason") is "age" or "memory" or "growth" or "stall" or "health" ? Text(o, "reason")! : "unknown";

    private static long? Mb(JsonElement o, string n) =>
        o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var mb) && mb >= 0 ? mb : null;

    private static string? Text(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int? Whole(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
    private static DateTimeOffset? When(JsonElement o, string n) =>
        o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var t) && t.Year > 2000 ? t : null;
}
