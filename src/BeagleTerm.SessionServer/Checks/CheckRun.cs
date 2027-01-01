using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Checks;

/// <summary>What a check is: one build, test or lint invocation.</summary>
internal static class CheckKinds
{
    public const string Build = "build";
    public const string Test = "test";
    public const string Lint = "lint";

    public static bool IsValid(string? kind) => kind is Build or Test or Lint;
}

/// <summary>Where a run is. Only <see cref="Running"/> is not an outcome.</summary>
internal static class CheckStates
{
    public const string Running = "running";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsValid(string? state) => state is Running or Passed or Failed or Cancelled;
    public static bool IsTerminal(string? state) => state is Passed or Failed or Cancelled;
}

/// <summary>A check run's outcome in the shared vocabulary (<see cref="RunOutcome"/>).</summary>
internal static class CheckOutcomes
{
    /// <summary>
    /// The outcome of a check run (build, test or lint) the daemon recognised or was told about. A run whose state is
    /// <c>failed</c> delivered a verdict unless its harness says that it could not judge; a run with failed tests or error
    /// diagnostics is a verdict whatever odd exit it had. Null while it runs. One <paramref name="stopped"/> on request
    /// is a cancel also where it took a kill to end it; who killed any other is not known.
    /// </summary>
    /// <param name="noTestSeen">It is a test run whose output we can read, and nothing in it names a test that ran: its tool may have broken before the first.</param>
    public static RunOutcome? For(string state, int? exitCode, string? tool, int failedTests = 0, int errors = 0,
        bool stopped = false, bool noTestSeen = false)
    {
        switch (state)
        {
            case CheckStates.Running: return null;
            case CheckStates.Passed: return RunOutcome.Ok;
            case CheckStates.Cancelled:
                var byExit = exitCode is not { } x ? null : stopped ? RunOutcome.FromStoppedExit(x, tool) : RunOutcome.FromExit(x, tool);
                return byExit is { Outcome: RunOutcome.Cancelled or RunOutcome.InfraFailed } or { Cause: RunOutcome.KilledBySigkill }
                    ? byExit
                    : new(RunOutcome.Cancelled, "cancelled", RunOutcome.ByOwner);
        }
        // failed
        var o = exitCode is null or 0 ? new RunOutcome(RunOutcome.FailedVerdict, "failed") : RunOutcome.FromExit(exitCode, tool);
        // A verdict whose findings are known says what they were rather than the bare exit; an odd exit beside
        // failed tests or errors is still the code's verdict.
        if (o.Outcome is RunOutcome.FailedVerdict or RunOutcome.Unknown && (failedTests > 0 || errors > 0))
            return new(RunOutcome.FailedVerdict, failedTests > 0 ? "tests-failed" : "errors");
        // testwalk's own exits say whether its tests ran, and a crash is a verdict of its own.
        // Without a failing exit somebody said that it failed, and is believed.
        if (noTestSeen && exitCode is not (null or 0) && o is { Outcome: RunOutcome.FailedVerdict, Cause: not RunOutcome.Crashed } && !RunOutcome.IsTestwalk(tool))
            return new(RunOutcome.Unknown, RunOutcome.NoTestSeen);
        return o;
    }

}

/// <summary>How a run's facts were learned, strongest last.</summary>
internal static class CheckSources
{
    /// <summary>Read from the terminal's output as it streamed.</summary>
    public const string Output = "output";
    /// <summary>Read from a report file the tool wrote (trx, JUnit XML, vitest/jest/eslint JSON).</summary>
    public const string Report = "report";
    /// <summary>Told by a client (<c>check.report</c>): a tool or agent said so.</summary>
    public const string Reported = "reported";
    /// <summary>Written by a config recognizer's exec adapter (docs/features/project-config.md).</summary>
    public const string Adapter = "adapter";
}

internal static class CheckSeverities
{
    public const string Error = "error";
    public const string Warning = "warning";
    public const string Info = "info";

    public static string Normalize(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "error" or "fatal error" or "fatal" or "failure" or "err" => Error,
        "warning" or "warn" => Warning,
        _ => Info,
    };

    /// <summary>
    /// A severity a CLIENT sent (<c>check.report</c>): the three names and the spellings <see cref="Normalize"/>
    /// knows, and nothing else. <see cref="Normalize"/> reads tool output, where an odd word is still a finding;
    /// a reporter that sends one has a bug the refusal should name rather than file as info.
    /// </summary>
    public static bool TryParse(string? s, out string severity)
    {
        severity = s?.Trim().ToLowerInvariant() switch
        {
            "error" or "fatal error" or "fatal" or "failure" or "err" => Error,
            "warning" or "warn" => Warning,
            "info" or "information" or "note" or "hint" => Info,
            _ => "",
        };
        return severity.Length > 0;
    }
}

/// <summary>
/// One problem a check found. Every field is display data: <see cref="File"/> is a path the TOOL
/// printed, never trusted — it is shown, and opening it goes through the editor's own file capability
/// with that capability's rules. Lengths are bounded where the record is made (<see cref="CheckLimits"/>).
/// </summary>
internal sealed record CheckDiagnostic(string? File, int? Line, int? Col, string Severity, string? Code, string Message);

/// <summary>A test that failed, by the name the runner gave it.</summary>
internal sealed record CheckFailedTest(string Name, string? Message = null, string? File = null, int? Line = null);

internal sealed record CheckCounts(int Errors, int Warnings, int Passed, int Failed, int Skipped)
{
    public static CheckCounts Zero { get; } = new(0, 0, 0, 0, 0);
}

/// <summary>Bounds on what one run may hold. A runaway tool costs at most this much daemon memory.</summary>
internal static class CheckLimits
{
    public const int MaxDiagnostics = 200;
    public const int MaxFailedTests = 100;
    public const int MaxMessageChars = 500;
    public const int MaxPathChars = 1024;
    public const int MaxNameChars = 300;
    public const int MaxCodeChars = 64;
    public const int MaxCommandChars = 2000;
    public const int MaxToolChars = 64;

    /// <summary>
    /// What one <c>check.report</c> may SEND, beyond what is kept (<see cref="MaxDiagnostics"/>,
    /// <see cref="MaxFailedTests"/>): past the kept count the rest is dropped and the run marked truncated;
    /// past these the report is refused, because a reporter sending more is broken, not thorough.
    /// </summary>
    public const int MaxReportedItems = 5000;
    public const int MaxReportParamsBytes = 1024 * 1024;

    public static string? Clip(string? s, int max)
    {
        if (s is null) return null;
        s = s.Trim();
        if (s.Length == 0) return null;
        // One line: a message is shown in a row, and a newline in it would break the row and the event log.
        if (s.AsSpan().IndexOfAny('\r', '\n') >= 0) s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}

/// <summary>
/// A check run as the store holds it. Mutated only under <see cref="CheckStore"/>'s lock; everything
/// read from outside goes through <see cref="CheckStore.Snapshot"/>, which copies.
/// </summary>
internal sealed class CheckRun
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Tool { get; init; }
    public string? Command { get; init; }
    /// <summary>The program and its arguments as started, so Rerun runs the same thing.</summary>
    public IReadOnlyList<string>? Argv { get; init; }
    public string? Cwd { get; init; }
    /// <summary>The repository the run belongs to: the git root of <see cref="Cwd"/>, else the cwd itself.</summary>
    public string? RepoRoot { get; init; }
    public string? ProcessId { get; init; }
    public string? SessionManagerId { get; init; }
    public DateTime StartedAt { get; init; }
    public DateTime? EndedAt { get; set; }
    public string State { get; set; } = CheckStates.Running;
    public int? ExitCode { get; set; }
    public CheckCounts Counts { get; set; } = CheckCounts.Zero;
    public List<CheckDiagnostic> Diagnostics { get; set; } = [];
    public List<CheckFailedTest> FailedTests { get; set; } = [];
    public string Source { get; set; } = CheckSources.Output;
    /// <summary>Diagnostics or failed tests beyond the caps were dropped (counts still include them).</summary>
    public bool Truncated { get; set; }
    /// <summary>Read back from the record a previous daemon wrote: nothing behind it is running.</summary>
    public bool Recovered { get; set; }
    /// <summary>The session server was asked to end it (a cancel, a closed terminal), so its end alarms nobody.</summary>
    public bool Stopped { get; set; }
    /// <summary>
    /// Why a config recognizer's exec adapter gave no record (timed out, exited non-zero, wrote no JSON, wrote a
    /// record the validation refused); the run then keeps what its output said. Null when there was none or it worked.
    /// </summary>
    public string? AdapterError { get; set; }

    public long? DurationMs => EndedAt is { } end ? (long)Math.Max(0, (end - StartedAt).TotalMilliseconds) : null;

    /// <summary>
    /// How it ended in the shared vocabulary (<see cref="CheckOutcomes.For"/>), null while it runs. A <c>failed</c>
    /// run is a verdict — a finding about the code, not a failure of the terminal — unless the machinery failed.
    /// </summary>
    public RunOutcome? Outcome => CheckOutcomes.For(State, ExitCode, Tool, Counts.Failed, Counts.Errors, Stopped,
        noTestSeen: Kind == CheckKinds.Test && Source == CheckSources.Output && CheckOutputParser.ReadsTestsOf(Tool)
            && FailedTests.Count == 0 && Counts is { Passed: 0, Failed: 0, Skipped: 0 });

    public CheckRun Copy() => new()
    {
        Id = Id, Kind = Kind, Tool = Tool, Command = Command, Argv = Argv, Cwd = Cwd, RepoRoot = RepoRoot,
        ProcessId = ProcessId, SessionManagerId = SessionManagerId, StartedAt = StartedAt, EndedAt = EndedAt,
        State = State, ExitCode = ExitCode, Counts = Counts, Diagnostics = [.. Diagnostics],
        FailedTests = [.. FailedTests], Source = Source, Truncated = Truncated, Recovered = Recovered,
        AdapterError = AdapterError, Stopped = Stopped,
    };

    /// <summary>The wire shape (camelCase by the protocol's serializer).</summary>
    public object Wire() => new
    {
        id = Id,
        kind = Kind,
        tool = Tool,
        command = Command,
        argv = Argv,
        cwd = Cwd,
        repoRoot = RepoRoot,
        processId = ProcessId,
        sessionManagerId = SessionManagerId,
        startedAt = StartedAt,
        endedAt = EndedAt,
        state = State,
        exitCode = ExitCode,
        // { outcome, cause, cancelledBy, alerts }: what the panel and the chip render, never re-decided from state.
        outcome = Outcome?.Wire(),
        counts = new { errors = Counts.Errors, warnings = Counts.Warnings, passed = Counts.Passed, failed = Counts.Failed, skipped = Counts.Skipped },
        diagnostics = Diagnostics.Select(d => new { file = d.File, line = d.Line, col = d.Col, severity = d.Severity, code = d.Code, message = d.Message }).ToArray(),
        failedTests = FailedTests.Select(t => new { name = t.Name, message = t.Message, file = t.File, line = t.Line }).ToArray(),
        durationMs = DurationMs,
        source = Source,
        truncated = Truncated,
        recovered = Recovered,
        adapterError = AdapterError,
    };
}
