namespace BeagleTerm.Utilities;

/// <summary>
/// How a finished command, process, operation or check ended, in the ONE vocabulary the fleet and the
/// terminal share: <c>passed</c>, <c>failed-verdict</c>, <c>infra-failed</c>, <c>cancelled</c>, <c>unknown</c>.
/// <para>
/// <b>A failing test is a success for the terminal.</b> A run that executed and delivered a verdict — tests
/// that failed, lint findings, a build error in the user's code — did its job: it is <c>failed-verdict</c>, a
/// finding to show, never a red terminal, an alarm or an escalation. Only a fault of the machinery itself
/// (<c>infra-failed</c>: a program that could not be started, a limit, a lost link, a harness that could not read its own
/// reports) or a cancel by the system alerts. <c>unknown</c> is shown plainly, without alarm.
/// </para>
/// <para>
/// <b>An exit code alone never proves a fault of the machinery</b>: the program, or a script around it, can return any of
/// them. Whoever caused or saw the fault says so: tman's limit or stop, the kernel's out-of-memory record, the connection,
/// a program that never started. What nobody can prove is <c>unknown</c>.
/// </para>
/// <para>
/// The daemon decides (and the GUI, for the work it runs itself); the window and <c>bctl</c> render <see cref="Wire"/> and never re-decide from the
/// exit code. The exit-code rule is the fleet's (tman / fleet-run records use the same table), so a run reads
/// the same in a terminal as in the fleet's stats.
/// </para>
/// </summary>
public sealed record RunOutcome(string Outcome, string? Cause = null, string? CancelledBy = null)
{
    public const string Passed = "passed";
    public const string FailedVerdict = "failed-verdict";
    public const string InfraFailed = "infra-failed";
    public const string Cancelled = "cancelled";
    public const string Unknown = "unknown";

    public const string ByOwner = "owner";
    public const string BySystem = "system";
    public const string ByRelocated = "relocated";

    public static RunOutcome Ok { get; } = new(Passed);

    /// <summary>Every outcome value; anything else on a wire is not this vocabulary and is not trusted.</summary>
    public static IReadOnlySet<string> Outcomes { get; } = new HashSet<string>(StringComparer.Ordinal)
        { Passed, FailedVerdict, InfraFailed, Cancelled, Unknown };

    /// <summary>Every <see cref="CancelledBy"/> value.</summary>
    public static IReadOnlySet<string> CancelledBys { get; } = new HashSet<string>(StringComparer.Ordinal)
        { ByOwner, BySystem, ByRelocated };

    /// <summary>Whether this outcome is the machinery's fault, so it alerts: an infra failure, or a cancel by the system.</summary>
    public bool Alerts => Outcome == InfraFailed || (Outcome == Cancelled && CancelledBy == BySystem);

    /// <summary>The cause of a run whose end this system tells nobody after a live upgrade.</summary>
    public const string UntoldAfterUpdate = "untold-after-update";
    /// <summary>The cause of a run whose exit could not be learned for any other reason.</summary>
    public const string ExitUnknown = "exit-unknown";

    /// <summary>Why nobody knows how it ended, as a sentence for the user; null when that is known or the cause says enough.</summary>
    public string? Reason => (Outcome, Cause) switch
    {
        (Unknown, UntoldAfterUpdate) => "The result isn't known: this system can't report it after an update.",
        (Unknown, ExitUnknown) => "The result isn't known: the program ended, but not how.",
        _ => null,
    };

    /// <summary>The cause of a program that crashed: a verdict on the program, like a failing test.</summary>
    public const string Crashed = "crashed";
    /// <summary>The cause of a program somebody ended with SIGKILL, and nobody says who.</summary>
    public const string KilledBySigkill = "killed-sigkill";
    /// <summary>The cause of a test that failed with no sign that a test ran: its tool may have been missing, or broken before the first.</summary>
    public const string NoTestSeen = "no-test-seen";

    /// <summary>The wire shape: <c>{ outcome, cause, cancelledBy, alerts }</c>, and <c>reason</c> where there is one. <c>alerts</c> and <c>reason</c> are the daemon's answers, so no client derives them.</summary>
    public object Wire() => Reason is { } reason
        ? new { outcome = Outcome, cause = Cause, cancelledBy = CancelledBy, alerts = Alerts, reason }
        : new { outcome = Outcome, cause = Cause, cancelledBy = CancelledBy, alerts = Alerts };

    /// <summary>Windows' STATUS_CONTROL_C_EXIT (0xC000013A as a signed exit code): Ctrl+C on a console program.</summary>
    public const int WindowsControlCExit = -1073741510;

    /// <summary>
    /// The outcome of a program that ended with <paramref name="exitCode"/> on its own. <paramref name="program"/> is
    /// its command line or program path (only its first word's file name is read): a <c>testwalk</c> run is judged by
    /// testwalk's own exit table, where 1 is a verdict and 2/3/5/6/7 are the harness's or the host's.
    /// </summary>
    public static RunOutcome FromExit(int? exitCode, string? program = null) => FromExit(exitCode, IsTestwalk(program));

    /// <summary>
    /// <see cref="FromExit(int?, string?)"/> when whether the program is testwalk is already known (the fleet's tman
    /// records say so without handing over a command line). The one exit table: the fleet's classifier
    /// (<c>FleetRunOutcome</c>) adds only the rules about how a tman record ended, and asks this for the exit.
    /// </summary>
    public static RunOutcome FromExit(int? exitCode, bool testwalk)
    {
        if (exitCode is not { } c) return new(Unknown, ExitUnknown);
        if (c == 0) return Ok;
        if (testwalk)
        {
            switch (c)
            {
                case 1: return new(FailedVerdict, "tests-failed");
                case 4: return new(FailedVerdict, "vacuous");
                case 2: return new(InfraFailed, "harness-unreadable");
                case 3: return new(InfraFailed, "usage");
                case 5: return new(InfraFailed, "missing");
                case 6: return new(InfraFailed, "host-busy");
                case 7: return new(InfraFailed, "report-unreadable");
            }
        }
        return c switch
        {
            130 or 143 or WindowsControlCExit => new(Cancelled, "interrupted", ByOwner),
            _ when IsCrash(c) => new(FailedVerdict, Crashed),
            137 => new(Unknown, KilledBySigkill),
            >= 128 and <= 255 => new(Unknown, $"signal-{c - 128}"),
            >= 1 and <= 127 => new(FailedVerdict, $"exit-{c}"),
            _ => new(Unknown, $"exit-{c}"),
        };
    }

    /// <summary>
    /// Whether an exit is one the system gives a program that crashed: 128 and SIGILL, SIGTRAP, SIGABRT, SIGBUS, SIGFPE, SIGSEGV or
    /// SIGSYS; on Windows the status of the exception nobody caught.
    /// </summary>
    private static bool IsCrash(int exitCode) => exitCode is 132 or 133 or 134 or 135 or 136 or 139 or 159
        || unchecked((uint)exitCode) is 0x80000003 // breakpoint
            or 0xC0000005 // access violation
            or 0xC0000006 // in-page error
            or 0xC000001D // illegal instruction
            or 0xC0000094 // integer division by zero
            or 0xC00000FD // stack overflow
            or 0xC0000374 // heap corruption
            or 0xC0000409 // fail fast
            or 0xE0434352 // an exception of .NET
            or 0xE06D7363; // an exception of C++

    /// <summary>
    /// <see cref="FromExit(int?, string?)"/> for a program the session server was told to end: when the hang-up, or the
    /// kill that follows where it is ignored, is what ended it, that is a cancel and alarms nobody. One that answered
    /// with an exit of its own is judged by it.
    /// </summary>
    public static RunOutcome FromStoppedExit(int? exitCode, string? program = null) =>
        exitCode is 129 or 137 or 143 ? new(Cancelled, "cancelled", ByOwner) : FromExit(exitCode, program);

    /// <summary>Whether a command line's program is testwalk (its first word's file name, without an extension).</summary>
    public static bool IsTestwalk(string? program)
    {
        if (string.IsNullOrWhiteSpace(program)) return false;
        var s = program.TrimStart();
        string first;
        if (s[0] is '"' or '\'')
        {
            var end = s.IndexOf(s[0], 1);
            first = end > 0 ? s[1..end] : s[1..];
        }
        else
        {
            var space = s.IndexOfAny([' ', '\t']);
            first = space > 0 ? s[..space] : s;
        }
        var name = first.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        if (dot > 0) name = name[..dot];
        return string.Equals(name, "testwalk", StringComparison.OrdinalIgnoreCase);
    }
}
