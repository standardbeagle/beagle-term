using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Keeps the daemon's PATH current with the user's on Windows. A process's environment is fixed when it starts, and
/// this daemon is long-lived by design (it outlives the GUI), so a tool installed after it started - its directory
/// added to the User PATH - was missing for every terminal and every command it ran: <c>agnt run claude</c> found
/// <c>agnt</c> (spawn resolution reads the live PATH) but the PowerShell agnt started could not find <c>claude</c>.
/// <para>
/// The Machine and User <c>Environment</c> keys are watched (<c>RegNotifyChangeKeyValue</c>) rather than the
/// <c>WM_SETTINGCHANGE</c> broadcast Explorer and Windows Terminal listen for: a broadcast reaches only top-level windows,
/// which a headless daemon would have to create and pump for this alone, and an installer that writes the key without
/// broadcasting is caught too. On a change PATH is rebuilt as Explorer builds it - Machine, then User, expanded - and the
/// entries the daemon has beyond those (its own tool directory, a parent's additions) are kept after them
/// (<see cref="RebuildPath"/>). The runspaces read the process environment for every variable a session did not set
/// (<c>SessionEnvironment.Get</c>), so a session sees the new PATH at its next command and every child gets it.
/// </para>
/// <para>Unix needs none of this: the user's shell PATH is merged in once at startup (<c>UserShellEnvironment</c>).</para>
/// </summary>
internal static class WindowsEnvironmentRefresh
{
    private const string UserKey = "Environment";
    private const string MachineKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    /// <summary>Changes land in bursts (an installer writes several values): one rebuild after they settle.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private static int s_started;

    /// <summary>Brings PATH current now and keeps it so for the daemon's life. Windows only; once per process.</summary>
    public static void Start(Action<string> log)
    {
        if (!OperatingSystem.IsWindows() || Interlocked.Exchange(ref s_started, 1) != 0) return;
        Apply(log);
        var thread = new Thread(() => Watch(log)) { IsBackground = true, Name = "env-refresh" };
        thread.Start();
    }

    /// <summary>
    /// Machine PATH, then User PATH, each entry expanded (<c>%USERPROFILE%\…</c> is stored as written), then every entry
    /// of <paramref name="current"/> neither lists, in its order. Duplicates go, compared case-insensitively and without a
    /// trailing separator. An entry the user REMOVED from the registry stays until the daemon restarts: it cannot be told
    /// from an entry the daemon was given, and removing one of those would break a running setup.
    /// </summary>
    internal static string RebuildPath(string? machine, string? user, string? current, Func<string, string> expand)
    {
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, bool expandEntries)
        {
            foreach (var raw in (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = (expandEntries ? expand(raw.Trim()) : raw.Trim());
                if (entry.Length == 0 || !seen.Add(entry.TrimEnd('\\', '/'))) continue;
                entries.Add(entry);
            }
        }
        Add(machine, true);
        Add(user, true);
        Add(current, false);
        return string.Join(';', entries);
    }

    [SupportedOSPlatform("windows")]
    private static void Apply(Action<string> log)
    {
        try
        {
            var current = Environment.GetEnvironmentVariable("PATH");
            var rebuilt = RebuildPath(
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                current, Environment.ExpandEnvironmentVariables);
            if (string.Equals(rebuilt, current, StringComparison.Ordinal)) return;
            var before = new HashSet<string>((current ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries),
                StringComparer.OrdinalIgnoreCase);
            var added = rebuilt.Split(';').Where(e => !before.Contains(e)).ToArray();
            Environment.SetEnvironmentVariable("PATH", rebuilt);
            log(added.Length > 0
                ? $"PATH refreshed from the registry; added: {string.Join("; ", added)}"
                : "PATH refreshed from the registry (reordered)");
        }
        catch (Exception ex)
        {
            // A restricted token cannot read the Machine scope: the inherited PATH stays, as before.
            log($"PATH refresh failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Watch(Action<string> log)
    {
        try
        {
            using var user = Registry.CurrentUser.OpenSubKey(UserKey);
            using var machine = Registry.LocalMachine.OpenSubKey(MachineKey);
            using var userChanged = new AutoResetEvent(false);
            using var machineChanged = new AutoResetEvent(false);
            var keys = new (RegistryKey? Key, AutoResetEvent Signal)[] { (user, userChanged), (machine, machineChanged) }
                .Where(k => k.Key is not null).ToArray();
            if (keys.Length == 0) { log("PATH refresh: no Environment key to watch"); return; }

            foreach (var (key, signal) in keys) Arm(key!, signal);
            var handles = keys.Select(k => (WaitHandle)k.Signal).ToArray();
            while (true)
            {
                var fired = WaitHandle.WaitAny(handles);
                // A notification is one-shot: re-arm BEFORE reading, so a write during the read is not lost.
                Arm(keys[fired].Key!, keys[fired].Signal);
                Thread.Sleep(Settle);
                Apply(log);
            }
        }
        catch (Exception ex)
        {
            log($"PATH refresh watch ended: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Arm(RegistryKey key, AutoResetEvent signal)
    {
        var status = RegNotifyChangeKeyValue(key.Handle, false, RegNotifyChangeLastSet,
            signal.SafeWaitHandle, true);
        if (status != 0) throw new IOException($"RegNotifyChangeKeyValue failed: {status}");
    }

    private const uint RegNotifyChangeLastSet = 0x00000004;

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, bool bWatchSubtree,
        uint dwNotifyFilter, SafeWaitHandle hEvent, bool fAsynchronous);
}
