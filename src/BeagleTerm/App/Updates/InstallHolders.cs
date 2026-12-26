using System.Diagnostics;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Updates;

/// <summary>
/// Whether the local session server runs from the install directory. Windows refuses to replace a directory while a process
/// has a file in it mapped. An installed server runs from its own copy (<see cref="ServerImage"/>) and holds nothing; one runs
/// from the install when the copy could not be made, when copies are switched off, or when a build from before them started it.
/// </summary>
internal static class InstallHolders
{
    /// <summary>Asks about every server this instance's window can reach. No server holds nothing.</summary>
    internal static bool LocalServerHolds(string installDir, Action<string> log)
    {
        try
        {
            return LocalServerDiscovery.FindAll(log: log)
                .SelectMany(d => d.Unreachable is { } other ? new[] { d.Endpoint.Pid, other.Pid } : [d.Endpoint.Pid])
                .Any(pid => Holds(pid, installDir, ModulesOf, log));
        }
        catch (Exception ex)
        {
            log($"could not find out whether a session server runs from {installDir}: {ex.Message}");
            return true;
        }
    }

    /// <summary>
    /// Whether <paramref name="pid"/> has a file under <paramref name="installDir"/> loaded. A process that cannot be asked is
    /// taken to hold it: the user is asked, and it is stopped. The updater does not end one started through dotnet (its program is outside
    /// the install), so a wrong no would leave the old version in place.
    /// </summary>
    internal static bool Holds(int pid, string installDir, Func<int, IReadOnlyList<string>?> modulesOf, Action<string> log)
    {
        try
        {
            return modulesOf(pid) is { } modules && modules.Any(m => UninstallCleanup.IsUnder(m, installDir));
        }
        catch (Exception ex)
        {
            log($"could not see what session server pid {pid} runs from: {ex.Message}");
            return true;
        }
    }

    /// <summary>The files a process has loaded, or null when it is gone.</summary>
    internal static IReadOnlyList<string>? ModulesOf(int pid)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
        using (process)
            return [.. process.Modules.Cast<ProcessModule>().Select(m => m.FileName)];
    }
}
