namespace BeagleTerm.Utilities;

/// <summary>
/// Runtime settings a remote session daemon (and its <c>--attach</c> relay) is LAUNCHED with, which
/// the daemon then takes back out of its own environment so they do not reach the user's shells.
///
/// <para>
/// <b>The managed debugger transport is off on a remote daemon.</b> Every .NET process on Linux
/// creates <c>clr-debug-pipe-&lt;pid&gt;-&lt;key&gt;-in</c>/<c>-out</c> FIFOs in the temp directory
/// for a debugger to attach through; a clean exit removes them and a kill does not, and remote
/// daemons are killed routinely (replacement on a new build, the orphan kill, the pid-file kill).
/// A test distro carried 3035 runtime leftovers from ~855 killed processes and a plain
/// <c>ls /tmp</c> took 16s. Nobody attaches a managed debugger to a deployed daemon, so the pipes
/// are not created at all (<c>DOTNET_EnableDiagnostics_Debugger=0</c>, .NET 8+).
/// </para>
/// <para>
/// <b>The diagnostics IPC socket is kept, deliberately.</b> <c>dotnet-diagnostic-&lt;pid&gt;-…-socket</c>
/// is what <c>dotnet-dump</c>, <c>dotnet-stack</c>, <c>dotnet-trace</c> and <c>dotnet-counters</c>
/// connect to, and those are the tools for a live daemon that has stopped answering. It is made in
/// the private runtime temp directory (<see cref="RuntimeTempDirectory"/>), where the daemon sweeps
/// its leftovers; PowerShell's <c>CoreFxPipe_PSHost.*</c> pipe is not made at all (its own opt-out,
/// in the daemon's <c>RuntimeTempAdoption</c>).
/// </para>
/// <para>
/// <b>The variable is removed from the daemon's own environment at startup.</b> The runtime has
/// read it by then, and every child the daemon starts — PTY shells, and through them the user's
/// own <c>dotnet run</c> under a debugger — is built from that environment; leaving it in place
/// would silently break debugging of the user's programs in a remote terminal.
/// </para>
/// </summary>
public static class DaemonLaunchEnvironment
{
    /// <summary>The runtime knob for the managed debugger transport (the <c>clr-debug-pipe</c> FIFOs).</summary>
    public const string DebuggerVariable = "DOTNET_EnableDiagnostics_Debugger";

    /// <summary>The assignment the launch prefix carries (an <c>env</c> word).</summary>
    public const string DisableDebugger = DebuggerVariable + "=0";

    /// <summary>
    /// What git sets for its hooks and aliases. A daemon started from one would have every git it runs, and every git in its
    /// terminals, work on that repository, whatever folder it is in.
    /// </summary>
    public static readonly IReadOnlyList<string> GitRepositoryVariables =
        ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_PREFIX", "GIT_NAMESPACE"];

    /// <summary>Takes <see cref="GitRepositoryVariables"/> out of this process's environment; the names that were there.</summary>
    public static IReadOnlyList<string> LeaveGitRepository()
    {
        var found = GitRepositoryVariables.Where(name => Environment.GetEnvironmentVariable(name) is not null).ToArray();
        foreach (var name in found) Environment.SetEnvironmentVariable(name, null);
        return found;
    }

    /// <summary>
    /// Takes the launch-only setting back out of this process's environment, so a child does not
    /// inherit it. Only the value the launch sets is removed: a host that configured the variable
    /// to something else for its own reasons keeps it.
    /// </summary>
    /// <returns>Whether it was removed.</returns>
    public static bool RemoveFromProcess()
    {
        GlobalizationFallback.TakeFromProcess();
        if (!string.Equals(Environment.GetEnvironmentVariable(DebuggerVariable), "0", StringComparison.Ordinal))
            return false;
        Environment.SetEnvironmentVariable(DebuggerVariable, null);
        return true;
    }
}
