using System.Text;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// A Claude started INSIDE a shell terminal (the user typed <c>claude</c> at a bash prompt) has no resume record of its
/// own unless its SessionStart hook reported one (OSC 7577): its terminal's command is the shell, and restarting that
/// gives a fresh shell. When the replace is announced, the daemon that is going finds the Claude under the shell and the
/// conversation it was in — its argv when that names one, else the newest conversation of the directory it runs in —
/// and records <c>claude … --resume &lt;id&gt;</c> (<see cref="ClaudeResumeArgv"/>, the one resume rule). The daemon
/// that comes next types that into the restarted shell once it is at its prompt (<see cref="WaitUntilReadyAsync"/>),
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

    /// <summary>
    /// The resume command for the agy (Google Antigravity CLI) running under <paramref name="rootPid"/>, or null and the
    /// reason: its own flags with <c>--continue</c> — agy continues the newest conversation OF ITS DIRECTORY, which is the
    /// directory the restarted shell comes back in. agy reports no conversation id to BeagleTerm (it runs none of the
    /// plugin's hooks), so the directory is what names it, as for <c>claude --continue</c>. A one-shot
    /// (<c>-p</c>/<c>--print</c>/<c>--prompt</c>) has nothing to continue. Pure over its inputs.
    /// </summary>
    internal static (IReadOnlyList<string>? Argv, string? Why) FindAgy(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table)
    {
        if (rootPid <= 0 || table.Count == 0) return (null, "no-process-table");
        if (FindAgent(rootPid, table, "agy") is not { } agy) return (null, "no-agy-process");
        return AgyResumeArgv(agy.Args) is { } argv ? (argv, null) : (null, "not-resumable");
    }

    /// <summary>
    /// <c>agy &lt;flags&gt; --continue</c> from agy's arguments: what named a conversation (<c>-c</c>, <c>--continue</c>,
    /// <c>-r</c>/<c>--resume</c>/<c>--conversation</c> and its value) and an initial prompt (<c>-i</c>/
    /// <c>--prompt-interactive</c> and its value — typed again it would be asked again) are dropped, the rest kept in
    /// order. Null for a one-shot. agy's flags are Go flags: <c>-x</c> and <c>--x</c> are the same, and a value may be
    /// joined with <c>=</c>.
    /// </summary>
    internal static List<string>? AgyResumeArgv(IReadOnlyList<string> args)
    {
        var kept = new List<string> { "agy" };
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a == "--") { kept.AddRange(args.Skip(i)); break; }
            var name = a.StartsWith("--", StringComparison.Ordinal) ? a[2..] : a.StartsWith('-') ? a[1..] : null;
            var bare = name?.Split('=', 2)[0];
            var joined = name?.Contains('=') == true;
            switch (bare)
            {
                case "p" or "print" or "prompt":
                    return null;
                case "c" or "continue":
                    continue;
                case "r" or "resume" or "conversation" or "i" or "prompt-interactive":
                    if (!joined) i++;
                    continue;
            }
            kept.Add(a);
        }
        kept.Add("--continue");
        return kept;
    }

    /// <summary>The pid of the nearest <paramref name="agent"/> under the shell, or null: whose directory its conversation is filed under.</summary>
    internal static int? AgentPid(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table, string agent) =>
        rootPid > 0 && table.Count > 0 ? FindAgent(rootPid, table, agent)?.Pid : null;

    /// <summary>The nearest process of <paramref name="agent"/> under the shell, breadth first.</summary>
    private static AgentProcessDetector.ProcInfo? FindAgent(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table, string agent)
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
            if (pid != rootPid && byPid.TryGetValue(pid, out var info) && AgentProcessDetector.Match(info) == agent) return info;
            foreach (var child in byParent[pid])
                if (seen.Add(child.Pid)) queue.Enqueue(child.Pid);
        }
        return null;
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
    /// Waits until the shell has drawn something and gone quiet — its prompt — or <see cref="ReadyWait"/> has passed
    /// regardless: a terminal's input is queued until the shell reads it, so a slow rc file delays the command, it does
    /// not lose it. False when the shell ended first. The line itself is typed through the daemon's one input writer.
    /// </summary>
    internal static async Task<bool> WaitUntilReadyAsync(Func<string?> screen, Func<bool> alive,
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
        return alive();
    }
}
