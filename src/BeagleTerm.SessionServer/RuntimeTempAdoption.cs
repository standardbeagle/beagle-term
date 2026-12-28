using System.Management.Automation.Remoting;
using System.Runtime.CompilerServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// At startup of a daemon or a runspace host: takes the user's <c>TMPDIR</c> back from the launch, settles the
/// private runtime temp directory (<see cref="RuntimeTempDirectory"/>), and keeps PowerShell from creating its
/// host pipe.
///
/// <para><b>The PowerShell host pipe is off.</b> The SDK makes <c>$TMPDIR/CoreFxPipe_PSHost.&lt;hex&gt;.&lt;pid&gt;.DefaultAppDomain.&lt;name&gt;</c>
/// in a static constructor. That is a socket in the shared temp directory, under a name too long for any private
/// directory's socket path, and a kill leaves it behind. Nothing here uses <c>Enter-PSHostProcess</c>, so the
/// constructor runs here with PowerShell's own switch, <see cref="PowerShellOptOutVariable"/>, and the switch is
/// taken back afterwards so the user's own <c>pwsh</c> keeps its pipe. <c>BEAGLE_PSHOST_PIPE=on</c> restores
/// the pipe. It is then made in <c>$TMPDIR</c> and never swept.</para>
/// </summary>
internal static class RuntimeTempAdoption
{
    internal const string PowerShellOptOutVariable = "POWERSHELL_DIAGNOSTICS_OPTOUT";
    internal const string PowerShellHostPipeVariable = "BEAGLE_PSHOST_PIPE";

    /// <summary>The private runtime temp directory, or null when there is none (<see cref="WhyNone"/>).</summary>
    internal static string? Directory { get; private set; }

    /// <summary>Why there is no <see cref="Directory"/>, for the log.</summary>
    internal static string? WhyNone { get; private set; } = "not settled yet";

    /// <summary>Call once, before anything can start a child or open a runspace.</summary>
    internal static void AtStartup(PathSettings settings)
    {
        var launched = RuntimeTempDirectory.TakeUserTempBack();
        // Here, because every mode that starts terminals or git passes by.
        if (DaemonLaunchEnvironment.LeaveGitRepository() is { Count: > 0 } left)
            ServerLog.Log($"started from a git hook or alias; no longer in the environment: {string.Join(", ", left)}");
        var (dir, why) = Settle(settings, RuntimeTempDirectory.Ensure);
        Directory = dir;
        WhyNone = why;
        var pipeOff = TurnOffPowerShellHostPipe();
        ServerLog.Log($"runtime temp: {(dir is not null ? dir : "none (" + why + ")")}" +
                      $"{(launched is null ? "; this launch did not point TMPDIR there" : launched != dir ? "; this launch pointed TMPDIR at " + launched : "")}" +
                      $"; PowerShell host pipe {(pipeOff ? "off" : "on (" + PowerShellHostPipeVariable + "=on)")}", "tmp-sweep");
    }

    /// <summary>
    /// The directory this process sweeps, from the path rule alone (<see cref="RuntimeTempDirectory.For"/>). A
    /// launch's <c>TMPDIR</c> never chooses it: what a sweep deletes in is decided here, never by the environment.
    /// </summary>
    internal static (string? Directory, string? WhyNone) Settle(PathSettings settings, Func<string, bool> ensure)
    {
        if (OperatingSystem.IsWindows()) return (null, "Windows has no runtime temp endpoints to collect");
        if (RuntimeTempDirectory.For(settings) is not { } dir)
            return (null, $"no socket directory leaves room for a {RuntimeTempDirectory.MaxEndpointNameBytes}-byte endpoint name");
        return ensure(dir) ? (dir, null) : (null, $"{dir} is a link or another user's");
    }

    /// <summary>Runs PowerShell's pipe-server static constructor with its opt-out set. False when the user kept the pipe.</summary>
    internal static bool TurnOffPowerShellHostPipe()
    {
        if (string.Equals(Environment.GetEnvironmentVariable(PowerShellHostPipeVariable)?.Trim(), "on", StringComparison.OrdinalIgnoreCase))
            return false;
        var had = Environment.GetEnvironmentVariable(PowerShellOptOutVariable);
        Environment.SetEnvironmentVariable(PowerShellOptOutVariable, "true");
        try { RuntimeHelpers.RunClassConstructor(typeof(RemoteSessionNamedPipeServer).TypeHandle); }
        finally { Environment.SetEnvironmentVariable(PowerShellOptOutVariable, had); }
        return true;
    }
}
