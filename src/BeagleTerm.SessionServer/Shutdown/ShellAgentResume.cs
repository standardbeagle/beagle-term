using System.Text;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// A Claude started INSIDE a shell terminal (the user typed <c>claude</c> at a bash prompt) has no resume record of its
/// own unless its SessionStart hook reported one (OSC 7577): its terminal's command is the shell, and restarting that
/// gives a fresh shell. When the replace is announced, the daemon that is going finds the Claude under the shell and the
/// conversation it was in — its argv when that names one, else the newest conversation of the directory it runs in —
/// and records <c>claude … --resume &lt;id&gt;</c> (<see cref="ClaudeResumeArgv"/>, the one resume rule). The daemon
/// that comes next types that into the restarted shell once it is at its prompt (<see cref="TypeWhenReadyAsync"/>),
/// then the continuation follows as for any agent. No conversation found: the shell comes back as it is, and the log
/// says why.
/// </summary>
internal static class ShellAgentResume
{
    /// <summary>
    /// The resume command for the Claude running under <paramref name="rootPid"/>, or null and the reason. Pure over its
    /// inputs: the process table, Claude's projects directory, and where a process runs (<paramref name="cwdOf"/>).
    /// </summary>
    internal static (IReadOnlyList<string>? Argv, string? Why) Find(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table,
        string projectsRoot, Func<int, string?> cwdOf, DateTime nowUtc)
    {
        if (rootPid <= 0 || table.Count == 0) return (null, "no-process-table");
        if (FindClaude(rootPid, table) is not { } claude) return (null, "no-claude-process");
        var argv = ClaudeArgv(claude);
        string? sessionId = ClaudeTurnTail.FromArgv(argv) is { SessionId: { } named } ? named : null;
        if (sessionId is null)
        {
            // A plain `claude` or `claude --continue`: the conversation is the newest one of the directory it runs in.
            var cwd = cwdOf(claude.Pid);
            if (string.IsNullOrEmpty(cwd)) return (null, "claude-cwd-unknown");
            ClaudeTurnTail.Read(projectsRoot, new ClaudeTurnTail.SessionRef(null, true), cwd, nowUtc, out sessionId);
            if (sessionId is null) return (null, "no-conversation-found");
        }
        return ClaudeResumeArgv.Build(argv, sessionId, keepPrint: false) is { } resume ? (resume, null) : (null, "not-resumable");
    }

    /// <summary>The nearest Claude under the shell, breadth first (as <see cref="AgentProcessDetector.Find"/> walks).</summary>
    private static AgentProcessDetector.ProcInfo? FindClaude(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table)
    {
        var byParent = table.ToLookup(p => p.ParentPid);
        var byPid = new Dictionary<int, AgentProcessDetector.ProcInfo>();
        foreach (var p in table) byPid[p.Pid] = p;
        var seen = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0 && seen.Count < 4096)
        {
            var pid = queue.Dequeue();
            if (pid != rootPid && byPid.TryGetValue(pid, out var info) && AgentProcessDetector.Match(info) == "claude") return info;
            foreach (var child in byParent[pid])
                if (seen.Add(child.Pid)) queue.Enqueue(child.Pid);
        }
        return null;
    }

    /// <summary>Claude's own argv, program first: an interpreter-hosted one (<c>node …/claude …</c>) starts at its script.</summary>
    private static List<string> ClaudeArgv(AgentProcessDetector.ProcInfo p)
    {
        if (ClaudeResumeArgv.IsClaude(p.Name)) return [p.Name, .. p.Args];
        for (var i = 0; i < p.Args.Count; i++)
            if (ClaudeResumeArgv.IsClaude(p.Args[i])) return ["claude", .. p.Args.Skip(i + 1)];
        return ["claude"];
    }

    /// <summary>
    /// The line typed into the shell: each word quoted only when it must be, in the shell's own quoting (PowerShell's
    /// <c>''</c>, else POSIX <c>'\''</c>), program first.
    /// </summary>
    internal static string CommandLine(IReadOnlyList<string> argv, string? shell)
    {
        var pwsh = ActivityClassifier.ProgramName(shell)?.ToLowerInvariant() is "pwsh" or "powershell";
        var sb = new StringBuilder();
        foreach (var word in argv)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (word.Length > 0 && word.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '=' or ':' or ','))
                sb.Append(word);
            else if (pwsh) sb.Append('\'').Append(word.Replace("'", "''")).Append('\'');
            else sb.Append('\'').Append(word.Replace("'", "'\\''")).Append('\'');
        }
        return sb.ToString();
    }

    /// <summary>How long a restarted shell is given to draw its prompt, and how long it must then stay quiet.</summary>
    internal static readonly TimeSpan ReadyWait = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(600);

    /// <summary>
    /// Types <paramref name="line"/> (and Enter) into the shell once it has drawn something and gone quiet — its prompt —
    /// or after <see cref="ReadyWait"/> regardless: a terminal's input is queued until the shell reads it, so a slow rc
    /// file delays the command, it does not lose it. False when the shell ended first.
    /// </summary>
    internal static async Task<bool> TypeWhenReadyAsync(Func<string?> screen, Func<bool> alive, Action<string> write, string line,
        TimeProvider? time = null, CancellationToken ct = default)
    {
        time ??= TimeProvider.System;
        var start = time.GetUtcNow();
        string? last = null;
        var since = start;
        while (time.GetUtcNow() - start < ReadyWait)
        {
            if (!alive()) return false;
            var now = time.GetUtcNow();
            var tail = screen();
            if (tail != last) { last = tail; since = now; }
            else if (!string.IsNullOrWhiteSpace(tail) && now - since >= Quiet) break;
            await Task.Delay(TimeSpan.FromMilliseconds(150), time, ct).ConfigureAwait(false);
        }
        if (!alive()) return false;
        write(line + "\r");
        return true;
    }
}
