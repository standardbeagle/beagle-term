using System.Runtime.InteropServices;
using BeagleTerm.App;

namespace BeagleTerm.Motion;

/// <summary>
/// Windows' effective power mode (<c>PowerRegisterForEffectivePowerModeNotifications</c>, Windows 10 1809+): the one
/// signal that says Energy Saver / Battery Saver on a desktop as well as a laptop. Registered once, on first read, for
/// the life of the process; the callback fires once at registration with the current mode, then on every change.
/// Null until it has said, on an older Windows, and on every other platform.
/// </summary>
internal static class WindowsPowerMode
{
    private const uint EffectivePowerModeV2 = 2;
    private const int BatterySaverMode = 0; // EffectivePowerModeBatterySaver

    private delegate void Callback(int mode, IntPtr context);

    // Kept alive for the process: the OS calls it for as long as the registration lives.
    private static Callback? _callback;
    private static int _mode = -1;
    private static int _registered;

    public static bool? IsBatterySaver
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return null;
            EnsureRegistered();
            var mode = Volatile.Read(ref _mode);
            return mode < 0 ? null : mode == BatterySaverMode;
        }
    }

    private static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1) return;
        try
        {
            _callback = (mode, _) => Volatile.Write(ref _mode, mode);
            var hr = PowerRegisterForEffectivePowerModeNotifications(EffectivePowerModeV2, _callback, IntPtr.Zero, out _);
            if (hr != 0) DiagnosticLog.Log($"[motion] effective power mode not available (0x{hr:X8})");
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            DiagnosticLog.Log("[motion] effective power mode not available on this Windows");
        }
    }

    [DllImport("powrprof.dll")]
    private static extern int PowerRegisterForEffectivePowerModeNotifications(uint version, Callback callback, IntPtr context, out IntPtr handle);
}
