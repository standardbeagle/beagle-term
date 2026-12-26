using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>Where a shell's terminal is, for input that may only go to the shell itself.</summary>
internal enum ShellPromptState
{
    /// <summary>Proven: the shell itself is reading a command line.</summary>
    AtPrompt,
    /// <summary>It may be; nothing proves it. Only the user may say so.</summary>
    Unproven,
    /// <summary>Something asks: a passphrase, a [Y/n], a key.</summary>
    Question,
    /// <summary>The shell is not reading a command line: a start-up file, a command, a full-screen program.</summary>
    Busy,
}

/// <summary>
/// What the kernel says about a shell and its terminal, on Linux. <see cref="Readable"/> false: it should have an answer
/// and has none, which proves nothing.
/// </summary>
/// <param name="Shell">The program's own name (<c>comm</c>): an rc file's <c>exec fish</c> keeps the pid and changes this.</param>
/// <param name="OwnForeground">The shell's own process group is the terminal's foreground one.</param>
/// <param name="Canonical">The terminal hands input over by the line (ICANON): a command or <c>read</c> gets it, not a line editor.</param>
/// <param name="MapsEnter">Enter arrives as a newline (ICRNL). A line editor switches it off; <c>read -n1</c> leaves it on.</param>
/// <param name="OthersInGroup">A child runs in the shell's own group, as a start-up file's commands do.</param>
/// <param name="WaitsForInput">The shell sleeps in a read or poll, not in a wait for that child.</param>
internal sealed record ShellTty(bool Readable, string? Shell = null, bool OwnForeground = false, bool Canonical = false, bool Echo = false,
    bool MapsEnter = false, bool OthersInGroup = false, bool WaitsForInput = false)
{
    internal static readonly ShellTty Unreadable = new(false);
}

/// <summary>
/// Is this shell at its prompt? Quiet and a drawn line say nothing: a start-up file's passphrase, <c>[Y/n]</c> or
/// <c>read</c> is quiet too, and takes what is typed as its answer. Proof is the shell's own state: it is the foreground
/// program, nothing else runs in its group, its line editor holds the terminal. That is true of <c>read -e</c> and of the
/// second line of an unfinished command too, so the line it drew has to be a prompt of a well-known shape, or carry the
/// shell's own mark (<c>OSC 133;A</c>). Where the kernel cannot be asked (Windows, macOS) the line alone counts.
/// Everything else, a themed prompt without that mark included, is not proven, and the caller holds its input back.
/// </summary>
internal static class ShellPromptProbe
{
    private enum Kind { Editor, Pwsh, Plain, Unknown }

    private static readonly TimeSpan MatchBudget = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Prompts nobody writes a question as: PowerShell's, cmd's, <c>user@host:~/dir$</c>, <c>[user@host dir]$</c>,
    /// <c>user@host dir %</c>, <c>bash-5.2$</c>, and a line of only the sign. The sign stands once, at the end: a command
    /// after the prompt (<c>~$ echo &gt;</c>) is none of them.
    /// </summary>
    private static readonly Regex WellKnown = new(
        @"^(?:\([^)]{1,80}\) )?(?:PS [^\s>][^>]*>|[A-Za-z]:\\[^>]*>|[\w.-]+@[\w.-]+[: ][~/][^$#%>]*[$#%>]|" +
        @"\[[\w.-]+@[\w.-]+ [^\]$#%>]+\][$#%]|[\w.-]+@[\w.-]+ [^\s$#%>]+ %|(?:ba|z|k|da)?sh-\d[\d.]*[$#]|[$#%])$",
        RegexOptions.CultureInvariant, MatchBudget);

    /// <summary><c>user@host:~/secret:</c>, a prompt that reads like a question.</summary>
    private static readonly Regex PromptEndingInAColon = new(@"^[\w.-]+@[\w.-]+:[~/]\S*:$", RegexOptions.CultureInvariant, MatchBudget);

    /// <summary>The verdict. Pure over its inputs.</summary>
    /// <param name="program">The terminal's command, used where the kernel names no program.</param>
    /// <param name="line">The input line up to the cursor, wrapped rows joined; null on the alternate screen.</param>
    /// <param name="tty">What the kernel said; null where it cannot be asked.</param>
    /// <param name="marked">The shell marked a prompt start and nothing that could answer was typed since.</param>
    /// <param name="textAfter">Something is drawn after the cursor. Without the mark it may be a command the user recalled and went to the start of.</param>
    internal static ShellPromptState Judge(string? program, string? line, ShellTty? tty, bool marked, bool textAfter = false)
    {
        if (line is null) return ShellPromptState.Busy;
        line = line.TrimEnd();
        var asks = LooksLikeQuestion(line);
        var isPrompt = line.Length > 0 && !asks && (marked || !textAfter && Matches(WellKnown, line));
        var orAsks = asks && !Matches(PromptEndingInAColon, line) ? ShellPromptState.Question : ShellPromptState.Unproven;
        if (tty is not { Readable: true }) return tty is null && isPrompt ? ShellPromptState.AtPrompt : orAsks;

        var kind = KindOf(tty.Shell ?? program);
        if (!tty.OwnForeground) return ShellPromptState.Busy;
        // A child in the shell's group is what the shell waits for, unless the shell itself is reading (`sleep 30 &` in an
        // rc file). PowerShell's threads do not show which.
        if (tty.OthersInGroup && (kind == Kind.Pwsh || !tty.WaitsForInput)) return ShellPromptState.Busy;
        if (tty.Canonical || tty.Echo || tty.MapsEnter)
        {
            // No line editor. A shell that reads one key, or without echo, asks; one that reads a line may.
            if (!tty.Canonical || !tty.Echo || asks) return ShellPromptState.Question;
            if (tty.OthersInGroup) return ShellPromptState.Busy;
            if (kind == Kind.Plain && isPrompt) return ShellPromptState.AtPrompt; // it has no line editor
            if (!EndsLikeAPrompt(line)) return ShellPromptState.Busy;
            // bash and its like draw their prompt with their line editor on: this is `read -p 'Name> '`, unless it is a well-known prompt (`bash --noediting`).
            return kind == Kind.Editor && !isPrompt ? ShellPromptState.Question : ShellPromptState.Unproven;
        }
        return isPrompt && kind != Kind.Unknown ? ShellPromptState.AtPrompt : orAsks;
    }

    private static bool LooksLikeQuestion(string line) =>
        line.Length > 0 && (line[^1] is '?' or ':' or ']' || ActivityClassifier.IsQuestion(line));

    internal static bool EndsLikeAPrompt(string line) =>
        line.Length > 0 && (line[^1] is '$' or '#' or '%' or '>' or '❯' or '➜' or 'λ' or '»' or '›' or (>= '\uE0A0' and <= '\uE0D7')
            || line[0] is '➜' or '❯');

    private static bool Matches(Regex shape, string line)
    {
        try { return line.Length <= 400 && shape.IsMatch(line); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static Kind KindOf(string? program) => ActivityClassifier.ProgramName(program)?.TrimStart('-').ToLowerInvariant() switch
    {
        "bash" or "zsh" or "fish" or "ksh" or "ksh93" or "mksh" => Kind.Editor,
        "pwsh" or "powershell" or "ps-bash" => Kind.Pwsh,
        "sh" or "dash" or "ash" or "busybox" => Kind.Plain,
        _ => Kind.Unknown,
    };

    // ---- the kernel's answer (Linux) ---------------------------------------------------------------------------

    private const int InputFlags = 0, LocalFlags = 12, TermiosBytes = 64, MostNested = 4;
    private const uint Icrnl = 0x100, Icanon = 0x2, EchoFlag = 0x8;
    private const int NoCtty = 0x100, NonBlock = 0x800, CloseOnExec = 0x80000;

    /// <summary>
    /// The shell at <paramref name="pid"/>, or the one it started and waits for (an rc file's <c>fish</c>): that one draws
    /// the prompt. Null where the kernel cannot be asked.
    /// </summary>
    internal static ShellTty? Read(int pid)
    {
        if (!OperatingSystem.IsLinux()) return null;
        for (var depth = 0; ; depth++)
        {
            if (ReadOne(pid, out var onlyChild) is not { } tty) return ShellTty.Unreadable;
            if (depth >= MostNested || tty.WaitsForInput || onlyChild is not { } child || KindOf(tty.Shell) != Kind.Editor
                || KindOf(Comm(child)) != Kind.Editor) return tty;
            pid = child;
        }
    }

    private static ShellTty? ReadOne(int pid, out int? onlyChild)
    {
        onlyChild = null;
        if (pid <= 0 || StatOf(pid) is not { } own || own.State == 'Z') return null;
        if (PtyScreenOwners.ChildrenOf(pid) is not { } listed) return null;
        var children = listed.Where(c => PtyScreenOwners.ReadStat(c) is { State: not 'Z' }).ToList();
        if (children.Count == 1) onlyChild = children[0];
        if (Termios(pid) is not { } flags) return null;
        return new ShellTty(true, own.Comm, own.Foreground == own.Group,
            Canonical: (flags.Local & Icanon) != 0, Echo: (flags.Local & EchoFlag) != 0, MapsEnter: (flags.Input & Icrnl) != 0,
            OthersInGroup: children.Any(c => PtyScreenOwners.ReadStat(c) is { } s && s.Group == own.Group),
            WaitsForInput: IsReading(pid));
    }

    /// <summary>Whether it sleeps in a poll or a terminal read. "0" (a kernel that does not say, or a running program) is no.</summary>
    private static bool IsReading(int pid) =>
        ReadProc(pid, "wchan") is { } at && (at.Contains("poll", StringComparison.Ordinal) || at.Contains("select", StringComparison.Ordinal)
            || at.Contains("wait_woken", StringComparison.Ordinal) || at.Contains("tty_read", StringComparison.Ordinal));

    private static string? Comm(int pid) => ReadProc(pid, "comm")?.Trim();

    private static (string Comm, char State, int Group, int Foreground)? StatOf(int pid)
    {
        if (ReadProc(pid, "stat") is not { } text) return null;
        int open = text.IndexOf('('), close = text.LastIndexOf(')');
        if (open < 0 || close <= open) return null;
        // After comm: [0] state, [1] ppid, [2] pgrp, [3] session, [4] tty, [5] tpgid.
        var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 6 || !int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var group)
            || !int.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var foreground)) return null;
        return (text[(open + 1)..close], fields[0][0], group, foreground);
    }

    private static string? ReadProc(int pid, string file)
    {
        try { return File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/{file}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static (uint Input, uint Local)? Termios(int pid)
    {
        var fd = open($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/fd/0", NoCtty | NonBlock | CloseOnExec);
        if (fd < 0) return null;
        try
        {
            var termios = new byte[TermiosBytes];
            return tcgetattr(fd, termios) == 0 ? (BitConverter.ToUInt32(termios, InputFlags), BitConverter.ToUInt32(termios, LocalFlags)) : null;
        }
        finally { _ = close(fd); }
    }

    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int tcgetattr(int fd, byte[] termios);
}
