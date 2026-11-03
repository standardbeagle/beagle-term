using System.Runtime.InteropServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// The app's presence outside its window on Windows: the process's AppUserModelID, the Start Menu /
/// taskbar Jump List ("Exit", "Close all"), and a notification-area icon with the same three acts.
/// Every part is best-effort — a shell that refuses must never keep the window from opening.
/// </summary>
internal static class WindowsShell
{
    public static string AppUserModelId => BeagleTermPaths.IsDefaultInstance
        ? "StandardBeagle.BeagleTerm"
        : $"StandardBeagle.BeagleTerm.{BeagleTermPaths.InstanceName}";

    /// <summary>Must run before the first window exists, or the taskbar groups it under the exe.</summary>
    public static void SetProcessAppId()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); }
        catch (Exception ex) { DiagnosticLog.Log($"[WindowsShell] AppUserModelID failed: {ex.Message}"); }
    }

    /// <summary>
    /// Publishes the Jump List and stamps the installed Start Menu shortcut with the AppUserModelID,
    /// which is what makes the Start Menu entry show the same list as the running app. Only the
    /// default instance does either: a dev or E2E build must not rewrite the installed app's shortcut.
    /// </summary>
    public static void PublishJumpList()
    {
        if (!OperatingSystem.IsWindows() || !BeagleTermPaths.IsDefaultInstance) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !exe.EndsWith("BeagleTerm.exe", StringComparison.OrdinalIgnoreCase)) return;

            StampStartMenuShortcut(exe);

            var list = (ICustomDestinationList)new CDestinationList();
            list.SetAppID(AppUserModelId);
            list.BeginList(out _, typeof(IObjectArray).GUID, out _);
            var tasks = (IObjectCollection)new CEnumerableObjectCollection();
            tasks.AddObject(MakeTask(exe, "--exit", "Exit", "Close the window; sessions keep running"));
            tasks.AddObject(MakeTask(exe, "--close-all", "Close all", "Stop every session and the background server, then exit"));
            list.AddUserTasks((IObjectArray)tasks);
            list.CommitList();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WindowsShell] Jump List failed: {ex.Message}");
        }
    }

    private static IShellLinkW MakeTask(string exe, string args, string title, string description)
    {
        var link = (IShellLinkW)new CShellLink();
        link.SetPath(exe);
        link.SetArguments(args);
        link.SetDescription(description);
        link.SetIconLocation(exe, 0);
        var store = (IPropertyStore)link;
        var key = PropertyKey.Title;
        var value = PropVariant.FromString(title);
        try { store.SetValue(ref key, ref value); store.Commit(); }
        finally { PropVariantClear(ref value); }
        return link;
    }

    private static void StampStartMenuShortcut(string exe)
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Start Menu\Programs\BeagleTerm.lnk");
        if (!File.Exists(path)) return;

        var link = (IShellLinkW)new CShellLink();
        var file = (IPersistFile)link;
        file.Load(path, 2 /* STGM_READWRITE */);

        // Only a shortcut that launches THIS install: a stale one pointing elsewhere is not ours.
        var target = new System.Text.StringBuilder(520);
        link.GetPath(target, target.Capacity, nint.Zero, 0);
        if (!string.Equals(target.ToString(), exe, StringComparison.OrdinalIgnoreCase)) return;

        var store = (IPropertyStore)link;
        var key = PropertyKey.AppUserModelId;
        store.GetValue(ref key, out var current);
        var already = current.AsString() == AppUserModelId;
        PropVariantClear(ref current);
        if (already) return;

        var value = PropVariant.FromString(AppUserModelId);
        try { store.SetValue(ref key, ref value); store.Commit(); }
        finally { PropVariantClear(ref value); }
        file.Save(path, true);
        DiagnosticLog.Log("[WindowsShell] stamped the Start Menu shortcut with the AppUserModelID");
    }

    // ---- COM -------------------------------------------------------------------------------

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pv);

    [ComImport, Guid("77F10CF0-3DB5-4966-B520-B7C54FD35ED6")] private class CDestinationList { }
    [ComImport, Guid("2D3468C1-36A7-43B6-AC24-D3F02FD9607A")] private class CEnumerableObjectCollection { }
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class CShellLink { }

    [ComImport, Guid("6332DEBF-87B5-4670-90C0-5E57B408A49E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICustomDestinationList
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void BeginList(out uint minSlots, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object removed);
        void AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string category, IObjectArray items);
        void AppendKnownCategory(int category);
        void AddUserTasks(IObjectArray tasks);
        void CommitList();
        void GetRemovedDestinations([MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object removed);
        void DeleteList([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void AbortList();
    }

    [ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object item);
    }

    [ComImport, Guid("5632B1A4-E38A-400A-928A-D4CD63230295"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectCollection : IObjectArray
    {
        new void GetCount(out uint count);
        new void GetAt(uint index, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object item);
        void AddObject([MarshalAs(UnmanagedType.Interface)] object item);
        void AddFromArray(IObjectArray source);
        void RemoveObjectAt(uint index);
        void Clear();
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int max, nint findData, uint flags);
        void GetIDList(out nint pidl);
        void SetIDList(nint pidl);
        void GetDescription([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;

        public static PropertyKey Title =>
            new() { FormatId = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), PropertyId = 2 };
        public static PropertyKey AppUserModelId =>
            new() { FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), PropertyId = 5 };
    }

    /// <summary>A PROPVARIANT, only ever a VT_LPWSTR here. 24 bytes on x64, 16 on x86.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public nint Pointer;

        public static PropVariant FromString(string s) =>
            new() { Vt = 31 /* VT_LPWSTR */, Pointer = Marshal.StringToCoTaskMemUni(s) };

        public readonly string? AsString() => Vt == 31 && Pointer != 0 ? Marshal.PtrToStringUni(Pointer) : null;
    }
}
