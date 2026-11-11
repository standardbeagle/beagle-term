using System.Collections.Concurrent;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App;

/// <summary>
/// The window's UI thread is for rendering only. Photino raises web messages, custom-scheme
/// requests and window events on it, and anything slow there freezes the whole window — which is
/// what a restore that verified, connected and replayed every tab at once used to do.
/// <see cref="PhotinoTransport"/> moves message handling off it; this names any backend work that
/// finds its way back, once per site, so a regression is a log line rather than a frozen window.
/// </summary>
internal static class UiThread
{
    private static int _id;
    private static readonly ConcurrentDictionary<string, byte> Reported = new();

    /// <summary>Called by the host on the thread that will run the window's message loop.</summary>
    public static void Capture() => _id = Environment.CurrentManagedThreadId;

    public static bool IsCurrent => _id != 0 && Environment.CurrentManagedThreadId == _id;

    /// <summary>Logs, once per <paramref name="site"/>, when backend work runs on the UI thread.</summary>
    public static void WarnIfCurrent(string site)
    {
        if (!IsCurrent || !Reported.TryAdd(site, 0)) return;
        DiagnosticLog.Log($"[UiThread] backend work on the UI thread: {site}\n{Environment.StackTrace}");
    }
}
