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
/// <c>OSC 99</c> is the kitty desktop-notification protocol (one complete sequence per notification, or
/// a title and a body sent as two), and <c>OSC 7501;state=blocked:app=claude</c> is herdr's agent
/// self-report, so an agent already written for kitty, cmux or herdr lights up here unmodified.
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

            case "99":
                return ParseOsc99(rest);

            case "7501":
                return ParseOsc7501(rest);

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

    /// <summary>
    /// The window title an OSC 0/2 payload (<c>"0;title"</c>) sets, or null when it is not one; empty
    /// when it clears the title. A leading activity glyph is removed: Claude Code titles its terminal
    /// "⠐ Fix the login flow" while working and "✳ Fix the login flow" at rest, and that spinner frame
    /// is not part of the name — keeping it would make the title change ten times a second.
    /// </summary>
    internal static string? ParseTitle(string? payload)
    {
        if (payload is null || payload.Length < 2 || payload[1] != ';' || payload[0] is not ('0' or '2'))
            return null;
        var title = Clean(payload[2..], MaxTitleChars * 2);
        var i = 0;
        while (i < title.Length && (char.IsSymbol(title[i]) || title[i] is '*' or '·' || title[i] is >= '⠀' and <= '⣿'))
            i++;
        if (i > 0 && i < title.Length && char.IsWhiteSpace(title[i])) title = title[i..].TrimStart();
        else if (i == title.Length) title = "";
        return title.Length > MaxTitleChars ? title[..MaxTitleChars] : title;
    }

    /// <summary>
    /// <c>99;key=val:key=val;payload</c>. Handled: <c>p=title|body</c> (default title), <c>e=1</c> (base64
    /// payload). A chunk with <c>d=0</c> says more follows; there is no per-terminal state here to join
    /// them, so each chunk is delivered as it is and the owner sees a title and then a body.
    /// </summary>
    private static Signal? ParseOsc99(string rest)
    {
        var semi = rest.IndexOf(';');
        var meta = semi < 0 ? rest : rest[..semi];
        var payload = semi < 0 ? "" : rest[(semi + 1)..];
        string kind = "title";
        var base64 = false;
        foreach (var kv in meta.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = kv.IndexOf('=');
            if (eq <= 0) continue;
            var k = kv[..eq];
            var v = kv[(eq + 1)..];
            if (k == "p") kind = v;
            else if (k == "e") base64 = v == "1";
        }
        if (kind is not ("title" or "body")) return null; // icons, buttons, queries and the rest are not shown
        if (base64)
        {
            try { payload = Encoding.UTF8.GetString(Convert.FromBase64String(payload)); }
            catch (FormatException) { return null; }
        }
        var text = Clean(payload, kind == "title" ? MaxTitleChars : MaxTextChars);
        if (text.Length == 0) return null;
        return kind == "title" ? new Notify(text, "") : new Notify("", text);
    }

    /// <summary>
    /// <c>7501;state=blocked:app=claude</c>. blocked is the user's turn, working is busy, idle and done
    /// are both "waiting for the next prompt". An unknown state says nothing rather than guessing.
    /// </summary>
    private static Signal? ParseOsc7501(string rest)
    {
        string? state = null, app = null;
        foreach (var kv in rest.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = kv.IndexOf('=');
            if (eq <= 0) continue;
            var k = kv[..eq].Trim();
            var v = kv[(eq + 1)..].Trim();
            if (k == "state") state = v;
            else if (k == "app") app = Clean(v, MaxTitleChars);
        }
        var mapped = state switch
        {
            "blocked" => ActivityClassifier.NeedsInput,
            "working" => ActivityClassifier.Working,
            "idle" or "done" => ActivityClassifier.Idle,
            _ => null,
        };
        if (mapped is null) return null;
        string? evidence = string.IsNullOrEmpty(app)
            ? null
            : mapped == ActivityClassifier.NeedsInput ? $"{app} needs your input" : app;
        return new State(mapped, evidence);
    }

    private static bool IsConEmuCommand(string rest)
    {
        var end = rest.IndexOf(';');
        var head = end < 0 ? rest : rest[..end];
        return int.TryParse(head, System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out var n)
               && n is >= 1 and <= 12;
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

        // Every other numbered 9;N[;...] is a ConEmu command, not text: 9;9;"path" is the working
        // directory a prompt reports (oh-my-posh, starship, Windows Terminal's shell integration),
        // sent on EVERY prompt, and was raised as a notification each time. 9;1..9;12 are ConEmu's
        // (sleep, message box, tab title, progress, wait, macro, run, env, cwd, ...). Same ambiguity
        // as 9;4: a notification whose text is a bare number then ';' is not told apart.
        if (IsConEmuCommand(rest)) return null;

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
