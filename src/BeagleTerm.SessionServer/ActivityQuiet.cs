namespace BeagleTerm.SessionServer;

/// <summary>
/// The ONE rule for "this working terminal has gone quiet" — the activity vocabulary's <c>stalled</c>
/// (<c>activity-state.ts</c>), decided in the daemon and published with the activity (<c>process.activity {quiet}</c>),
/// so every window, the phone and <c>beaglectl</c> say the same thing and none of them guesses from a timestamp.
///
/// <para>
/// Silence is the weakest evidence there is, so it is the last thing asked. A terminal is never quiet while:
/// it is not working at all (idle, needs-input and unknown are their own states); it is suspended (Ctrl+Z — it is
/// waiting to be brought back, not stuck); its turn is over and it waits on background work it started (silence is
/// what that looks like); its agent's own hooks say a tool or a subagent is running (a Bash call running a test suite
/// prints nothing through the agent); a hook of its was heard recently (a subagent's tool calls happen off screen);
/// or a process under it is using CPU (a build under a codex that has no tool hooks). Only when none of that holds and
/// nothing has been written for <see cref="After"/> is it quiet — and then it says what was checked
/// (<see cref="Quiet.Why"/>), so "no output for 12 min, and no child process is using CPU" is a claim the user can
/// weigh rather than a bare timer.
/// </para>
/// <para>
/// Stable while it holds: <see cref="Quiet.Since"/> is the last evidence of life, which does not move while the
/// terminal stays quiet, so the record compares equal tick after tick and is published once when it begins and once
/// when it ends — never per tick.
/// </para>
/// </summary>
internal static class ActivityQuiet
{
    /// <summary>How long a working terminal must have shown no sign of life before it is quiet. The GUI's <c>STALL_AFTER_MS</c>.</summary>
    internal static readonly TimeSpan After = TimeSpan.FromSeconds(20);

    /// <param name="Since">The last sign of life: output, or a hook of its agent's. The window shows the age from it.</param>
    /// <param name="Why">What was checked and found idle, after "no output for …": the reason the silence is believed.</param>
    internal sealed record Quiet(DateTime Since, string Why);

    /// <summary>What the CPU of the processes under the terminal says, when it could be read.</summary>
    internal enum ChildCpu
    {
        /// <summary>The process table or its CPU times cannot be read here (Windows, macOS): no claim either way.</summary>
        Unavailable,
        /// <summary>A first look, or the last one is too old to compare: ask again next tick before saying quiet.</summary>
        Pending,
        /// <summary>A process under the terminal used CPU since the last look: something is running.</summary>
        Busy,
        /// <summary>No process under the terminal used CPU since the last look.</summary>
        Idle,
    }

    /// <summary>The facts the rule reads, gathered by <see cref="ManagedProcess.QuietOf"/>.</summary>
    internal sealed record Facts(
        DateTime? LastOutputAt,
        DateTime? LastHookAt,
        (string What, DateTime Since)? Running,
        bool Suspended,
        bool ReportsHooks);

    /// <summary>Whether the silence is long enough to be worth checking the process tree for (the costly step).</summary>
    internal static bool Silent(ActivityClassifier.Verdict? verdict, Facts f, DateTime now) =>
        verdict is { State: ActivityClassifier.Working, InBackground: false }
        && !f.Suspended && f.Running is null
        && LastSign(verdict, f) is { } last && now - last >= After;

    /// <summary>The terminal's quiet, or null when it is not quiet (see the class remarks for the order).</summary>
    internal static Quiet? Decide(ActivityClassifier.Verdict? verdict, Facts f, ChildCpu child, DateTime now)
    {
        if (!Silent(verdict, f, now)) return null;
        if (child is ChildCpu.Busy or ChildCpu.Pending) return null;
        var last = LastSign(verdict, f)!.Value;
        var checks = new List<string>(2);
        if (f.ReportsHooks) checks.Add("no tool or subagent is running");
        if (child == ChildCpu.Idle) checks.Add("no process under it is using CPU");
        return new Quiet(last, checks.Count == 0 ? "" : string.Join(", and ", checks));
    }

    /// <summary>The newest sign of life: output, a hook, or the report that made it working.</summary>
    private static DateTime? LastSign(ActivityClassifier.Verdict? verdict, Facts f)
    {
        DateTime? last = null;
        static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;
        last = Max(last, f.LastOutputAt);
        last = Max(last, f.LastHookAt);
        last = Max(last, verdict?.ReportedAt);
        return last;
    }

    /// <summary>The wire shape: <c>{since: unix ms, why}</c>, or null.</summary>
    internal static object? Wire(Quiet? q) => q is null ? null : new
    {
        since = new DateTimeOffset(DateTime.SpecifyKind(q.Since, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
        why = q.Why.Length == 0 ? null : q.Why,
    };
}
