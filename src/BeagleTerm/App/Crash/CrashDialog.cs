using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace BeagleTerm.App.Crash;

/// <summary>
/// Shows a crash to the user, wherever they are looking.
///
/// <para>
/// On Windows that is a Task Dialog — the native dialog Windows uses for its own errors: a
/// headline, the cause in plain words, what to do, an expandable "technical details" section, and
/// command links that act without closing it (copy the report for a bug, open the report, try
/// again). A WinExe has no console, so this is the only place a startup failure can be seen at
/// all; the previous handler's stderr lines went nowhere and its message box said "could not
/// start (ArgumentException)".
/// </para>
/// <para>
/// Everything here is best effort and never throws: it runs inside the crash handler. Each layer
/// falls back to a plainer one — Task Dialog, then a message box; zenity/kdialog/osascript, then
/// stderr — and stderr always gets the summary too.
/// </para>
/// </summary>
internal static class CrashDialog
{
    /// <summary>What the user chose. Only <see cref="TryAgain"/> needs acting on by the caller.</summary>
    internal enum Choice { Closed, TryAgain }

    public static Choice Show(CrashExplanation explanation, Exception exception, string reportText, string? reportPath, bool running)
    {
        var summary = PlainText(explanation, reportPath);
        try { Console.Error.WriteLine(summary); } catch { /* no stderr */ }

        try
        {
            if (OperatingSystem.IsWindows())
                return RunOnStaThread(() => WindowsDialog.Show(explanation, exception, reportText, reportPath, running, summary));
            if (OperatingSystem.IsLinux())
                LinuxDialog(summary);
            else if (OperatingSystem.IsMacOS())
                MacDialog(explanation, summary);
        }
        catch
        {
            // The summary is on stderr and the report on disk.
        }
        return Choice.Closed;
    }

    /// <summary>The whole message as plain text: stderr, the message-box fallback, zenity.</summary>
    internal static string PlainText(CrashExplanation e, string? reportPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine(e.Headline);
        sb.AppendLine();
        sb.AppendLine(e.Explanation);
        if (e.Remedy is not null) { sb.AppendLine(); sb.AppendLine(e.Remedy); }
        if (e.HelpUrl is not null) sb.AppendLine(e.HelpUrl);
        sb.AppendLine();
        sb.AppendLine(CrashExplainer.SessionsAreSafe);
        if (reportPath is not null) { sb.AppendLine(); sb.AppendLine($"Crash report: {reportPath}"); }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Common controls want an STA thread with nothing else pumping on it; the crash may be on a
    /// thread-pool thread, or on the UI thread mid-teardown. A thread of its own is the safe place.
    /// </summary>
    private static Choice RunOnStaThread(Func<Choice> show)
    {
        var choice = Choice.Closed;
        var thread = new Thread(() =>
        {
            try { choice = show(); } catch { /* fall through to Closed */ }
        }) { IsBackground = false, Name = "BeagleTerm crash dialog" };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return choice;
    }

    private static bool HasDisplay() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    private static void LinuxDialog(string summary)
    {
        if (!HasDisplay()) return;
        if (TryRun("zenity", "--error", "--title=BeagleTerm", "--width=520", "--no-markup", $"--text={summary}")) return;
        TryRun("kdialog", "--title", "BeagleTerm", "--error", summary);
    }

    private static void MacDialog(CrashExplanation e, string summary)
    {
        static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var body = summary.Length > e.Headline.Length ? summary[e.Headline.Length..].Trim() : "";
        TryRun("osascript", "-e", $"display alert {Quote(e.Headline)} message {Quote(body)} as critical buttons {{\"Close\"}} default button 1");
    }

    private static bool TryRun(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Starts this executable again with the same arguments.</summary>
    internal static void Relaunch()
    {
        try
        {
            if (Environment.ProcessPath is not { } exe) return;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren() };
            foreach (var a in WindowStart.AsUser(Environment.GetCommandLineArgs().Skip(1))) psi.ArgumentList.Add(a);
            Process.Start(psi);
        }
        catch { /* the dialog is gone; nothing left to tell */ }
    }

    internal static void OpenInShell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { /* best effort */ }
    }

    [SupportedOSPlatform("windows")]
    private static class WindowsDialog
    {
        private const int IdTryAgain = 101;
        private const int IdCopy = 102;
        private const int IdOpenReport = 103;
        private const string OpenReportHref = "beagle:open-report";

        public static Choice Show(CrashExplanation e, Exception exception, string reportText, string? reportPath, bool running, string summary)
        {
            try
            {
                return TaskDialogNative.Show(new TaskDialogNative.Spec
                {
                    Title = "BeagleTerm",
                    MainInstruction = e.Headline,
                    Content = Content(e),
                    ExpandedInformation = TechnicalDetails(exception, reportPath),
                    ExpandedControlText = "Hide technical details",
                    CollapsedControlText = "Show technical details",
                    Footer = Footer(reportPath, copied: false),
                    Buttons =
                    [
                        (IdTryAgain, running
                            ? "Restart BeagleTerm\nReconnects to your terminals and chats, which are still running."
                            : "Try again\nStarts BeagleTerm again."),
                        (IdCopy, "Copy crash details\nPuts the full report on the clipboard, ready to paste into a bug report."),
                        .. reportPath is null
                            ? Array.Empty<(int, string)>()
                            : [(IdOpenReport, "Show the crash report\nOpens the folder with the report selected.")],
                    ],
                    OnButton = (hwnd, id) =>
                    {
                        switch (id)
                        {
                            case IdCopy:
                                var copied = Clipboard.SetText(hwnd, reportText);
                                TaskDialogNative.SetFooter(hwnd, copied
                                    ? Footer(reportPath, copied: true)
                                    : "Could not open the clipboard. " + Footer(reportPath, copied: false));
                                return true; // keep the dialog open
                            case IdOpenReport:
                                Reveal(reportPath);
                                return true;
                            default:
                                return false;
                        }
                    },
                    OnLink = href =>
                    {
                        if (href == OpenReportHref) Reveal(reportPath);
                        else if (href.StartsWith("https://", StringComparison.Ordinal)) OpenInShell(href);
                    },
                }) == IdTryAgain ? Choice.TryAgain : Choice.Closed;
            }
            catch
            {
                // No Task Dialog (no comctl32 v6): the same words in a message box.
                MessageBoxW(IntPtr.Zero, summary, "BeagleTerm", MB_OK | MB_ICONERROR | MB_SETFOREGROUND | MB_TOPMOST);
                return Choice.Closed;
            }
        }

        private static string Content(CrashExplanation e)
        {
            var sb = new StringBuilder(e.Explanation);
            if (e.Remedy is not null) sb.Append("\n\n").Append(e.Remedy);
            if (e.HelpUrl is not null) sb.Append($"\n\n<a href=\"{e.HelpUrl}\">{e.HelpLabel ?? e.HelpUrl}</a>");
            sb.Append("\n\n").Append(CrashExplainer.SessionsAreSafe);
            return sb.ToString();
        }

        private static string Footer(string? reportPath, bool copied)
        {
            var lead = copied ? "Copied to the clipboard. " : "";
            return reportPath is null
                ? lead + "The crash report could not be saved."
                : lead + $"Report saved as <a href=\"{OpenReportHref}\">{Path.GetFileName(reportPath)}</a>";
        }

        /// <summary>The cause, its message and the top of its stack — the full chain is in the report.</summary>
        private static string TechnicalDetails(Exception exception, string? reportPath)
        {
            var cause = CrashExplainer.Unwrap(exception);
            var sb = new StringBuilder();
            sb.Append(cause.GetType().FullName).Append(": ").Append(cause.Message.Trim());
            var frames = (cause.StackTrace ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(8).ToArray();
            if (frames.Length > 0) sb.Append('\n').Append(string.Join('\n', frames.Select(f => f.TrimEnd())));
            if (!ReferenceEquals(cause, exception)) sb.Append($"\n(wrapped in {exception.GetType().Name})");
            sb.Append($"\n\nBeagleTerm {CrashReport.AppVersion()}");
            if (reportPath is not null) sb.Append($"\nFull report: {reportPath}");
            // Hyperlinks are enabled for the whole dialog: an angle bracket in an exception message
            // must not be read as markup.
            return sb.ToString().Replace("<", "‹").Replace(">", "›");
        }

        private static void Reveal(string? path)
        {
            if (path is null) return;
            try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { /* best effort */ }
        }

        private const uint MB_OK = 0x0;
        private const uint MB_ICONERROR = 0x10;
        private const uint MB_SETFOREGROUND = 0x10000;
        private const uint MB_TOPMOST = 0x40000;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
    }
}

/// <summary>The Win32 clipboard, without WinForms. Text only.</summary>
[SupportedOSPlatform("windows")]
internal static class Clipboard
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    /// <summary>Owner must be a real window: a null owner makes SetClipboardData fail.</summary>
    public static bool SetText(IntPtr owner, string text)
    {
        if (!OpenClipboard(owner)) return false;
        try
        {
            EmptyClipboard();
            var bytes = (text.Length + 1) * 2;
            var mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (mem == IntPtr.Zero) return false;
            var ptr = GlobalLock(mem);
            if (ptr == IntPtr.Zero) { GlobalFree(mem); return false; }
            Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
            Marshal.WriteInt16(ptr, text.Length * 2, 0);
            GlobalUnlock(mem);
            if (SetClipboardData(CF_UNICODETEXT, mem) == IntPtr.Zero) { GlobalFree(mem); return false; }
            return true; // the clipboard owns the memory now
        }
        finally
        {
            CloseClipboard();
        }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);
}
