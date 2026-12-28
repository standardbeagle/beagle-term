using System.Text;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// A Claude started INSIDE a shell terminal (the user typed <c>claude</c> at a bash prompt) has no resume record of its
/// own unless its SessionStart hook reported one (OSC 7577): its terminal's command is the shell, and restarting that
/// gives a fresh shell. When the replace is announced, the daemon that is going finds the Claude under the shell and the
/// conversation it was in — the one its hook reported, else the one its argv names, else the newest of the directory it runs in —
/// and records <c>claude … --resume &lt;id&gt;</c> (<see cref="ClaudeResumeArgv"/>, the one resume rule). The daemon
/// that comes next types that into the restarted shell once it is proven to be at its prompt (<see cref="HeldShellResume"/>),
/// then the continuation follows as for any agent. No conversation found: the shell comes back as it is, and the log
/// says why.
/// </summary>
internal static class ShellAgentResume
{
    /// <summary>
    /// The resume command for the Claude running under <paramref name="rootPid"/>, or null and the reason. Pure over its
    /// inputs: the process table, Claude's projects directory, where a process runs (<paramref name="cwdOf"/>),
    /// and what a Claude's own hook said it is in (<paramref name="reported"/>, with the process that said it): that comes
    /// first, as its argv goes on naming the conversation a <c>/clear</c> has left. It counts only for that process, whose
    /// flags go along: a shell can hold two Claudes, and one's permissions never go with the other's conversation. Only
    /// Linux can take such reports, so a Claude that names nothing is still looked for by directory, unless another one
    /// runs there or may do so: the newest file may be that one's, and the wrong conversation would be told to continue.
    /// <paramref name="rootToo"/>: the terminal was spawned as Claude, so its first process may be the one.
    /// </summary>
    internal static (IReadOnlyList<string>? Argv, string? Why) Find(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table,
        string projectsRoot, Func<int, string?> cwdOf, DateTime nowUtc,
        (int Pid, IReadOnlyList<string> Argv)? reported = null, bool rootToo = false)
    {
        if (rootPid <= 0 || table.Count == 0) return (null, "no-process-table");
        var reporter = reported is { } r ? FindAgent(rootPid, table, "claude", rootToo, r.Pid) : null;
        if ((reporter ?? FindAgent(rootPid, table, "claude", rootToo)) is not { } claude) return (null, "no-claude-process");
        var argv = ClaudeArgv(claude);
        var sessionId = (reporter is null ? null : ClaudeResumeArgv.OwnSessionId(reported!.Value.Argv)) ?? ClaudeResumeArgv.OwnSessionId(argv);
        if (sessionId is null)
        {
            // A plain `claude`, `claude --continue` or a copy without an id given: the conversation is the newest one of the directory it runs in.
            var cwd = cwdOf(claude.Pid);
            if (string.IsNullOrEmpty(cwd)) return (null, "claude-cwd-unknown");
            // Its own launcher, or the program it launched, is no other one.
            if (table.Any(p => p.Pid != claude.Pid && p.ParentPid != claude.Pid && p.Pid != claude.ParentPid
                    && AgentProcessDetector.Match(p) == "claude" && (cwdOf(p.Pid) is not { Length: > 0 } theirs
                    || string.Equals(ClaudeSessionDirectory.Encode(theirs), ClaudeSessionDirectory.Encode(cwd), StringComparison.OrdinalIgnoreCase))))
                return (null, "another-claude-here");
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
    internal static (IReadOnlyList<string>? Argv, string? Why) FindAgy(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table, bool rootToo = false)
    {
        if (rootPid <= 0 || table.Count == 0) return (null, "no-process-table");
        if (FindAgent(rootPid, table, "agy", rootToo) is not { } agy) return (null, "no-agy-process");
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

    /// <summary>
    /// The nearest process of <paramref name="agent"/> under the shell, breadth first (as <see cref="AgentProcessDetector.Find"/>
    /// walks); with <paramref name="only"/>, that one process or null.
    /// </summary>
    private static AgentProcessDetector.ProcInfo? FindAgent(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table, string agent, bool rootToo = false, int? only = null)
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
            if ((rootToo || pid != rootPid) && (only is null || pid == only) && byPid.TryGetValue(pid, out var info) && AgentProcessDetector.Match(info) == agent) return info;
            foreach (var child in byParent[pid])
                if (seen.Add(child.Pid)) queue.Enqueue(child.Pid);
        }
        return null;
    }

    /// <summary>
    /// Whether the agent under the shell is the one <paramref name="resume"/> brings back: Claude by its conversation id;
    /// agy, which names none, by the very same command line. Another conversation is another agent.
    /// </summary>
    internal static bool Runs(int rootPid, IReadOnlyList<AgentProcessDetector.ProcInfo> table, IReadOnlyList<string> resume)
    {
        if (rootPid <= 0 || table.Count == 0) return false;
        if (ClaudeTurnTail.FromArgv(resume) is { SessionId: { } id })
            return FindAgent(rootPid, table, "claude") is { } claude && ClaudeResumeArgv.OwnSessionId(ClaudeArgv(claude)) == id;
        return resume is ["agy", ..] && FindAgent(rootPid, table, "agy") is { } agy && agy.Args.SequenceEqual(resume.Skip(1));
    }

    /// <summary>Claude's own argv, program first: an interpreter-hosted one (<c>node …/claude …</c>) starts at its script.</summary>
    private static List<string> ClaudeArgv(AgentProcessDetector.ProcInfo p)
    {
        if (ClaudeResumeArgv.IsClaude(p.Name)) return [p.Name, .. p.Args];
        for (var i = 0; i < p.Args.Count; i++)
            if (ClaudeResumeArgv.IsClaude(p.Args[i])) return ["claude", .. p.Args.Skip(i + 1)];
        return ["claude"];
    }

    /// <summary>The conversation the line names, or null: agy's names none. All a log may say of it: the rest can be the user's own words.</summary>
    internal static string? ConversationId(IReadOnlyList<string> argv) => ClaudeTurnTail.FromArgv(argv)?.SessionId;

    /// <summary>
    /// The shortest line that brings the conversation back, for where the user's own words may not go (the event log is a
    /// file): the agent and what names its conversation, without its other arguments. Null when nothing names it.
    /// </summary>
    internal static string? ShortLine(IReadOnlyList<string> argv) =>
        ConversationId(argv) is { } id ? $"claude --resume {id}" : argv is ["agy", ..] ? "agy --continue" : null;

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
            if (word.Length > 0 && word.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '=' or ':' || c == ',' && !pwsh)) // a comma makes a list there
                sb.Append(word);
            else if (pwsh) sb.Append('\'').Append(word.Replace("'", "''")).Append('\'');
            else sb.Append('\'').Append(word.Replace("'", "'\\''")).Append('\'');
        }
        return sb.ToString();
    }

    /// <summary>How long a restarted shell may take to come to its prompt before the user is told the line is held.</summary>
    internal static readonly TimeSpan ReadyWait = TimeSpan.FromSeconds(10);
    /// <summary>How long the prompt must stand unchanged before the line is typed at it.</summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(600);
}
