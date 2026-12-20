using System.Globalization;
using System.Runtime.InteropServices;
using Porta.Pty;
using XTerm;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Who is drawing on a PTY, for the emulator's nested alternate screens
/// (<see cref="XTerm.Terminal.ScreenOwners"/>, third_party/XTerm.NET/Terminal.AltScreenStack.cs): the
/// youngest live process in the terminal's foreground process group, named by pid and start time.
/// </summary>
/// <remarks>
/// <para>
/// The process GROUP alone cannot tell the programs apart: less runs <c>v</c> (vim) through
/// <c>system()</c>, and an agent spawns <c>$EDITOR</c> as a plain child, so both live in the outer
/// program's group. The child that just started is the youngest process of the group, though, and
/// the program that re-enters its own screen (a redraw, a second <c>tput smcup</c> from the same
/// script) is the same youngest process each time — or a dead one, which is not nesting either.
/// </para>
/// <para>
/// Linux only (<c>tcgetpgrp</c> on the master, then <c>/proc</c>). Elsewhere — Windows' ConPTY
/// has no foreground group to ask, macOS no <c>/proc</c> — there is no source, and the emulator
/// keeps xterm's single alternate screen. Asked only at alternate-screen switches, never per
/// chunk; a walk is bounded at <see cref="MaxProcesses"/> processes.
/// </para>
/// </remarks>
internal sealed class PtyScreenOwners : IScreenOwnerSource
{
    /// <summary>Most processes one lookup reads.</summary>
    internal const int MaxProcesses = 4096;

    private readonly Func<int> _foregroundGroup;
    private readonly int _rootPid;

    internal PtyScreenOwners(Func<int> foregroundGroup, int rootPid)
    {
        _foregroundGroup = foregroundGroup;
        _rootPid = rootPid;
    }

    /// <summary>A source for <paramref name="connection"/>, or null where none can be had (see remarks).</summary>
    public static PtyScreenOwners? For(IPtyConnection connection)
    {
        if (!OperatingSystem.IsLinux()) return null;
        if (connection is CommandTerminal terminal)
            return new PtyScreenOwners(terminal.ForegroundGroup, terminal.Pid);
        // A terminal a live upgrade handed over holds the same master: its foreground is asked exactly as before the
        // upgrade. Without this an adopted terminal had none, and its directory fell back to its shell's own — the
        // Claude a shell started in another directory was placed (and restarted) where the shell was.
        if (connection is LiveUpgrade.AdoptedPtyConnection adopted)
        {
            return new PtyScreenOwners(() =>
            {
                var group = -1;
                try { adopted.WithMaster(fd => (group = tcgetpgrp(fd)) > 0); }
                catch (ObjectDisposedException) { }
                return group;
            }, adopted.Pid);
        }
        if (PortaDescriptor.Of(connection) is { } descriptor)
        {
            return new PtyScreenOwners(() =>
            {
                var group = -1;
                try { descriptor.With(fd => (group = tcgetpgrp(fd)) > 0); }
                catch (ObjectDisposedException) { }
                return group;
            }, connection.Pid);
        }
        return null;
    }

    /// <summary>The foreground process group's id, which is its leader's pid (<c>tcgetpgrp</c>), or null.</summary>
    internal int? Leader()
    {
        var group = _foregroundGroup();
        return group > 0 ? group : null;
    }

    public ScreenOwner? Current()
    {
        var group = _foregroundGroup();
        if (group <= 0) return null;

        // The terminal's processes are the root's descendants; walk them, and only if the kernel
        // offers no children lists, every process.
        ScreenOwner? youngest = null;
        void Consider(int pid, Stat stat)
        {
            if (stat.Group == group && stat.State != 'Z' && (youngest is not { } y || stat.Start > y.StartTime))
                youngest = new ScreenOwner(pid, stat.Start);
        }

        var queue = new Queue<int>();
        queue.Enqueue(_rootPid);
        var seen = 0;
        var walked = false;
        while (queue.Count > 0 && seen < MaxProcesses)
        {
            var pid = queue.Dequeue();
            seen++;
            if (ReadStat(pid) is { } stat) Consider(pid, stat);
            if (ChildrenOf(pid) is { } children)
            {
                walked = true;
                foreach (var child in children) queue.Enqueue(child);
            }
        }

        if (!walked && youngest is null)
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories("/proc").Take(MaxProcesses * 4))
                {
                    if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
                    if (ReadStat(pid) is { } stat) Consider(pid, stat);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return youngest;
    }

    public bool IsAlive(ScreenOwner owner) =>
        ReadStat(owner.Pid) is { } stat && stat.Start == owner.StartTime && stat.State != 'Z';

    internal readonly record struct Stat(char State, int Group, long Start);

    /// <summary><c>/proc/&lt;pid&gt;/stat</c>: state (3), pgrp (5) and starttime (22), or null.</summary>
    internal static Stat? ReadStat(int pid)
    {
        if (pid <= 0) return null;
        string text;
        try { text = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return ParseStat(text);
    }

    /// <summary>Parses a stat line; comm may hold spaces and parentheses, so fields count from the LAST ')'.</summary>
    internal static Stat? ParseStat(string text)
    {
        var close = text.LastIndexOf(')');
        if (close < 0) return null;
        var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // After comm: [0] state, [1] ppid, [2] pgrp, ... [19] starttime.
        if (fields.Length < 20 || fields[0].Length != 1) return null;
        if (!int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var group)) return null;
        if (!long.TryParse(fields[19], NumberStyles.Integer, CultureInfo.InvariantCulture, out var start)) return null;
        return new Stat(fields[0][0], group, start);
    }

    /// <summary>Whether <paramref name="pid"/> leads a process group of its own.</summary>
    internal static bool LeadsItsGroup(int pid) => ReadStat(pid) is { } stat && stat.Group == pid;

    /// <summary>The children of <paramref name="pid"/>, oldest first, or null where the kernel offers no list.</summary>
    internal static IEnumerable<int>? ChildrenOf(int pid)
    {
        string text;
        try { text = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/task/{pid.ToString(CultureInfo.InvariantCulture)}/children"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var list = new List<int>();
        foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var child)) list.Add(child);
        return list;
    }

    [DllImport("libc", SetLastError = true)]
    internal static extern int tcgetpgrp(int fd);
}
