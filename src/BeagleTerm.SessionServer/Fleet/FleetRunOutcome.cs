using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// How a finished run ended, in the fleet's one vocabulary. Failing tests are a SUCCESS for the fleet: the fleet
/// did its job and delivered a verdict. Only the fleet's own faults count against it.
/// <list type="bullet">
/// <item><c>passed</c> — exit 0, or a hold released.</item>
/// <item><c>failed-verdict</c> — the code under test failed (tests, lint, a build error): the work's result, never the fleet's fault.</item>
/// <item><c>infra-failed</c> — the fleet's fault, with a <see cref="Cause"/>: a queue timeout, a limit, a lost run, a program that could not be started, a harness that could not judge. Proven by whoever caused or saw it, never by an exit code alone.</item>
/// <item><c>cancelled</c> — by its <c>owner</c>, by the <c>system</c> (its caller gone while it queued: a fleet fault), or <c>relocated</c> (moved to another runner; the work went on).</item>
/// <item><c>unknown</c> — not provable either way (a kill nobody owns to, an exit status tman never saw). Never counted as a failure.</item>
/// </list>
/// <para>
/// What the caller declares, and only that, refines it — never a guess from timing: a label <c>queue-timeout=retry</c> (the
/// caller books the run again if it times out waiting) makes its queue timeout <c>cancelled</c> / <c>retrying</c> by
/// <c>relocated</c>; the exit hint <c>busy</c> (tman's <c>exitHint</c>, which the program wrote before exiting) makes its exit
/// 75 <c>cancelled</c> / <c>busy</c> by its owner; an exit hint that names a limit of tman's, on the exit tman gives for it, is that
/// limit's (a run inside this one was ended by it, and told); a release whose reason starts <c>no-room:</c> (the CI hook's give-up after its
/// whole wait) is <c>infra-failed</c> / <c>no-room</c>, not a pass.
/// </para>
/// The same rule, and the same vectors (<c>tests/fixtures/run-outcome-vectors.json</c>), live in tman (which records
/// it on tman 0.23+, and is then believed as-is) and in dev-setup's fleet-run.
/// The outcome type and its exit table are <see cref="RunOutcome"/> (BeagleTerm.Core), the one the terminals use too:
/// this adds only the rules about how a tman record ended, and asks <see cref="RunOutcome.FromExit(int?, bool)"/> for an exit.
/// </summary>
internal static class FleetRunOutcome
{
    private static readonly Dictionary<string, string> Limits = new(StringComparer.Ordinal)
    {
        ["mem"] = "limit-mem", ["cpu"] = "limit-cpu", ["max-time"] = "limit-max-time", ["stall"] = "limit-stall", ["culled"] = "limit-culled",
    };

    /// <summary>What tman's own end of a run inside this one is called in the exit hint, and the exit tman gives for it.</summary>
    private static readonly Dictionary<string, int> HintExits = new(StringComparer.Ordinal)
    {
        ["limit-max-time"] = 124, ["limit-stall"] = 125, ["limit-mem"] = 126, ["limit-cpu"] = 126, ["limit-culled"] = 126,
    };

    /// <summary>The run's outcome: the one tman recorded (a known value), else <see cref="Classify"/> of its facts.</summary>
    public static RunOutcome Of(TmanRunRecord r) =>
        r.RecordedOutcome is { } recorded ? recorded
        : Classify(r.EndReason, r.StartedAt is not null, r.ExitCode, r.KillReason, r.Hold, r.IsTestwalk, r.Labels, r.ExitHint);

    /// <summary>The label a caller puts on a run it books again if the run times out waiting.</summary>
    public const string QueueTimeoutLabel = "queue-timeout";
    public const string QueueTimeoutRetry = "retry";
    /// <summary>The exit hint a program gives for its own busy exit 75.</summary>
    public const string BusyHint = "busy";
    /// <summary>The release reason the CI hook gives when its whole wait found no room (after tman's own prefix).</summary>
    private const string NoRoomRelease = "released via tman release: no-room:";

    /// <summary>The rule over the run's facts, refined by what its caller declared (see the class summary).</summary>
    public static RunOutcome Classify(string? endReason, bool started, int? exitCode, string? killReason, bool hold, bool testwalk,
        IReadOnlyDictionary<string, string>? labels = null, string? exitHint = null)
    {
        var o = ClassifyFacts(endReason, started, exitCode, killReason, hold, testwalk);
        if (o is { Outcome: RunOutcome.InfraFailed, Cause: "queue-timeout" }
            && labels?.GetValueOrDefault(QueueTimeoutLabel) == QueueTimeoutRetry)
            return new(RunOutcome.Cancelled, "retrying", RunOutcome.ByRelocated);
        if (endReason == "exit" && exitHint is not null)
        {
            if (exitCode == 75 && exitHint == BusyHint) return new(RunOutcome.Cancelled, "busy", RunOutcome.ByOwner);
            if (exitCode is { } c && HintExits.TryGetValue(exitHint, out var exit) && exit == c) return new(RunOutcome.InfraFailed, exitHint);
        }
        return o;
    }

    /// <summary>The rule, first match wins (the spec's numbering in the comments).</summary>
    private static RunOutcome ClassifyFacts(string? endReason, bool started, int? exitCode, string? killReason, bool hold, bool testwalk)
    {
        var kr = killReason ?? "";
        bool Has(string s) => kr.Contains(s, StringComparison.Ordinal);
        // 1
        if (endReason == "released" || kr.StartsWith("released via tman release", StringComparison.Ordinal))
            return kr.StartsWith(NoRoomRelease, StringComparison.Ordinal)
                ? new(RunOutcome.InfraFailed, "no-room", null)
                : new(RunOutcome.Passed, "released", null);
        // 2 — tman 0.23's `cancelled`, its `cancelled while queued`, and an older tman's `killed` before it started are
        // one end, spelled three ways; who ended it is in the kill reason.
        if (endReason == "cancelled" || kr.StartsWith("cancelled while queued", StringComparison.Ordinal) || endReason == "killed" && !started)
        {
            if (Has("moved to") || Has("re-queued") || Has("handed to") || Has("coordinator: scheduling"))
                return new(RunOutcome.Cancelled, "moved", RunOutcome.ByRelocated);
            if (Has("runner died while queued") || Has("owner pid") || Has("caller was st") || Has("caller is gone"))
                return new(RunOutcome.Cancelled, "caller-gone", RunOutcome.BySystem);
            return new(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner);
        }
        // 3-6
        if (endReason == "too-large") return new(RunOutcome.InfraFailed, "too-large", null);
        // The service's own program does not stay up: the machine did what it was asked.
        if (endReason == "crash-loop") return new(RunOutcome.FailedVerdict, "crash-loop", null);
        if (endReason == "queue-timeout") return new(RunOutcome.InfraFailed, "queue-timeout", null);
        if (endReason == "start-failed")
            return new(RunOutcome.InfraFailed, kr.StartsWith("cannot start", StringComparison.Ordinal) ? "tool-missing" : "start-failed", null);
        if (endReason is not null && Limits.TryGetValue(endReason, out var limit)) return new(RunOutcome.InfraFailed, limit, null);
        if (endReason == "reaped" || Has("orphan reaped") || Has("can no longer record")) return new(RunOutcome.InfraFailed, "lost", null);
        // 8
        if (endReason == "killed")
        {
            if (kr.StartsWith("child exit status unknown", StringComparison.Ordinal))
                return new(RunOutcome.Unknown, hold ? "hold-owner-exited" : "exit-unknown", null);
            if (kr.StartsWith("killed via tman kill", StringComparison.Ordinal) || kr is "interrupted" or "terminated" or "its terminal closed")
                return new(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner);
            return new(RunOutcome.Unknown, "killed", null);
        }
        // 9
        if (exitCode is { } c) return RunOutcome.FromExit(c, testwalk);
        // 10
        return new(RunOutcome.Unknown, "unrecognised", null);
    }

    /// <summary>
    /// The outcome a record names (tman 0.23+), or null when it names none or one outside the vocabulary — an unknown
    /// value is never trusted over the facts.
    /// </summary>
    internal static RunOutcome? Recorded(string? outcome, string? cause, string? cancelledBy)
    {
        if (outcome is null || !RunOutcome.Outcomes.Contains(outcome)) return null;
        if (outcome == RunOutcome.Cancelled)
            cancelledBy = cancelledBy is not null && RunOutcome.CancelledBys.Contains(cancelledBy) ? cancelledBy : RunOutcome.ByOwner;
        else cancelledBy = null;
        return new(outcome, cause is { Length: > 0 } ? cause : null, cancelledBy);
    }
}
