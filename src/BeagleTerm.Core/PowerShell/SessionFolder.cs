using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.RegularExpressions;
using PsBash.Core;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Where a session is, as ps-bash sees it: the runspace's own FileSystem location, and nothing another session did.
///
/// <para>
/// ps-bash was written for one session per process and asks the PROCESS where it is: its current folder, and
/// <c>PWD</c> / <c>OLDPWD</c> in its environment. In the daemon many runspaces share one process, so those name the
/// folder of whichever session moved last. Three things put the session's own location in their place:
/// </para>
/// <list type="bullet">
/// <item><see cref="Rebase"/>: a transpiled <c>cd</c> starts from the location.</item>
/// <item><see cref="Follow"/>: every move of the location, by any command or by the window, sets the session's
/// <c>PWD</c> and <c>OLDPWD</c> (<see cref="SessionEnvironment"/>) and what <c>pwd</c> prints.</item>
/// <item><see cref="BeforeCommand"/>: each line starts with the process in the session's folder, for what still
/// goes by the process: a relative redirect, <c>pushd</c>. That holds until another session's line moves the process, so it covers sessions that take turns, not lines that overlap.</item>
/// </list>
/// <para>
/// Bash that ps-bash transpiles itself while a line runs (<c>source</c>, <c>eval</c>, a nested shell) does not pass
/// <see cref="Rebase"/>, so a relative <c>cd</c> in it has the third guard only.
/// </para>
/// </summary>
internal sealed class SessionFolder
{
    private const string CdBase = "$__psbash_cd_base = [PsBash.Cmdlets.BashRuntime]::CdBase($ExecutionContext.SessionState);";
    private const string LocationBase = "$__psbash_cd_base = $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath;";

    private readonly Runspace _runspace;
    private readonly SessionEnvironment? _environment;
    private string? _folder;
    // The session's own previous folder, and where a subshell that has moved since began: OLDPWD is the subshell's then.
    private string? _previous;
    private string? _subshellBegan;

    private SessionFolder(Runspace runspace, SessionEnvironment? environment)
    {
        _runspace = runspace;
        _environment = environment;
    }

    /// <summary>
    /// <paramref name="transpiled"/> with each <c>cd</c> starting from the session's location instead of the helper
    /// that prefers the process's folder. Text without that exact statement is returned as it is.
    /// </summary>
    internal static string Rebase(string transpiled) => transpiled.Replace(CdBase, LocationBase, StringComparison.Ordinal);

    /// <summary>Starts following the location of a local <paramref name="runspace"/>, on which nothing is running.</summary>
    internal static SessionFolder Follow(Runspace runspace, SessionEnvironment? environment)
    {
        var folder = new SessionFolder(runspace, environment);
        // No previous folder yet; the process's OLDPWD is another session's.
        environment?.Remove("OLDPWD");
        folder.ReadLocation();

        var invoke = runspace.SessionStateProxy.InvokeCommand;
        var next = invoke.LocationChangedAction;
        invoke.LocationChangedAction = (sender, e) =>
        {
            if (e.NewPath is { Provider.Name: "FileSystem" } now)
                folder.MovedTo(now.ProviderPath, e.SessionState.PSVariable);
            next?.Invoke(sender, e);
        };
        return folder;
    }

    /// <summary>
    /// Called on the command's own turn, right before <paramref name="command"/> runs. Null, or why it must not run:
    /// what goes by the process's folder would work in whatever folder another session left it in.
    /// </summary>
    internal string? BeforeCommand(string command, bool bashMode)
    {
        // A profile may have replaced the action, so the location is read here too.
        ReadLocation();
        if (_subshellBegan is not null) EndSubshell();
        if (_folder is null) return null; // never had a FileSystem location: nothing to be wrong about
        try
        {
            // Every line, not only the transpiled ones: a function or alias defined earlier may redirect.
            Environment.CurrentDirectory = _folder;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or System.Security.SecurityException)
        {
            // PowerShell itself works in a folder that is gone, and a plain cd is the way out of one.
            var needsIt = PowerShellHost.IsGenuineBashTranspilation(command) || (bashMode && !PlainCd.IsMatch(command));
            if (!needsIt) return null;
            var reason = Directory.Exists(_folder) ? ex.Message.TrimEnd('.') : "this session's folder no longer exists";
            return reason + "; to leave it, run a plain cd on a line of its own, such as: cd ~";
        }
    }

    private static readonly Regex PlainCd = new(@"^\s*(?:cd|chdir|sl|Set-Location|z|zi)(?:\s[^;|&\r\n]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private void ReadLocation()
    {
        var state = _runspace.SessionStateProxy;
        if (state.Path.CurrentFileSystemLocation?.ProviderPath is { Length: > 0 } now)
            MovedTo(now, state.PSVariable);
    }

    private void MovedTo(string folder, PSVariableIntrinsics variables)
    {
        // What ps-bash's `pwd` prints: it is ps-bash's own variable, which only its own cd kept up to date.
        variables.Set("global:__PsBashCwd", folder);
        _environment?.Set("PWD", Shell(folder));

        if (string.Equals(folder, _folder, StringComparison.Ordinal)) return;
        var left = _folder;
        _folder = folder;
        if (left is null) return;

        if (variables.GetValue(PsBashSubshellDepth) is not (int and > 0))
        {
            _previous = left;
            _environment?.Set("OLDPWD", Shell(left));
            return;
        }
        // In a subshell. Its end puts the location back, and in bash its OLDPWD ends with it. ps-bash's cd writes OLDPWD
        // before it moves, so a move back to the start that did not is the end.
        if (string.Equals(folder, _subshellBegan, StringComparison.Ordinal) && _environment?.Get("OLDPWD") != Shell(left))
        {
            EndSubshell();
            return;
        }
        _subshellBegan ??= left;
        _environment?.Set("OLDPWD", Shell(left));
    }

    private void EndSubshell()
    {
        _subshellBegan = null;
        _environment?.Set("OLDPWD", Shell(_previous));
    }

    /// <summary>ps-bash's <c>$BASH_SUBSHELL</c> (<c>BashRuntime.SubshellDepthVariable</c>), set in a subshell's scope.</summary>
    private const string PsBashSubshellDepth = "__psbash_subshell";

    private static string? Shell(string? path) => path is null ? null : BashPath.ToShell(path);
}
