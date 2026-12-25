using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;
using PsBash.Core;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Where a session is, as ps-bash sees it: the runspace's own FileSystem location, and nothing another session did.
///
/// <para>
/// In the daemon many runspaces share one process, so the process's current folder, and <c>PWD</c> / <c>OLDPWD</c> in
/// its environment, name the folder of whichever session moved last. ps-bash went by those until 0.15.14, which asks the
/// session for redirects, <c>pushd</c> and <c>cd</c>. Three things put the session's own location in their place:
/// </para>
/// <list type="bullet">
/// <item><see cref="Rebase"/>: a transpiled <c>cd</c> starts from the location.</item>
/// <item><see cref="Follow"/>: every move of the location, by any command or by the window, sets the session's
/// <c>PWD</c> and <c>OLDPWD</c> (<see cref="SessionEnvironment"/>) and what <c>pwd</c> prints.</item>
/// <item><see cref="BeginCommand"/> and <see cref="EndCommand"/>: while a line runs, the process is in the session's
/// folder (<see cref="ProcessFolder"/>), for what goes by the process: .NET code called with a relative name. Another
/// session's line takes the process with it until it ends, so of two lines that overlap one can be wrong there.</item>
/// </list>
/// <para>
/// Bash that ps-bash transpiles itself while a line runs (<c>source</c>, <c>eval</c>, a nested shell) does not pass
/// <see cref="Rebase"/>: a relative <c>cd</c> in it starts where ps-bash says, which is the session's folder.
/// </para>
/// </summary>
internal sealed class SessionFolder
{
    private const string CdBase = "$__psbash_cd_base = [PsBash.Cmdlets.BashRuntime]::CdBase($ExecutionContext.SessionState);";
    private const string LocationBase = "$__psbash_cd_base = $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath;";

    private readonly Runspace _runspace;
    private readonly SessionEnvironment? _environment;
    private string? _folder;
    // OLDPWD as last set here, and the subshells that have moved, the innermost last: OLDPWD is that one's then.
    private string? _oldPwd;
    private readonly Stack<Subshell> _subshells = new();
    // The running line's claim on the process's folder, and those of ps-bash background jobs that outlive their line.
    private volatile ProcessFolder.Stay? _line;
    private readonly ConcurrentDictionary<System.Management.Automation.PowerShell, ProcessFolder.Stay> _jobs = new();
    private volatile bool _released;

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
        folder.KeepForNewJobs(folder._folder, null); // those the startup file began
        return folder;
    }

    /// <summary>
    /// Called on the command's own turn, right before <paramref name="command"/> runs; <see cref="EndCommand"/> follows
    /// however it ends. Null, or why it must not run: what goes by the process's folder would work in another one.
    /// </summary>
    internal string? BeginCommand(string command, bool bashMode)
    {
        // A profile may have replaced the action, so the location is read here too.
        ReadLocation();
        // Subshells end with their line; one that came back by itself left its OLDPWD.
        if (_subshells.Count > 0) SetOldPwd(_subshells.Last().OldPwd);
        _subshells.Clear();
        _oldPwd = OldPwd; // `cd .` and an assignment set it without a move
        _line = ProcessFolder.Begin();
        if (_folder is null) return null; // never had a FileSystem location: nothing to be wrong about
        try
        {
            // Every line, not only the transpiled ones: a function or alias defined earlier may redirect.
            _line.MoveTo(_folder, OldPwd);
            return null;
        }
        catch (Exception ex) when (ProcessFolder.Refused(ex))
        {
            // PowerShell itself works in a folder that is gone, and a plain cd is the way out of one.
            var needsIt = PowerShellHost.IsGenuineBashTranspilation(command) || (bashMode && !PlainCd.IsMatch(command));
            if (!needsIt) return null;
            var reason = Directory.Exists(_folder) ? ex.Message.TrimEnd('.') : "this session's folder no longer exists";
            return reason + "; to leave it, run a plain cd on a line of its own, such as: cd ~";
        }
    }

    /// <summary>
    /// The command ended, however it did: the process leaves the session's folder. A background job the line started
    /// (<c>(sleep 2; echo x &gt; out.txt) &amp;</c>) runs in this process, and .NET code it calls goes by the process's folder
    /// too, so the folder the line ended in is kept for it until it ends.
    /// </summary>
    internal void EndCommand()
    {
        if (_line is not { } line) return;
        try { KeepForNewJobs(line.Folder, line.Previous); }
        finally
        {
            _line = null;
            line.Dispose();
        }
    }

    private void KeepForNewJobs(string? folder, string? previous)
    {
        if (folder is null) return;
        try
        {
            foreach (var job in RunningJobs())
                if (!_jobs.ContainsKey(job)) KeepFor(job, folder, previous);
        }
        catch (Exception ex) when (ex is InvalidOperationException or RuntimeException)
        {
            // The runspace cannot be read (it is closing). The line's own ending is what the caller has to hear.
            PowerShellHost.StageLogger?.Invoke($"background jobs not read: {ex.GetType().Name}");
        }
    }

    /// <summary>The session is over, or given up with a command that will not stop: nothing of it holds a folder.</summary>
    internal void Release()
    {
        _released = true; // first: KeepFor registers and then looks at it, so one of the two ends every stay
        _line?.Dispose();
        foreach (var job in _jobs.Keys)
            if (_jobs.TryRemove(job, out var stay)) stay.Dispose();
    }

    private void KeepFor(System.Management.Automation.PowerShell job, string folder, string? previous)
    {
        var stay = ProcessFolder.Begin();
        try { stay.MoveTo(folder, previous); }
        catch (Exception ex) when (ProcessFolder.Refused(ex)) { stay.Dispose(); return; }
        _jobs[job] = stay;

        var watch = new EventSubscriptionTracker();
        EventHandler<PSInvocationStateChangedEventArgs> onState = (_, e) => EndIfOver(e.InvocationStateInfo.State);
        watch.Track(() => job.InvocationStateChanged += onState, () => job.InvocationStateChanged -= onState);
        if (_released) stay.Dispose();
        // One that ended before the handler was attached raised nothing to it.
        EndIfOver(job.InvocationStateInfo.State);

        void EndIfOver(PSInvocationState state)
        {
            if (IsRunning(state)) return;
            _jobs.TryRemove(job, out _);
            stay.Dispose();
            watch.Dispose();
        }
    }

    private static bool IsRunning(PSInvocationState state) =>
        state is PSInvocationState.NotStarted or PSInvocationState.Running or PSInvocationState.Stopping;

    /// <summary>ps-bash's unfinished in-process jobs (its <c>BashBgJobTable</c>, one per runspace).</summary>
    private List<System.Management.Automation.PowerShell> RunningJobs()
    {
        var running = new List<System.Management.Automation.PowerShell>();
        if (_runspace.SessionStateProxy.GetVariable("__psbashBgJobTable") is not { } table) return running;
        if (Plain(PSObject.AsPSObject(table).Properties["Jobs"]?.Value) is not System.Collections.IEnumerable jobs) return running;
        foreach (var record in jobs)
            if (record is not null && Plain(PSObject.AsPSObject(record).Properties["PowerShell"]?.Value)
                    is System.Management.Automation.PowerShell job && IsRunning(job.InvocationStateInfo.State))
                running.Add(job);
        return running;
    }

    private static object? Plain(object? value) => value is PSObject wrapped ? wrapped.BaseObject : value;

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
        Record(folder, variables);
        // While a line runs, the process follows: out of a folder a later part of the line removes, too.
        try { _line?.MoveTo(folder, OldPwd); }
        catch (Exception ex) when (ProcessFolder.Refused(ex)) { /* PowerShell is there; ps-bash's cd reports its own */ }
    }

    private string? OldPwd => _environment?.Get("OLDPWD");

    private void Record(string folder, PSVariableIntrinsics variables)
    {
        // What ps-bash's `pwd` prints: it is ps-bash's own variable, which only its own cd kept up to date.
        variables.Set("global:__PsBashCwd", folder);
        _environment?.Set("PWD", Shell(folder));

        if (string.Equals(folder, _folder, StringComparison.Ordinal))
        {
            _oldPwd = OldPwd; // `cd .`: ps-bash has set it to this folder
            return;
        }
        var left = _folder;
        _folder = folder;
        if (left is null) return;

        var depth = variables.GetValue(PsBashSubshellDepth) is int d ? d : 0;
        // A deeper subshell that has ended where it began left no move to end it with.
        while (_subshells.TryPeek(out var deeper) && deeper.Depth > depth) _subshells.Pop();
        if (_subshells.TryPeek(out var here) && here.Depth == depth)
        {
            // A subshell's end puts the location back, and in bash its OLDPWD ends with it. ps-bash's cd writes OLDPWD
            // before it moves, so a move back to the start that did not is the end.
            if (string.Equals(folder, here.Began, StringComparison.Ordinal) && _environment?.Get("OLDPWD") != Shell(left))
            {
                _subshells.Pop();
                SetOldPwd(here.OldPwd);
                return;
            }
        }
        else if (depth > 0) _subshells.Push(new(depth, left, _oldPwd));
        SetOldPwd(Shell(left));
    }

    private void SetOldPwd(string? value)
    {
        _oldPwd = value;
        _environment?.Set("OLDPWD", value);
    }

    /// <summary>A subshell that has moved: where it began, and the OLDPWD that is back when it ends.</summary>
    private readonly record struct Subshell(int Depth, string Began, string? OldPwd);

    /// <summary>ps-bash's <c>$BASH_SUBSHELL</c> (<c>BashRuntime.SubshellDepthVariable</c>), set in a subshell's scope.</summary>
    private const string PsBashSubshellDepth = "__psbash_subshell";

    private static string? Shell(string? path) => path is null ? null : BashPath.ToShell(path);
}
