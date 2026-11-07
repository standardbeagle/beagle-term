using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a program in a terminal says to the app around it, in-band: the OSC sequences it writes to
/// its own tty. In-band is the point — it works over SSH/WSL/local with nothing installed on the
/// host, which a hook that has to reach the daemon socket (<c>beaglectl</c>) cannot promise.
///
/// <para>
/// Standard sequences first, so programs that already speak them work unmodified:
/// <c>OSC 9;text</c> (notification), <c>OSC 9;4;st;pct</c> (progress), <c>OSC 777;notify;title;body</c>.
/// Only <c>OSC 1337;BeagleState=…</c> and <c>BeagleStatus=…</c> are ours. Everything is length-bounded
/// and control-stripped here, because the payload is whatever a program (or the file it is
/// <c>cat</c>-ing) chose to print — see docs/plans/2026-11-03-docked-app-surface.md.
/// </para>
/// </summary>
internal static class OscSignals
{
    internal const int MaxTitleChars = 80;
    internal const int MaxTextChars = 200;

    internal abstract record Signal;
    internal sealed record Notify(string Title, string Body) : Signal;
    /// <param name="State">clear | normal | error | indeterminate | paused (ConEmu 9;4 states).</param>
    /// <param name="Percent">0-100, null for clear/indeterminate.</param>
    internal sealed record Progress(string State, int? Percent) : Signal;
    internal sealed record State(string Value, string? Evidence) : Signal;
    internal sealed record Status(string Text) : Signal;

    /// <summary>The signal an OSC payload (<c>"777;notify;t;b"</c>, no ESC] / terminator) carries, or null.</summary>
    internal static Signal? Parse(string? payload)
    {
        if (string.IsNullOrEmpty(payload) || payload.Length > 4096) return null;

        var semi = payload.IndexOf(';');
        if (semi <= 0) return null;
        var code = payload[..semi];
        var rest = payload[(semi + 1)..];

        switch (code)
        {
            case "9":
                return ParseOsc9(rest);

            case "777":
            {
                // 777;notify;title;body — body may itself contain ';'
                var parts = rest.Split(';', 3);
                if (parts.Length < 2 || parts[0] != "notify") return null;
                var title = Clean(parts[1], MaxTitleChars);
                var body = parts.Length > 2 ? Clean(parts[2], MaxTextChars) : "";
                return title.Length == 0 && body.Length == 0 ? null : new Notify(title, body);
            }

            case "1337":
            {
                var eq = rest.IndexOf('=');
                if (eq <= 0) return null;
                var key = rest[..eq];
                var value = rest[(eq + 1)..];
                if (key == "BeagleStatus") return new Status(Clean(value, MaxTextChars));
                if (key != "BeagleState") return null;

                var fields = value.Split(';', 2);
                var state = fields[0].Trim();
                if (state is not (ActivityClassifier.NeedsInput or ActivityClassifier.Working or ActivityClassifier.Idle))
                    return null;
                var evidence = fields.Length > 1 ? Clean(fields[1], MaxTextChars) : "";
                return new State(state, evidence.Length == 0 ? null : evidence);
            }

            default:
                return null;
        }
    }

    private static Signal? ParseOsc9(string rest)
    {
        // 9;4;st;pct is ConEmu/Windows Terminal progress. A notification whose text happens to start
        // with "4;" is indistinguishable by design, which is the sequence's own ambiguity.
        if (rest.StartsWith("4;", StringComparison.Ordinal) || rest == "4")
        {
            var f = rest.Split(';');
            if (!int.TryParse(f.Length > 1 ? f[1] : "0", out var st)) return null;
            var state = st switch
            {
                0 => "clear",
                1 => "normal",
                2 => "error",
                3 => "indeterminate",
                4 => "paused",
                _ => null,
            };
            if (state is null) return null;
            int? pct = null;
            if (state is "normal" or "error" or "paused" && f.Length > 2 && int.TryParse(f[2], out var p))
                pct = Math.Clamp(p, 0, 100);
            return new Progress(state, pct);
        }

        var text = Clean(rest, MaxTextChars);
        return text.Length == 0 ? null : new Notify("", text);
    }

    /// <summary>Control characters removed (they would reach a toast / OS notification), then cut to length.</summary>
    internal static string Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, max));
        foreach (var ch in text)
        {
            if (sb.Length >= max) break;
            if (char.IsControl(ch)) { if (ch is '\t' or '\n' or '\r') sb.Append(' '); continue; }
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }
}
