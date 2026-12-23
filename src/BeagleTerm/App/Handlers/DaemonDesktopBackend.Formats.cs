using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

internal sealed partial class DaemonDesktopBackend
{
    /// <summary>
    /// How this window's user reads dates and times, as the page last said it; null until it has. Every host gets it, now
    /// and again on each (re)connect, because each writes its own text (<c>ViewerFormatsBook</c> decides whose counts).
    /// </summary>
    private PageFormats? _formats;
    private long _formatsSeq;

    /// <summary>What one page said. <paramref name="Used"/>: when its user last used it; MinValue for not yet.</summary>
    private sealed record PageFormats(string Page, string Locale, string TimeZone, string HourCycle, int FirstDay, DateTimeOffset Used);

    /// <summary>The page's report. <paramref name="page"/>: its own id; <paramref name="usedAgo"/>: how long ago its user last used it, null for not yet.</summary>
    internal async Task ReportFormatsAsync(string page, string locale, string timeZone, string hourCycle, int firstDay, TimeSpan? usedAgo)
    {
        var formats = new PageFormats(page, locale, timeZone, hourCycle, firstDay, usedAgo is { } ago ? DateTimeOffset.UtcNow - ago : DateTimeOffset.MinValue);
        long seq;
        (string Key, ISessionBridge Bridge)[] targets;
        lock (_liveGate)
        {
            // Several pages can share one backend: the one used last speaks, and may change its mind in the background.
            if (_formats is { } last && last.Page != page && formats.Used <= last.Used) return;
            _formats = formats;
            seq = ++_formatsSeq;
            targets = _live.Values.Distinct().Select(x => (x.Names[0], x.Bridge)).ToArray();
        }
        await Task.WhenAll(targets.Select(t => SendFormatsAsync(t.Key, t.Bridge, formats, seq))).ConfigureAwait(false);
    }

    /// <summary>On a (re)connect, with the time of the last use: coming back is not a use, and does not lose the window its place.</summary>
    private Task ResendFormatsAsync(string key, ISessionBridge bridge)
    {
        PageFormats formats;
        long seq;
        // The number is taken with the value: a report made while this one is on its way has a higher one, and wins.
        lock (_liveGate)
        {
            if (_formats is null) return Task.CompletedTask;
            (formats, seq) = (_formats, ++_formatsSeq);
        }
        return SendFormatsAsync(key, bridge, formats, seq);
    }

    private async Task SendFormatsAsync(string key, ISessionBridge bridge, PageFormats f, long seq)
    {
        try
        {
            using var cts = new CancellationTokenSource(_listBudget);
            var args = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["locale"] = f.Locale, ["timeZone"] = f.TimeZone, ["hourCycle"] = f.HourCycle, ["firstDay"] = f.FirstDay, ["seq"] = seq,
            };
            if (f.Used != DateTimeOffset.MinValue) args["usedAgoMs"] = Math.Max(0, (long)(DateTimeOffset.UtcNow - f.Used).TotalMilliseconds);
            var r = await bridge.SendRequestAsync("formats.report", Window.Into(args), cts.Token).ConfigureAwait(false);
            // An older daemon does not know the method and goes on writing in its own formats.
            if (r.IsError) DiagnosticLog.Log($"[DaemonDesktopBackend] formats.report refused by {key}: {r.Error?.Code}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] formats.report to {key} failed: {ex.GetType().Name}");
        }
    }
}
