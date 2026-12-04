using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using BeagleTerm.Utilities;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's choice of <see cref="IEnvironmentRefresh"/> (see there for why), and on Windows the
/// registry watch that keeps it current.
/// <para>
/// The Machine and User <c>Environment</c> keys are watched (<c>RegNotifyChangeKeyValue</c>) rather
/// than the <c>WM_SETTINGCHANGE</c> broadcast Explorer and Windows Terminal listen for. A broadcast
/// reaches top-level windows only — a message-only (<c>HWND_MESSAGE</c>) window never receives one,
/// so the daemon would have to create a hidden top-level window and pump it on a thread of its own
/// for this alone — and an installer that writes the key without broadcasting (or a user editing it
/// with <c>reg add</c>) would be missed. The watch is one parked thread and two event handles; a
/// change costs one read of both keys, off every spawn path. A spawn only reads the cached snapshot.
/// </para>
/// <para>
/// Nothing here writes the process environment: the refresh is laid over it for each new child
/// (<c>PtyEnvironment.Build</c>, <c>SessionEnvironment</c>). An earlier version rewrote the
/// process PATH on every change, which moved it under every running session and raced every spawn.
/// </para>
/// </summary>
internal static class WindowsEnvironmentRefresh
{
    private const string UserKey = "Environment";
    private const string MachineKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    /// <summary>Changes land in bursts (an installer writes several values): one re-read after they settle.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// The refresh for this platform, installed as <see cref="EnvironmentRefresh.Current"/>, and on
    /// Windows watched for the daemon's life. Elsewhere it is <see cref="EnvironmentRefresh.None"/>.
    /// Once per process.
    /// </summary>
    public static void Start(Action<string> log)
    {
        if (!OperatingSystem.IsWindows() || EnvironmentRefresh.Current != EnvironmentRefresh.None) return;
        RegistryEnvironmentRefresh refresh;
        try
        {
            refresh = new RegistryEnvironmentRefresh(new WindowsRegistryEnvironmentSource(), Environment.GetEnvironmentVariable);
        }
        catch (Exception ex)
        {
            log($"environment refresh unavailable: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        EnvironmentRefresh.Install(refresh);
        Report(refresh, log);
        var thread = new Thread(() => Watch(refresh, log)) { IsBackground = true, Name = "env-refresh" };
        thread.Start();
    }

    private static void Report(RegistryEnvironmentRefresh refresh, Action<string> log)
    {
        var changes = refresh.Changes();
        if (changes.Count == 0) return;
        log("new terminals get the registry's environment over the daemon's: "
            + string.Join(", ", changes.Select(c => c.Value is null ? $"-{c.Key}" : c.Key)));
    }

    [SupportedOSPlatform("windows")]
    private static void Watch(RegistryEnvironmentRefresh refresh, Action<string> log)
    {
        try
        {
            using var user = Registry.CurrentUser.OpenSubKey(UserKey);
            using var machine = Registry.LocalMachine.OpenSubKey(MachineKey);
            using var userChanged = new AutoResetEvent(false);
            using var machineChanged = new AutoResetEvent(false);
            var keys = new (RegistryKey? Key, AutoResetEvent Signal)[] { (user, userChanged), (machine, machineChanged) }
                .Where(k => k.Key is not null).ToArray();
            if (keys.Length == 0) { log("environment refresh: no Environment key to watch"); return; }

            foreach (var (key, signal) in keys) Arm(key!, signal);
            var handles = keys.Select(k => (WaitHandle)k.Signal).ToArray();
            while (true)
            {
                var fired = WaitHandle.WaitAny(handles);
                // A notification is one-shot: re-arm BEFORE reading, so a write during the read is not lost.
                Arm(keys[fired].Key!, keys[fired].Signal);
                Thread.Sleep(Settle);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (refresh.Refresh())
                {
                    log($"registry environment changed (re-read in {sw.Elapsed.TotalMilliseconds:F2} ms)");
                    Report(refresh, log);
                }
            }
        }
        catch (Exception ex)
        {
            log($"environment refresh watch ended: {ex.GetType().Name}: {ex.Message}");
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

    /// <summary>
    /// The two keys, unexpanded (<c>DoNotExpandEnvironmentNames</c>), each value with its kind, so the
    /// merge expands a <c>REG_EXPAND_SZ</c> the way logon does and leaves a <c>REG_SZ</c> as written.
    /// </summary>
    internal sealed class WindowsRegistryEnvironmentSource : IRegistryEnvironmentSource
    {
        public RegistryEnvironmentSnapshot? Read()
        {
            if (!OperatingSystem.IsWindows()) return null;
            var machine = ReadKey(Registry.LocalMachine, MachineKey);
            var user = ReadKey(Registry.CurrentUser, UserKey);
            return machine is null && user is null ? null : new RegistryEnvironmentSnapshot(machine, user);
        }

        [SupportedOSPlatform("windows")]
        private static Dictionary<string, RegistryEnvironmentValue>? ReadKey(RegistryKey hive, string path)
        {
            try
            {
                using var key = hive.OpenSubKey(path);
                if (key is null) return null;
                var values = new Dictionary<string, RegistryEnvironmentValue>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in key.GetValueNames())
                {
                    if (name.Length == 0) continue;
                    var kind = key.GetValueKind(name);
                    if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)) continue;
                    if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value)
                        values[name] = new RegistryEnvironmentValue(value, kind == RegistryValueKind.ExpandString);
                }
                return values;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // A restricted token cannot read the Machine scope: the other scope still counts.
                return null;
            }
        }
    }
}
