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

    /// <summary>How long nothing is started because tman has not said yet what it can do.</summary>
    internal static readonly TimeSpan HearWithin = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly DateTimeOffset _since = (time ?? TimeProvider.System).GetUtcNow();
    private volatile bool _restarts;

    public RunnerMode Mode
    {
        get
        {
            if (!fleet.WrapEnabled || fleet.Poller(fleet.LocalMachine)?.Last is not { } last) return RunnerMode.None;
            // Once it does, it does: a tman that does not answer now has not stopped keeping its runs.
            if (last.Caps.HasTman) _restarts = last.Caps.Restart;
            if (_restarts) return RunnerMode.Ready;
            if (last.Caps.HasTman || last.State == "no-tman") return RunnerMode.None;
            return _time.GetUtcNow() - _since < HearWithin ? RunnerMode.Unknown : RunnerMode.None;
        }
    }

    public string RunName(string service) =>
        new LaunchBooking.Service(SupervisedKind.Service.Node + "-" + AddonRules.Key(service), null, null).RunName(BeagleTerm.Utilities.BeagleTermPaths.InstanceName);

    public async Task<IReadOnlyList<ServiceRun>?> ListAsync(CancellationToken ct)
    {
        if (fleet.Poller(fleet.LocalMachine) is not { } poller) return null;
        var r = await poller.Run(poller.Transport, ["list", "--all", "--json", "--label", "owner=beagleterm"], FleetMachinePoller.CallTimeout, ct).ConfigureAwait(false);
        return r.Verdict(viaSsh: false) == "ok" && r.ExitCode == 0 && !r.TooLarge ? Parse(r.Stdout) : null;
    }

    public async Task StopAsync(string runId, CancellationToken ct)
    {
        if (fleet.Poller(fleet.LocalMachine) is not { } poller) return;
        var r = await poller.Run(poller.Transport, ["kill", runId, "--reason", "stopped in BeagleTerm"], StopWait, ct).ConfigureAwait(false);
        if (TmanExec.KillOutcome(r.ExitCode) == TmanKillOutcome.Failed) ServerLog.Log($"services: tman did not stop run {runId} (exit {r.ExitCode})");
    }

    /// <summary>Null for anything that is not a whole listing: a run missing from it must mean that there is none.</summary>
    internal static IReadOnlyList<ServiceRun>? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array) return null;
            var list = new List<ServiceRun>();
            foreach (var r in runs.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object || Text(r, "id") is not { Length: > 0 and <= 128 } id || Text(r, "name") is not { Length: > 0 and <= 256 } name) continue;
                if ((When(r, "startedAt") ?? When(r, "queuedAt")) is not { } started) continue;
                var s = r.TryGetProperty("supervised", out var sv) && sv.ValueKind == JsonValueKind.Object ? sv : (JsonElement?)null;
                var exit = s is { } e && e.TryGetProperty("lastExit", out var le) && le.ValueKind == JsonValueKind.Object ? le : (JsonElement?)null;
                list.Add(new ServiceRun(id, name, Text(r, "state") is not "exited", started, When(r, "endedAt"), Whole(r, "exitCode"),
                    CrashLoop: Text(r, "endReason") == "crash-loop", Cut: Text(r, "killReason") is not null,
                    s is not { } v || Text(v, "state") is not { } state ? null : new SupervisedRun(state, When(v, "restartAt"), Whole(v, "crashes") ?? 0,
                        exit is { } x1 ? When(x1, "at") : null, exit is { } x2 ? Whole(x2, "exitCode") : null, exit is { } x3 ? Text(x3, "output") : null)));
            }
            return list;
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int? Whole(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
    private static DateTimeOffset? When(JsonElement o, string n) =>
        o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var t) && t.Year > 2000 ? t : null;
}
