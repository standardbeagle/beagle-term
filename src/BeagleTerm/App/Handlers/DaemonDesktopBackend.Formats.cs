using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

internal sealed partial class DaemonDesktopBackend
{
    /// <summary>
    /// How this window's user reads dates and times, as the page last said it; null until it has. Every host gets it, now
    /// and again on each (re)connect, because each writes its own text (<c>ViewerFormatsBook</c> decides whose counts).
    /// </summary>
    private Dictionary<string, object?>? _formats;

    /// <summary>The page's report. <paramref name="used"/>: the user is using this window now.</summary>
    internal async Task ReportFormatsAsync(string locale, string timeZone, string hourCycle, int firstDay, bool used)
    {
        var formats = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["locale"] = locale, ["timeZone"] = timeZone, ["hourCycle"] = hourCycle, ["firstDay"] = firstDay,
        };
        (string Key, ISessionBridge Bridge)[] targets;
        lock (_liveGate)
        {
            // Several pages can share one backend: one in the background does not speak for the one in use.
            if (!used && _formats is not null) return;
            _formats = formats;
            targets = _live.Values.Distinct().Select(x => (x.Names[0], x.Bridge)).ToArray();
        }
        await Task.WhenAll(targets.Select(t => SendFormatsAsync(t.Key, t.Bridge, formats, used))).ConfigureAwait(false);
    }

    /// <summary>On a (re)connect: not a use, so a window coming back does not take over from the one in use.</summary>
    private Task ResendFormatsAsync(string key, ISessionBridge bridge)
    {
        Dictionary<string, object?>? formats;
        lock (_liveGate) formats = _formats;
        return formats is null ? Task.CompletedTask : SendFormatsAsync(key, bridge, formats, used: false);
    }

    private async Task SendFormatsAsync(string key, ISessionBridge bridge, Dictionary<string, object?> formats, bool used)
    {
        try
        {
            using var cts = new CancellationTokenSource(_listBudget);
            var args = Window.Into(new Dictionary<string, object?>(formats, StringComparer.Ordinal) { ["used"] = used });
            var r = await bridge.SendRequestAsync("formats.report", args, cts.Token).ConfigureAwait(false);
            // An older daemon does not know the method and goes on writing in its own formats.
            if (r.IsError) DiagnosticLog.Log($"[DaemonDesktopBackend] formats.report refused by {key}: {r.Error?.Code}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] formats.report to {key} failed: {ex.GetType().Name}");
        }
    }
}
