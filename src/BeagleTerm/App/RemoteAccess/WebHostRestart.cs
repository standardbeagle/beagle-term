using System.Diagnostics;
using System.Text.Json;

namespace BeagleTerm.App.RemoteAccess;

/// <summary>
/// Starts again the web host add-on that an install (<c>scripts/install-windows.ps1</c>) or an in-app update
/// (<see cref="WebHostResume"/>) stopped — from the desktop window, once its local session server is up
/// (<see cref="MessageRouterOptions.ResumesWebHost"/>).
///
/// <para>
/// <b>Why the window, and why after the daemon.</b> The install used to start the add-on itself, right after the swap
/// and before the window was relaunched, with <c>Win32_Process.Create</c>. Over ssh that put it in session 0 and
/// elevated (the installer runs from a scheduled task), and the add-on, finding no daemon, started one there. The
/// window then could not use that daemon and could not replace it. Started here, the add-on is a child of the window:
/// the user's desktop session, the window's own (non-elevated) token, and a daemon already up for it to attach to.
/// <c>push-windows-apply.ps1</c> starts it the same way when it relaunched the window itself (an Interactive-logon
/// scheduled task, after the window's daemon is up); this is the path for every other case — a plain install, a
/// deploy that found nobody logged on — "when the window next starts".
/// </para>
/// <para>
/// <b>The install's record</b> is <see cref="InstallRecordName"/> in the app directory: the arguments for
/// <c>BeagleTerm.exe --serve …</c> (the hidden launcher a log-in entry uses), one entry per host that was running. It
/// is taken (deleted) before anything starts, so a host that cannot start is reported once, never at every launch.
/// Only <c>--serve</c> command lines are honoured: the record lives in a user-writable directory and must not become
/// a way to start anything else.
/// </para>
/// <para>
/// <b>A host nobody stopped</b> comes back too. An install records only a host that is running, so one that had died
/// was skipped by every later deploy, and the phone got a 502 until someone started it by hand. A stopped host
/// removes its web.json; one left behind by a dead process (<see cref="WebHostControl.DiedArgs"/>) is started again
/// with its arguments. web.json stays until the new host replaces it, so a start that fails is tried again by the
/// next window: once per window, never in a loop.
/// </para>
/// </summary>
internal static class WebHostRestart
{
    public const string InstallRecordName = "web-restart.json";

    private static int _resumed;

    /// <summary>Once per process: a page reload builds a new router, and must not start the add-on twice.</summary>
    public static void ResumePendingOnce(Action<string> log)
    {
        if (Interlocked.Exchange(ref _resumed, 1) == 1) return;
        var host = WebHostControl.ForThisInstance();
        var recorded = false;
        try
        {
            recorded = WebHostResume.ResumeInBackground(host,
                WebHostResume.PathFor(BeagleTerm.Utilities.PathSettings.Current), log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log($"[WebHostRestart] the update's web host record could not be read: {ex.GetType().Name}");
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        foreach (var arguments in TakeInstallRecord(AppContext.BaseDirectory, log))
        {
            recorded = true;
            Start(exe, arguments, BeagleTerm.Utilities.LaunchDirectory.ForChildren(), log);
        }

        if (!recorded && host.DiedArgs() is { } died)
        {
            log("[WebHostRestart] the web host ended without being stopped; starting it again");
            WebHostResume.StartInBackground(host, died, "after it ended without being stopped", log);
        }
    }

    /// <summary>
    /// The install record's launches (each a <c>--serve …</c> argument string), removing the record. Empty when there
    /// is none, it is unreadable, or an entry is not a <c>--serve</c> command line.
    /// </summary>
    internal static IReadOnlyList<string> TakeInstallRecord(string appDirectory, Action<string> log)
    {
        var path = Path.Combine(appDirectory, InstallRecordName);
        if (!File.Exists(path)) return [];
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"[WebHostRestart] {InstallRecordName} could not be read: {ex.GetType().Name}");
            return [];
        }
        finally
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var launches = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("launches", out var list) || list.ValueKind != JsonValueKind.Array) return [];
            foreach (var entry in list.EnumerateArray())
            {
                var arguments = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("arguments", out var a)
                    && a.ValueKind == JsonValueKind.String ? a.GetString()!.Trim() : null;
                if (IsServeCommandLine(arguments)) launches.Add(arguments!);
                else log($"[WebHostRestart] ignored an install record entry that is not a --serve command line");
            }
        }
        catch (JsonException)
        {
            log($"[WebHostRestart] {InstallRecordName} is not valid JSON; ignored");
            return [];
        }
        return launches;
    }

    /// <summary>True for an argument string that starts the web host through the app's hidden launcher.</summary>
    internal static bool IsServeCommandLine(string? arguments) =>
        arguments is not null && (arguments == "--serve" || arguments.StartsWith("--serve ", StringComparison.Ordinal));

    private static void Start(string exe, string arguments, string workingDirectory, Action<string> log)
    {
        try
        {
            // A child of the window: its session, its token. The launcher claims a hidden console, so nothing flashes.
            using var p = Process.Start(new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory,
            });
            log($"[WebHostRestart] started the web host add-on the install stopped (pid {p?.Id}): {arguments}");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            log($"[WebHostRestart] the web host add-on the install stopped did not start: {ex.GetType().Name}");
        }
    }
}
