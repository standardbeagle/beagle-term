using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace BeagleTerm.App.Crash;

/// <summary>
/// <c>TaskDialogIndirect</c>, with nothing else from WinForms.
///
/// <para>
/// The Task Dialog lives only in Common Controls v6, which a process gets through its manifest —
/// and this app has none (adding one would change how Photino's own window is themed, for a
/// dialog that appears only on a crash). So the call runs inside an activation context created
/// for it from a minimal manifest, which is exactly how WinForms enables visual styles at
/// runtime, and comctl32 is loaded explicitly inside it so the v6 side-by-side DLL is the one
/// bound. Any failure throws and the caller falls back to a message box.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class TaskDialogNative
{
    internal sealed class Spec
    {
        public required string Title { get; init; }
        public required string MainInstruction { get; init; }
        public required string Content { get; init; }
        public string? ExpandedInformation { get; init; }
        public string? ExpandedControlText { get; init; }
        public string? CollapsedControlText { get; init; }
        public string? Footer { get; init; }
        /// <summary>Command links: id, then "label\nnote".</summary>
        public required (int Id, string Text)[] Buttons { get; init; }
        /// <summary>A command link was clicked; return true to keep the dialog open.</summary>
        public Func<IntPtr, int, bool>? OnButton { get; init; }
        public Action<string>? OnLink { get; init; }
    }

    private const int IDCLOSE = 8;

    /// <summary>Shows the dialog modally; returns the id of the button that closed it.</summary>
    public static int Show(Spec spec)
    {
        var manifest = Path.Combine(Path.GetTempPath(), "beagleterm-commoncontrols-v6.manifest");
        File.WriteAllText(manifest, CommonControlsManifest);

        var ctx = new ACTCTXW { cbSize = Marshal.SizeOf<ACTCTXW>(), lpSource = manifest };
        var hActCtx = CreateActCtxW(ref ctx);
        if (hActCtx == new IntPtr(-1)) throw new InvalidOperationException("CreateActCtx failed");

        var allocations = new List<IntPtr>();
        IntPtr Str(string? s)
        {
            if (s is null) return IntPtr.Zero;
            var p = Marshal.StringToHGlobalUni(s);
            allocations.Add(p);
            return p;
        }

        IntPtr buttons = IntPtr.Zero;
        try
        {
            if (!ActivateActCtx(hActCtx, out var cookie)) throw new InvalidOperationException("ActivateActCtx failed");
            try
            {
                var comctl = NativeLibrary.Load("comctl32.dll");
                var taskDialogIndirect = Marshal.GetDelegateForFunctionPointer<TaskDialogIndirectFn>(
                    NativeLibrary.GetExport(comctl, "TaskDialogIndirect"));

                var size = Marshal.SizeOf<TASKDIALOG_BUTTON>();
                buttons = Marshal.AllocHGlobal(size * spec.Buttons.Length);
                for (var i = 0; i < spec.Buttons.Length; i++)
                {
                    Marshal.StructureToPtr(new TASKDIALOG_BUTTON
                    {
                        nButtonID = spec.Buttons[i].Id,
                        pszButtonText = Str(spec.Buttons[i].Text),
                    }, buttons + i * size, false);
                }

                // Kept in a local for the whole modal call: the GC must not collect the delegate
                // while comctl32 holds its function pointer.
                TaskDialogCallback callback = (hwnd, msg, wParam, lParam, _) =>
                {
                    try
                    {
                        switch (msg)
                        {
                            case TDN_BUTTON_CLICKED:
                                return spec.OnButton?.Invoke(hwnd, (int)wParam) == true ? S_FALSE : S_OK;
                            case TDN_HYPERLINK_CLICKED:
                                var href = Marshal.PtrToStringUni(lParam);
                                if (href is not null) spec.OnLink?.Invoke(href);
                                return S_OK;
                        }
                    }
                    catch { /* never let an exception unwind into comctl32 */ }
                    return S_OK;
                };

                var config = new TASKDIALOGCONFIG
                {
                    cbSize = (uint)Marshal.SizeOf<TASKDIALOGCONFIG>(),
                    dwFlags = TDF_ENABLE_HYPERLINKS | TDF_ALLOW_DIALOG_CANCELLATION | TDF_USE_COMMAND_LINKS,
                    dwCommonButtons = TDCBF_CLOSE_BUTTON,
                    pszWindowTitle = Str(spec.Title),
                    hMainIcon = TD_ERROR_ICON,
                    pszMainInstruction = Str(spec.MainInstruction),
                    pszContent = Str(spec.Content),
                    cButtons = (uint)spec.Buttons.Length,
                    pButtons = buttons,
                    nDefaultButton = IDCLOSE,
                    pszExpandedInformation = Str(spec.ExpandedInformation),
                    pszExpandedControlText = Str(spec.ExpandedControlText),
                    pszCollapsedControlText = Str(spec.CollapsedControlText),
                    hFooterIcon = TD_INFORMATION_ICON,
                    pszFooter = Str(spec.Footer),
                    pfCallback = Marshal.GetFunctionPointerForDelegate(callback),
                };

                var hr = taskDialogIndirect(ref config, out var pressed, out _, out _);
                GC.KeepAlive(callback);
                if (hr != S_OK) throw new COMException("TaskDialogIndirect failed", hr);
                return pressed;
            }
            finally
            {
                DeactivateActCtx(0, cookie);
            }
        }
        finally
        {
            ReleaseActCtx(hActCtx);
            if (buttons != IntPtr.Zero) Marshal.FreeHGlobal(buttons);
            foreach (var p in allocations) Marshal.FreeHGlobal(p);
            try { File.Delete(manifest); } catch { /* another crash dialog may be reading it */ }
        }
    }

    /// <summary>Replaces the footer text of an open dialog (e.g. "Copied to the clipboard").</summary>
    public static void SetFooter(IntPtr hwnd, string text)
    {
        // Copied by the dialog during the call.
        var p = Marshal.StringToHGlobalUni(text);
        try { SendMessageW(hwnd, TDM_SET_ELEMENT_TEXT, (IntPtr)TDE_FOOTER, p); }
        finally { Marshal.FreeHGlobal(p); }
    }

    private const string CommonControlsManifest = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
          <dependency>
            <dependentAssembly>
              <assemblyIdentity type="win32" name="Microsoft.Windows.Common-Controls" version="6.0.0.0"
                processorArchitecture="*" publicKeyToken="6595b64144ccf1df" language="*"/>
            </dependentAssembly>
          </dependency>
        </assembly>
        """;

    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const uint TDN_BUTTON_CLICKED = 2;
    private const uint TDN_HYPERLINK_CLICKED = 3;
    private const uint TDM_SET_ELEMENT_TEXT = 0x0400 + 108; // WM_USER + 108
    private const int TDE_FOOTER = 2;
    private const int TDF_ENABLE_HYPERLINKS = 0x0001;
    private const int TDF_ALLOW_DIALOG_CANCELLATION = 0x0008;
    private const int TDF_USE_COMMAND_LINKS = 0x0010;
    private const int TDCBF_CLOSE_BUTTON = 0x0020;
    private static readonly IntPtr TD_ERROR_ICON = new(0xFFFE);       // MAKEINTRESOURCEW(-2)
    private static readonly IntPtr TD_INFORMATION_ICON = new(0xFFFD); // MAKEINTRESOURCEW(-3)

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int TaskDialogCallback(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr refData);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int TaskDialogIndirectFn(ref TASKDIALOGCONFIG config, out int button, out int radioButton,
        [MarshalAs(UnmanagedType.Bool)] out bool verificationChecked);

    // Both structs are #pragma pack(1) in commctrl.h.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TASKDIALOG_BUTTON
    {
        public int nButtonID;
        public IntPtr pszButtonText;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TASKDIALOGCONFIG
    {
        public uint cbSize;
        public IntPtr hwndParent;
        public IntPtr hInstance;
        public int dwFlags;
        public int dwCommonButtons;
        public IntPtr pszWindowTitle;
        public IntPtr hMainIcon;
        public IntPtr pszMainInstruction;
        public IntPtr pszContent;
        public uint cButtons;
        public IntPtr pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public IntPtr pRadioButtons;
        public int nDefaultRadioButton;
        public IntPtr pszVerificationText;
        public IntPtr pszExpandedInformation;
        public IntPtr pszExpandedControlText;
        public IntPtr pszCollapsedControlText;
        public IntPtr hFooterIcon;
        public IntPtr pszFooter;
        public IntPtr pfCallback;
        public IntPtr lpCallbackData;
        public uint cxWidth;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ACTCTXW
    {
        public int cbSize;
        public uint dwFlags;
        public string lpSource;
        public ushort wProcessorArchitecture;
        public ushort wLangId;
        public string? lpAssemblyDirectory;
        public string? lpResourceName;
        public string? lpApplicationName;
        public IntPtr hModule;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateActCtxW(ref ACTCTXW actctx);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ActivateActCtx(IntPtr hActCtx, out IntPtr lpCookie);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeactivateActCtx(uint dwFlags, IntPtr ulCookie);

    [DllImport("kernel32.dll")]
    private static extern void ReleaseActCtx(IntPtr hActCtx);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
