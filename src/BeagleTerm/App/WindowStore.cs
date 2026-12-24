using BeagleTerm.Formatting;
using BeagleTerm.Notifications;
using BeagleTerm.Store;

namespace BeagleTerm.App;

/// <summary>
/// The window's own <c>sessions.db</c> (connections, settings, history), opened under the rules of the server's
/// <c>desktops.db</c> (<see cref="SessionStoreOpener"/>), and what the user is told when a damaged one was replaced.
/// </summary>
internal static class WindowStore
{
    internal const string What = "saved connections and settings";

    /// <summary>Several windows may share it: whoever finds nobody else using it (<c>StoreHold</c>) may put a damaged one aside.</summary>
    /// <exception cref="StoreUnavailableException">Said by the crash dialog (<c>CrashExplainer</c>): there is no window yet.</exception>
    public static (SessionStore Store, StoreRecovery? Recovered) Open(string path) =>
        SessionStoreOpener.Open(path, What, mayMove: null, Log);

    public static void Log(string message) => DiagnosticLog.Log($"[WindowStore] {message}");

    public static Notification Replaced(StoreRecovery recovered, DateTimeOffset now) => Say(
        recovered.CopyTakenAt is null ? $"Your {What} could not be recovered" : $"Your {What} were restored from a copy",
        "The file they were kept in was damaged. " + (recovered.CopyTakenAt is { } at
            ? $"BeagleTerm went back to the copy from {ViewerFormats.Host().DayClock(at, now)}; connections and settings you changed after that have to be set again."
            : "There was no good copy of it yet, so BeagleTerm started with none: add your connections again.")
        + $" Your desktops and terminals are not in that file. The damaged file was kept: {recovered.DamagedFile}");

    public static Notification Damaged(string path) => Say($"The file with your {What} is damaged",
        "This window keeps working, but changes to them may not be saved. Close BeagleTerm's windows and start it again: "
        + $"it goes back to the last good copy and keeps the damaged file. {path}");

    private static Notification Say(string title, string message) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        SourceId = "window",
        Source = NotificationSource.BackgroundProcess,
        Severity = NotificationSeverity.Warning,
        Demand = NotificationDemand.Decide, // stays until the user has seen it
        DedupeKey = "window-store",
        Title = title,
        Message = message,
    };
}
