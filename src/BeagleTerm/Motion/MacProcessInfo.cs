using System.Runtime.InteropServices;
using BeagleTerm.App;

namespace BeagleTerm.Motion;

/// <summary>
/// macOS <c>NSProcessInfo</c>: Low Power Mode (<c>isLowPowerModeEnabled</c>, Macs since macOS 12) and
/// <c>thermalState</c> (nominal / fair / serious / critical), read through the Objective-C runtime. Two message sends
/// per read; nulls anywhere it cannot.
/// </summary>
internal static class MacProcessInfo
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private static int _foundationLoaded;

    public static (bool? LowPower, ThermalLevel? Thermal) Read()
    {
        if (!OperatingSystem.IsMacOS()) return (null, null);
        try
        {
            if (Interlocked.Exchange(ref _foundationLoaded, 1) == 0)
                NativeLibrary.TryLoad("/System/Library/Frameworks/Foundation.framework/Foundation", out _);
            var cls = objc_getClass("NSProcessInfo");
            if (cls == IntPtr.Zero) return (null, null);
            var info = objc_msgSend_ptr(cls, sel_registerName("processInfo"));
            if (info == IntPtr.Zero) return (null, null);
            bool? lowPower = null;
            var lowSel = sel_registerName("isLowPowerModeEnabled");
            if (class_respondsToSelector(objc_msgSend_ptr(info, sel_registerName("class")), lowSel))
                lowPower = objc_msgSend_bool(info, lowSel);
            ThermalLevel? thermal = objc_msgSend_long(info, sel_registerName("thermalState")) switch
            {
                0 => ThermalLevel.Nominal,
                1 => ThermalLevel.Fair,
                2 => ThermalLevel.Serious,
                3 => ThermalLevel.Critical,
                _ => null,
            };
            return (lowPower, thermal);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            DiagnosticLog.Log($"[motion] NSProcessInfo not readable: {ex.GetType().Name}");
            return (null, null);
        }
    }

    [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
    [DllImport(ObjC)] private static extern bool class_respondsToSelector(IntPtr cls, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr objc_msgSend_ptr(IntPtr receiver, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)] private static extern bool objc_msgSend_bool(IntPtr receiver, IntPtr sel);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern long objc_msgSend_long(IntPtr receiver, IntPtr sel);
}
