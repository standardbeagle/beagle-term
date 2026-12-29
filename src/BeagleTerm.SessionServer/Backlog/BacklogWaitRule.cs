namespace BeagleTerm.SessionServer.Backlog;

using static AgentProcessDetector;
using ProcInfo = AgentProcessDetector.ProcInfo;

/// <summary>A program that only waits for something that is not work of the agent on this host.</summary>
/// <param name="What">What is waited for, as the slot's text says it ("a timer"). Never the command line: that may hold a secret.</param>
/// <param name="Is">Whether a command line, its program first, is one.</param>
internal sealed record KnownWait(string What, Func<IReadOnlyList<string>, bool> Is);

/// <summary>
/// Whether all that is alive behind an agent only waits (DESIGN.md §5.2), read from the process tree. An agent runs each command in a
/// shell of its own (<c>bash -c</c>); such a shell only waits when a <see cref="KnownWait"/> runs in it and nothing beside that but
/// what reads its output. What runs beneath a wait is not looked at: it holds room of its own. Whatever is not recognised is said to be
/// unknown, and the slot is then kept by the older rule. Pure.
/// </summary>
internal static class BacklogWaitRule
{
    /// <summary>The waits every host knows. A component that books work elsewhere adds its own (<see cref="BacklogWaitWatch.Add"/>).</summary>
    internal static readonly IReadOnlyList<KnownWait> Everywhere =
    [
        new("a timer", a => Program(a) == "sleep"),
        new("a pull request's checks", a => Program(a) == "gh" && a.Count > 2 && (a[1], a[2]) is ("pr", "checks") or ("run", "watch")),
        new("a log it follows", a => Program(a) == "tail" && a.Skip(1).Any(o => o is "-f" or "-F" || o.StartsWith("--follow", StringComparison.Ordinal))),
    ];

    /// <param name="What">The first thing waited for, or null: no wait is there.</param>
    /// <param name="Commands">What the agent runs, each in its own shell.</param>
    /// <param name="Helpers">The agent's own children that are no commands of its (MCP servers): idle ones don't matter.</param>
    internal sealed record Reading(string? What, IReadOnlyList<Command> Commands, IReadOnlyList<int> Helpers);

    /// <param name="Waits">It only waits now; else it holds something not recognised.</param>
    /// <param name="Used">The CPU it has used so far, in clock ticks, without what the runs it waits for now used.</param>
    /// <param name="Awaited">Those runs, and the CPU of each.</param>
    internal sealed record Command(int Pid, bool Waits, long Used, IReadOnlyList<BacklogWaitWatch.AwaitedUse> Awaited);

    /// <summary>What runs under a terminal's process <paramref name="root"/>. Null: this host's table doesn't say (no command lines, which it has where it has CPU times, or no such process).</summary>
    internal static Reading? Read(int root, IReadOnlyList<ProcInfo> table, IReadOnlyList<KnownWait> known)
    {
        var (byPid, childrenOf) = Tree(table);
        if (!byPid.TryGetValue(root, out var top) || top.CpuTicks < 0) return null;
        var agent = FindProcess(root, table);
        string? what = null;
        List<Command> commands = [];
        List<int> helpers = [];
        var used = 0L;
        List<BacklogWaitWatch.AwaitedUse> awaited = [];
        var left = ProcessesReadAtMost;

        if (agent is null) Sort(top);
        else
        {
            foreach (var child in childrenOf[agent.Pid])
                if (IsCommandShell(Line(child))) Sort(child);
                else helpers.Add(child.Pid);
            // The shell over the agent, and what else runs there.
            var below = agent.Pid;
            for (var up = agent; up.Pid != root && byPid.TryGetValue(up.ParentPid, out var over) && left-- > 0; up = over)
            {
                foreach (var beside in childrenOf[over.Pid].Where(c => c.Pid != below)) Sort(beside);
                below = over.Pid;
            }
        }
        return new Reading(what, commands, helpers);

        void Sort(ProcInfo p)
        {
            used = 0;
            awaited = [];
            var waits = Judge(p, inShell: false) == Kind.Waits;
            commands.Add(new Command(p.Pid, waits, used, awaited));
        }

        Kind Judge(ProcInfo p, bool inShell)
        {
            if (left-- <= 0) return Kind.Unknown;
            var line = Line(p);
            var words = Words(line);
            if (known.FirstOrDefault(k => k.Is(words)) is { } wait)
            {
                what ??= wait.What;
                awaited.Add(new(p.Pid, CpuOf([p.Pid], table) ?? 0));
                return Kind.Waits;
            }
            var children = childrenOf[p.Pid].ToList();
            var shell = IsShell(line);
            if (!shell && !Wrappers.Contains(Program(words)))
            {
                used += CpuOf([p.Pid], table) ?? 0;
                return inShell && children.Count == 0 && IsReader(words) ? Kind.Reads : Kind.Unknown;
            }
            used += p.CpuTicks;
            if (shell && children.Count == 0) return inShell ? Kind.Reads : Kind.Unknown;
            var kinds = children.Select(c => Judge(c, inShell: true)).ToList();
            return kinds.Contains(Kind.Unknown) || kinds.Count == 0 ? Kind.Unknown
                : kinds.Contains(Kind.Waits) ? Kind.Waits
                : inShell ? Kind.Reads : Kind.Unknown;
        }
    }

    private enum Kind { Unknown, Waits, Reads }

    private const int ProcessesReadAtMost = 512;

    private static readonly HashSet<string> ShellNames = new(StringComparer.Ordinal) { "sh", "bash", "dash", "zsh" };
    /// <summary>They run one other program and do nothing beside it.</summary>
    private static readonly HashSet<string> Wrappers = new(StringComparer.Ordinal) { "timeout", "env", "nice", "ionice", "nohup", "setsid", "stdbuf", "time" };
    /// <summary>They do as much as they are given to read. Claude Code's own shells run <c>ugrep</c> for grep.</summary>
    private static readonly HashSet<string> Readers = new(StringComparer.Ordinal)
        { "tail", "head", "tee", "grep", "egrep", "ugrep", "sed", "awk", "gawk", "mawk", "cat", "tr", "cut", "jq", "ts", "sort", "uniq", "wc" };

    private static bool IsReader(IReadOnlyList<string> words) => Readers.Contains(Program(words))
        && !(Program(words) is "grep" or "egrep" or "ugrep" && words.Skip(1).Any(w => w.StartsWith("--recursive", StringComparison.Ordinal)
            || w.Length > 1 && w[0] == '-' && w[1] != '-' && w.AsSpan().ContainsAny('r', 'R')));

    /// <summary>A process's command line, its program first: the table keeps that apart (<see cref="ProcInfo.Name"/>).</summary>
    private static IReadOnlyList<string> Line(ProcInfo p) => [p.Name, .. p.Args];

    /// <summary>The CPU the trees under these processes used so far, in clock ticks; null when that cannot be told.</summary>
    internal static long? CpuOf(IReadOnlyList<int> roots, IReadOnlyList<ProcInfo> table)
    {
        var (byPid, childrenOf) = Tree(table);
        long ticks = 0;
        var seen = new HashSet<int>(roots);
        var open = new Queue<int>(seen);
        while (open.TryDequeue(out var pid))
        {
            if (!byPid.TryGetValue(pid, out var p) || p.CpuTicks < 0 || seen.Count > 4096) return null;
            ticks += p.CpuTicks;
            foreach (var child in childrenOf[pid])
                if (seen.Add(child.Pid)) open.Enqueue(child.Pid);
        }
        return ticks;
    }

    /// <summary>A program's name, without its folder.</summary>
    internal static string Program(IReadOnlyList<string> words) => words.Count == 0 ? "" : words[0][(words[0].LastIndexOf('/') + 1)..].TrimStart('-');

    private static bool IsShell(IReadOnlyList<string> args) => ShellNames.Contains(Program(args)) && ScriptAt(args) is null;

    /// <summary>A shell that was given its command (<c>bash -c</c>): what an agent runs a command in.</summary>
    private static bool IsCommandShell(IReadOnlyList<string> args) => IsShell(args) && args.Skip(1).TakeWhile(a => a.StartsWith('-')).Any(IsCommandOption);

    private static bool IsCommandOption(string option) => option.Length > 1 && option[0] == '-' && option[1] != '-' && option.Contains('c');

    /// <summary>The command line of the script a shell runs (<c>bash /x/gh pr checks 1</c> is gh's), else as it is.</summary>
    private static IReadOnlyList<string> Words(IReadOnlyList<string> args) =>
        ShellNames.Contains(Program(args)) && ScriptAt(args) is { } at ? [.. args.Skip(at)] : args;

    private static int? ScriptAt(IReadOnlyList<string> args)
    {
        for (var i = 1; i < args.Count; i++)
        {
            if (!args[i].StartsWith('-')) return i;
            if (IsCommandOption(args[i])) return null;
        }
        return null;
    }
}
