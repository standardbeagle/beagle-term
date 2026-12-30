using BeagleTerm.Store;

namespace BeagleTerm.Layout;

/// <summary>
/// The one rule for "which row is this desktop's CLI" (docs/features/cli.md, Decision 7). Every desktop has
/// exactly one console, the CLI; the daemon that owns the desktop decides which, and the window renders the
/// answer (<see cref="ProcessSnapshot.Role"/>). Nothing here deletes or stops anything.
///
/// <list type="number">
/// <item><description>A console is a <c>powershell</c> row that is not a machine shell of another console.</description></item>
/// <item><description>One row marked <c>is_cli</c> is the CLI. If several are (a cross-host move from an older
/// build), the one earliest in the desktop's process order keeps the mark.</description></item>
/// <item><description>No row marked: the first console in process order (the leftmost tab) becomes the CLI. That is
/// the once-per-desktop migration: once a row is marked, this never picks again.</description></item>
/// <item><description>Every other console is carried into the CLI as a machine shell, with its session and
/// everything in it (<c>LayoutService.CarryShellsLocked</c>): a desktop never has a second command window.</description></item>
/// <item><description>No console at all: the desktop <see cref="Assignment.NeedsCli"/>, and restore makes a fresh
/// CLI on this computer's default shell. Nothing else on the desktop changes.</description></item>
/// </list>
/// </summary>
public static class CliRoles
{
    public const string Cli = "cli";
    public const string MachineShell = "machine-shell";
    public const string ConsoleType = "powershell";

    /// <summary>A row that can be a console: a shell, not another console's machine shell.</summary>
    public static bool IsConsole(DesktopProcess p) => p.Type == ConsoleType && string.IsNullOrEmpty(p.ConsoleOf);

    /// <param name="CliId">The CLI, or null when the desktop has no console.</param>
    /// <param name="Mark">Rows whose stored <c>is_cli</c> must change for the store to agree (id → new value).</param>
    public sealed record Assignment(string? CliId, IReadOnlyDictionary<string, bool> Mark)
    {
        public bool NeedsCli => CliId is null;
    }

    /// <summary>Decides the CLI of one desktop's rows, given in stored process order.</summary>
    public static Assignment Assign(IReadOnlyList<DesktopProcess> processes)
    {
        var consoles = processes.Where(IsConsole).ToList();
        var marked = consoles.Where(p => p.IsCli).ToList();
        var mark = new Dictionary<string, bool>(StringComparer.Ordinal);
        // A mark on a row that is not a console (a machine shell, a terminal) is not a CLI; clear it.
        foreach (var stray in processes.Where(p => p.IsCli && !IsConsole(p))) mark[stray.Id] = false;

        string? cli;
        if (marked.Count > 0)
        {
            cli = marked[0].Id;
            foreach (var extra in marked.Skip(1)) mark[extra.Id] = false;
        }
        else if (consoles.Count > 0)
        {
            cli = consoles[0].Id;
            mark[cli] = true;
        }
        else cli = null;
        return new Assignment(cli, mark);
    }

    /// <summary>The role of <paramref name="p"/> on a desktop whose CLI is <paramref name="cliId"/>.</summary>
    public static string? RoleOf(DesktopProcess p, string? cliId) =>
        !string.IsNullOrEmpty(p.ConsoleOf) ? MachineShell
        : p.Id == cliId ? Cli
        : null;

    /// <summary>
    /// The machine a shell's row is on, keyed as a window keys a process that has not connected (<c>connectionKeyFromUri</c>
    /// in <c>utils/connection.ts</c>); a URI the window cannot key is its own key.
    /// </summary>
    public static string HostKeyOf(DesktopProcess p)
    {
        var uri = DesktopHomeHost.KeyOf(p) ?? DesktopHomeHost.Local;
        if (uri.Equals("wsl://", StringComparison.OrdinalIgnoreCase)) return "default";
        foreach (var scheme in new[] { "wsl://", "workspace://", "ssh://" })
            if (uri.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) && uri.Length > scheme.Length) return uri[scheme.Length..];
        return uri;
    }
}
