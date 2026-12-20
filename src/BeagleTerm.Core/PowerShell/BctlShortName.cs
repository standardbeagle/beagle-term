using System.Management.Automation.Runspaces;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell;

/// <summary>
/// <c>bc</c> as a short name for <c>bctl</c> in an interactive BeagleTerm session — only where the host has
/// no <c>bc</c> of its own. Linux hosts ship the POSIX calculator as <c>/usr/bin/bc</c>, and there <c>bc</c>
/// stays the calculator; on Windows, and on a host without one, <c>bc</c> runs bctl.
/// <para>
/// Interactive only, and never seen by a script: it is defined with the user's profile (the rc and the
/// shell's aliases), never for a host built without one, and it is a <c>Private</c> alias in the global
/// scope, so a command line typed at the prompt (which runs in that scope) sees it while a script or
/// function (a child scope) does not, and a program the session starts never inherits an alias at all.
/// </para>
/// </summary>
internal static class BctlShortName
{
    public const string Name = "bc";

    /// <summary>
    /// What <c>bc</c> should run, or null to leave it alone: when the name is already a command of this
    /// session (<paramref name="nameTaken"/>: the user's alias or function, or one the transpiler runs
    /// itself) or a program on the session's search path. bctl by full path when it ships in
    /// <paramref name="toolDirectory"/>, else by name.
    /// </summary>
    internal static string? TargetFor(Func<string, string?> resolveExecutable, bool nameTaken, string? toolDirectory)
    {
        if (nameTaken || resolveExecutable(Name) is not null) return null;
        if (!string.IsNullOrEmpty(toolDirectory))
        {
            var beside = Path.Combine(toolDirectory, CliTool.FileName);
            if (File.Exists(beside)) return beside;
        }
        return CliTool.Name;
    }

    /// <summary>A program named <paramref name="name"/> on <paramref name="searchPath"/> (with PATHEXT on Windows), or null.</summary>
    internal static string? FindOnPath(string name, string? searchPath, string? pathExt, bool isWindows)
    {
        if (string.IsNullOrEmpty(searchPath)) return null;
        var extensions = isWindows
            ? (string.IsNullOrEmpty(pathExt) ? ".COM;.EXE;.BAT;.CMD" : pathExt).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [""];
        foreach (var dir in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in extensions)
            {
                try
                {
                    var candidate = Path.Combine(dir, name + ext);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    /// <summary>Whether <c>bc</c> is already an alias or function in <paramref name="runspace"/> (the user's own, from the rc).</summary>
    internal static bool DefinedIn(Runspace runspace)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        // The drives, not Get-Command: an unknown name sends Get-Command through module auto-discovery.
        ps.AddScript("(Test-Path -LiteralPath 'Alias:" + Name + "') -or (Test-Path -LiteralPath 'Function:" + Name + "')");
        return ps.Invoke().FirstOrDefault()?.BaseObject is true;
    }

    /// <summary>Defines <c>bc</c> for <paramref name="target"/> in <paramref name="runspace"/>: global, private, one-line description.</summary>
    internal static void Define(Runspace runspace, string target)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        ps.AddCommand("Set-Alias")
            .AddParameter("Name", Name)
            .AddParameter("Value", target)
            .AddParameter("Scope", "Global")
            .AddParameter("Option", "Private")
            .AddParameter("Description", "BeagleTerm: bctl, on a host with no bc of its own");
        ps.Invoke();
    }
}
