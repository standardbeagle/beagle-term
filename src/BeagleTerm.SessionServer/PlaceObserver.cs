namespace BeagleTerm.SessionServer;

/// <summary>
/// One observation of where a terminal is working, and which fact said so (docs: core-state UI, Decision 1).
/// <see cref="Cwd"/> is null when the place is not known: <see cref="CwdSources.Unknown"/> (a transparent program such
/// as <c>ssh</c> is in front and its far side has not reported), <see cref="CwdSources.Pending"/> (the same, for the
/// first <see cref="PlaceObserver.UnknownAfter"/>), or nothing at all could be read.
/// </summary>
/// <param name="Host">The host a <see cref="CwdSources.Remote"/> report names (OSC 7's <c>file://host/path</c>).</param>
/// <param name="ObservedAt">When the daemon received the fact (its own clock), or when the polled value last changed.</param>
internal sealed record CwdObservation(string? Cwd, string Source, string? Host, DateTime ObservedAt)
{
    /// <summary>The same place (directory and host), whatever said it: what the hold compares.</summary>
    internal bool SamePlace(CwdObservation other) =>
        string.Equals(Cwd, other.Cwd, StringComparison.Ordinal) && string.Equals(Host, other.Host, StringComparison.Ordinal)
        && IsKnownPlace == other.IsKnownPlace;

    /// <summary>A directory of THIS computer the place stands on (not a remote one, not unknown).</summary>
    internal bool IsLocal => Cwd is not null && Source != CwdSources.Remote;

    private bool IsKnownPlace => Source is not (CwdSources.Unknown or CwdSources.Pending);
}

/// <summary>The <c>cwdSource</c> words on the wire, in the order they are trusted.</summary>
internal static class CwdSources
{
    /// <summary>The agent's own report: the <c>cwd</c> of its hook events (<c>beaglectl activity hook</c>).</summary>
    internal const string Agent = "agent";
    /// <summary>The foreground program's own directory (<c>/proc/&lt;pgid leader&gt;/cwd</c>; Windows: the newest child).</summary>
    internal const string Foreground = "foreground";
    /// <summary>The shell's latest OSC 7 / OSC 9;9, while the shell is in front.</summary>
    internal const string Osc7 = "osc7";
    /// <summary>An OSC 7 received after a transparent program (<c>ssh</c>, <c>tmux</c>…) took the foreground.</summary>
    internal const string Remote = "remote";
    /// <summary>The terminal process's own directory.</summary>
    internal const string Process = "process";
    /// <summary>Nothing was observed live; the directory it was started in.</summary>
    internal const string Start = "start";
    /// <summary>A transparent program is in front and has not reported for <see cref="PlaceObserver.UnknownAfter"/>.</summary>
    internal const string Unknown = "unknown";
    /// <summary>A transparent program is in front and may still report: shown as a faint dash, not yet "unknown".</summary>
    internal const string Pending = "pending";
}

/// <summary>What one read of a terminal can see: the facts <see cref="PlaceObserver.Observe"/> orders.</summary>
/// <param name="ShellPid">The terminal's own process (its shell, or the program it was started as).</param>
/// <param name="FrontPid">The foreground program: the tty's process-group leader (Linux), the shell's newest child
/// (Windows); null when none can be had or it is the shell.</param>
/// <param name="FrontTransparent">The foreground program is one that carries a shell from elsewhere (<see cref="TransparentPrograms"/>).</param>
/// <param name="FrontCwd">The foreground program's directory, or null when it cannot be read (skipped, never guessed).</param>
/// <param name="LocalReport">The shell's latest OSC 7, when it names a directory of this computer (<see cref="ProcessCwd.AcceptReport"/>).</param>
/// <param name="Report">The latest OSC 7 as received (any host), and its sequence number and receipt time.</param>
/// <param name="AgentInFront">A detected agent runs in this terminal.</param>
/// <param name="ProcessCwd">The terminal process's own directory.</param>
internal readonly record struct PlaceFacts(
    int? ShellPid,
    int? FrontPid,
    bool FrontTransparent,
    string? FrontCwd,
    string? LocalReport,
    OscSignals.CwdReport? Report,
    long ReportSeq,
    DateTime? ReportAt,
    string? AgentCwd,
    DateTime? AgentAt,
    bool AgentInFront,
    string? ProcessCwd);

/// <summary>
/// Where a terminal is, by source rank, per foreground generation, with a short hold so a build that <c>cd</c>s through
/// ten folders does not strobe. One per terminal (<see cref="ManagedProcess.ObservePlace"/>); not thread-safe on its
/// own (the caller holds a lock).
/// <list type="number">
/// <item><c>agent</c> — while a detected agent runs, its hook's cwd, when it came after the foreground directory last
/// CHANGED value (polling an unchanged directory never overrides it);</item>
/// <item><c>foreground</c> — a foreground program that is not the shell and not transparent;</item>
/// <item><c>osc7</c> — the shell's own report while it is in front;</item>
/// <item><c>remote</c> — an OSC 7 that arrived after a transparent program took the foreground: its host and path;</item>
/// <item><c>process</c> — the terminal process's own directory.</item>
/// </list>
/// Each change of foreground program is a new generation, and a report from an older one is void: entering <c>ssh</c>
/// voids the local shell's OSC 7, and the place is <c>unknown</c> (never the local <c>ssh</c> process's directory)
/// until the far side reports.
/// </summary>
internal sealed class PlaceObserver
{
    /// <summary>How long a new place must hold before it is shown (exempt: the shell's own cd, a generation change, unknown).</summary>
    internal static readonly TimeSpan Hold = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a transparent program may stay silent before its place is called unknown.</summary>
    internal static readonly TimeSpan UnknownAfter = TimeSpan.FromSeconds(3);

    private bool _started;
    private int? _front;
    private long _seqAtGeneration;
    private DateTime _generationAt;
    private string? _frontCwd;
    private DateTime _frontCwdChangedAt;
    private string? _processCwd;
    private DateTime _processCwdChangedAt;

    private CwdObservation? _shown;
    private CwdObservation? _candidate;
    private DateTime _candidateSince;

    /// <summary>How many times the foreground program changed (a new generation each time).</summary>
    internal int Generation { get; private set; }

    /// <summary>A new place waits out its hold, or a transparent program may still report: read again soon.</summary>
    internal bool Unsettled => _candidate is not null || _shown?.Source == CwdSources.Pending;

    /// <summary>What is shown now (after the hold), or null before the first observation.</summary>
    internal CwdObservation? Shown => _shown;

    /// <summary>Reads <paramref name="facts"/> into the place to show now.</summary>
    internal CwdObservation? Observe(PlaceFacts facts, DateTime now)
    {
        var shellFront = facts.FrontPid is null || facts.FrontPid == facts.ShellPid;
        int? frontKey = shellFront ? null : facts.FrontPid;
        var generationChanged = false;
        if (!_started || frontKey != _front)
        {
            generationChanged = _started;
            _started = true;
            _front = frontKey;
            Generation++;
            _seqAtGeneration = facts.ReportSeq;
            _generationAt = now;
            _frontCwd = null;
            _frontCwdChangedAt = now;
        }
        if (!string.Equals(facts.ProcessCwd, _processCwd, StringComparison.Ordinal))
        {
            _processCwd = facts.ProcessCwd;
            _processCwdChangedAt = now;
        }

        var observed = Rank(facts, shellFront, now);
        // The shell's own cd at its prompt, a new foreground program, and a place becoming unknown are shown at once.
        var exempt = generationChanged || observed is null || observed.Cwd is null
            // The shell in front moved itself (its report, or its own directory): the user's cd, shown at once.
            || (shellFront && observed.Source is CwdSources.Osc7 or CwdSources.Process)
            // A far shell's report is its own prompt's (the user cd'd there), and the first place after "unknown" ends a gap.
            || observed.Source == CwdSources.Remote
            || _shown?.Source is CwdSources.Unknown or CwdSources.Pending;
        return Apply(observed, exempt, now);
    }

    private CwdObservation? Rank(PlaceFacts f, bool shellFront, DateTime now)
    {
        if (!shellFront)
        {
            if (f.FrontTransparent)
            {
                // Only a report of THIS generation is the far side's: one from before is the local shell's.
                if (f.Report is { } report && f.ReportSeq > _seqAtGeneration)
                    return new CwdObservation(report.Path, CwdSources.Remote, NullIfEmpty(report.Host), f.ReportAt ?? now);
                return new CwdObservation(null, now - _generationAt >= UnknownAfter ? CwdSources.Unknown : CwdSources.Pending, null, _generationAt);
            }
            if (!string.Equals(f.FrontCwd, _frontCwd, StringComparison.Ordinal))
            {
                _frontCwd = f.FrontCwd;
                _frontCwdChangedAt = now;
            }
            if (Agent(f, _frontCwdChangedAt) is { } agent) return agent;
            if (f.FrontCwd is { Length: > 0 } front) return new CwdObservation(front, CwdSources.Foreground, null, _frontCwdChangedAt);
            // The foreground cannot be read (Windows: a child whose PEB is denied): the shell's report stays valid, so
            // `npm run dev` started from pwsh shows the shell's directory rather than nothing.
        }
        else if (Agent(f, _processCwdChangedAt) is { } agent)
        {
            // A terminal started AS the agent: its own process is the agent, and its hook says where it works now.
            return agent;
        }
        if (f.LocalReport is { Length: > 0 } said) return new CwdObservation(said, CwdSources.Osc7, null, f.ReportAt ?? now);
        if (f.ProcessCwd is { Length: > 0 } own) return new CwdObservation(own, CwdSources.Process, null, _processCwdChangedAt);
        return null;
    }

    private CwdObservation? Agent(PlaceFacts f, DateTime polledChangedAt) =>
        f.AgentInFront && f.AgentCwd is { Length: > 0 } cwd && f.AgentAt is { } at && at >= _generationAt && at > polledChangedAt
            ? new CwdObservation(cwd, CwdSources.Agent, null, at)
            : null;

    private CwdObservation? Apply(CwdObservation? observed, bool exempt, DateTime now)
    {
        if (observed is null)
        {
            _candidate = null;
            return _shown;
        }
        if (_shown is null || exempt || _shown.SamePlace(observed))
        {
            // The same place said by a newer source keeps the newer source (a foreground directory the agent confirms).
            _shown = observed;
            _candidate = null;
            return _shown;
        }
        if (_candidate is not null && _candidate.SamePlace(observed))
        {
            if (now - _candidateSince >= Hold)
            {
                _shown = observed;
                _candidate = null;
            }
            return _shown;
        }
        _candidate = observed;
        _candidateSince = now;
        return _shown;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}

/// <summary>
/// Programs that carry a shell from somewhere else in front of the user: while one is in the foreground, the local
/// directory says nothing about where the user is working, and an OSC 7 that arrives is the far side's.
/// </summary>
internal static class TransparentPrograms
{
    private static readonly HashSet<string> Always = new(StringComparer.OrdinalIgnoreCase)
    {
        "ssh", "mosh", "mosh-client", "et", "tmux", "screen", "wsl", "su", "telnet",
    };

    /// <summary>Whether a program named <paramref name="name"/> (an image name; <c>.exe</c> ignored) run with
    /// <paramref name="args"/> is transparent.</summary>
    internal static bool Is(string? name, IReadOnlyList<string>? args)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var program = Path.GetFileName(name.Replace('\\', '/'));
        if (program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) program = program[..^4];
        if (Always.Contains(program)) return true;
        var rest = args is null ? [] : args.Skip(args.Count > 0 && LooksLikeSelf(args[0], program) ? 1 : 0).ToList();
        return program.ToLowerInvariant() switch
        {
            "docker" or "podman" or "kubectl" or "nerdctl" => rest.Contains("exec", StringComparer.Ordinal)
                || (rest.Contains("run", StringComparer.Ordinal) && rest.Any(a => a is "-it" or "-ti" or "-i")),
            "sudo" or "doas" => rest.Any(a => a is "-i" or "-s" or "--login" or "--shell"),
            _ => false,
        };
    }

    private static bool LooksLikeSelf(string first, string program)
    {
        var f = Path.GetFileName(first.Replace('\\', '/'));
        if (f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) f = f[..^4];
        return string.Equals(f, program, StringComparison.OrdinalIgnoreCase);
    }
}
