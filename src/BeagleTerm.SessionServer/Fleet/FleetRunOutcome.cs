namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// How a finished run ended, in the fleet's one vocabulary. Failing tests are a SUCCESS for the fleet: the fleet
/// did its job and delivered a verdict. Only the fleet's own faults count against it.
/// <list type="bullet">
/// <item><c>passed</c> — exit 0, or a hold released.</item>
/// <item><c>failed-verdict</c> — the code under test failed (tests, lint, a build error): the work's result, never the fleet's fault.</item>
/// <item><c>infra-failed</c> — the fleet's fault, with a <see cref="Cause"/>: a queue timeout, a limit, a lost run, a missing tool, a harness that could not judge.</item>
/// <item><c>cancelled</c> — by its <c>owner</c>, by the <c>system</c> (its caller gone while it queued: a fleet fault), or <c>relocated</c> (moved to another runner; the work went on).</item>
/// <item><c>unknown</c> — not provable either way (a crash signal, an exit status tman never saw). Never counted as a failure.</item>
/// </list>
/// The same rule, and the same vectors (<c>tests/fixtures/run-outcome-vectors.json</c>), live in tman (which records
/// it on tman 0.23+, and is then believed as-is) and in dev-setup's fleet-run.
/// </summary>
internal sealed record RunOutcome(string Outcome, string? Cause, string? CancelledBy)
{
    public const string Passed = "passed";
    public const string FailedVerdict = "failed-verdict";
    public const string InfraFailed = "infra-failed";
    public const string Cancelled = "cancelled";
    public const string Unknown = "unknown";

    public const string ByOwner = "owner";
    public const string BySystem = "system";
    public const string ByRelocation = "relocated";

    internal static readonly IReadOnlySet<string> Outcomes = new HashSet<string>(StringComparer.Ordinal)
        { Passed, FailedVerdict, InfraFailed, Cancelled, Unknown };

    internal static readonly IReadOnlySet<string> CancelledBys = new HashSet<string>(StringComparer.Ordinal)
        { ByOwner, BySystem, ByRelocation };

    /// <summary>A fault of the fleet's own: what fleet health counts.</summary>
    public bool IsFleetFault => Outcome == InfraFailed || Outcome == Cancelled && CancelledBy == BySystem;
}

/// <summary>The classifier: tman's own outcome when it recorded one, else decided here from the record's facts.</summary>
internal static class FleetRunOutcome
{
    private static readonly Dictionary<string, string> Limits = new(StringComparer.Ordinal)
    {
        ["mem"] = "limit-mem", ["cpu"] = "limit-cpu", ["max-time"] = "limit-max-time", ["stall"] = "limit-stall", ["culled"] = "limit-culled",
    };

    // testwalk's documented exits (docs/config.md, "Run"): 0 pass, 1 fail, 2 unreadable, 3 usage, 4 vacuous,
    // 5 missing, 6 host busy, 7 report unreadable.
    private static readonly Dictionary<int, RunOutcome> Testwalk = new()
    {
        [1] = new(RunOutcome.FailedVerdict, "tests-failed", null),
        [4] = new(RunOutcome.FailedVerdict, "vacuous", null),
        [2] = new(RunOutcome.InfraFailed, "harness-unreadable", null),
        [3] = new(RunOutcome.InfraFailed, "usage", null),
        [5] = new(RunOutcome.InfraFailed, "missing", null),
        [6] = new(RunOutcome.InfraFailed, "host-busy", null),
        [7] = new(RunOutcome.InfraFailed, "report-unreadable", null),
    };

    /// <summary>The run's outcome: the one tman recorded (a known value), else <see cref="Classify"/> of its facts.</summary>
    public static RunOutcome Of(TmanRunRecord r) =>
        r.RecordedOutcome is { } recorded ? recorded
        : Classify(r.EndReason, r.StartedAt is not null, r.ExitCode, r.KillReason, r.Hold, r.IsTestwalk);

    /// <summary>The rule, first match wins (the spec's numbering in the comments).</summary>
    public static RunOutcome Classify(string? endReason, bool started, int? exitCode, string? killReason, bool hold, bool testwalk)
    {
        var kr = killReason ?? "";
        bool Has(string s) => kr.Contains(s, StringComparison.Ordinal);
        // 1
        if (endReason == "released" || kr.StartsWith("released via tman release", StringComparison.Ordinal))
            return new(RunOutcome.Passed, "released", null);
        // 2 — tman 0.23's `cancelled`, its `cancelled while queued`, and an older tman's `killed` before it started are
        // one end, spelled three ways; who ended it is in the kill reason.
        if (endReason == "cancelled" || kr.StartsWith("cancelled while queued", StringComparison.Ordinal) || endReason == "killed" && !started)
        {
            if (Has("moved to") || Has("re-queued") || Has("handed to") || Has("coordinator: scheduling"))
                return new(RunOutcome.Cancelled, "moved", RunOutcome.ByRelocation);
            if (Has("runner died while queued") || Has("owner pid") || Has("caller was st") || Has("caller is gone"))
                return new(RunOutcome.Cancelled, "caller-gone", RunOutcome.BySystem);
            return new(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner);
        }
        // 3-6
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
            if (kr.StartsWith("killed via tman kill", StringComparison.Ordinal) || kr == "interrupted")
                return new(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner);
            return new(RunOutcome.Unknown, "killed", null);
        }
        // 9
        if (exitCode is { } c)
        {
            if (c == 0) return new(RunOutcome.Passed, null, null);
            if (testwalk && Testwalk.TryGetValue(c, out var tw)) return tw;
            return c switch
            {
                75 => new(RunOutcome.InfraFailed, "tempfail", null),
                124 => new(RunOutcome.InfraFailed, "timeout", null),
                126 or 127 => new(RunOutcome.InfraFailed, "tool-missing", null),
                130 or 143 => new(RunOutcome.Cancelled, "interrupted", RunOutcome.ByOwner),
                137 => new(RunOutcome.InfraFailed, "killed-sigkill", null),
                >= 128 => new(RunOutcome.Unknown, $"signal-{c - 128}", null),
                < 0 => new(RunOutcome.Unknown, $"exit-{c}", null),
                _ => new(RunOutcome.FailedVerdict, $"exit-{c}", null),
            };
        }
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
