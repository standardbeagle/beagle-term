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
/// <c>OSC 99</c> is the kitty desktop-notification protocol (a notification may arrive in pieces, joined
/// per <c>i=</c> id by <see cref="Osc99Assembler"/>), and <c>OSC 7501</c> is the Program Status Protocol
/// (<see cref="ProgramStatusProtocol"/>; herdr's <c>state=blocked:app=claude</c> is a report in it), so an agent
/// already written for kitty, cmux, herdr or Rex lights up here unmodified. <c>OSC 133;A</c> (a new shell prompt)
/// is surfaced too, because the program-status lifecycle hangs on it.
/// <c>OSC 1337;SetUserVar=name=base64</c> is iTerm2/WezTerm's user variable (shell integrations publish the
/// current program, branch or host with it; kept per process by <see cref="UserVarMap"/>).
/// Only <c>OSC 1337;BeagleState=…</c> and <c>BeagleStatus=…</c> are ours. Everything is length-bounded
/// and control-stripped here, because the payload is whatever a program (or the file it is
/// <c>cat</c>-ing) chose to print — see docs/guides/ai-cli-hooks.md.
/// </para>
/// <para>
/// <c>OSC 7577</c> (program resume) is deliberately NOT parsed here: it is authenticated with a MAC over
/// the exact bytes sent, so it is framed from the raw PTY stream (<see cref="Osc7577Framer"/>, fed from the
/// same read loop) rather than from the emulator's decoded payload, and judged by
/// <see cref="ProgramResumeTracker"/> — strict fields, a per-terminal token, a live same-user owner.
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
    /// <summary>
    /// One piece of a kitty notification (<c>OSC 99</c>). <paramref name="Text"/> is decoded but NOT yet
    /// cleaned — pieces are joined first and cleaned once, so a space at a chunk boundary survives; it is
    /// bounded by the payload cap. <paramref name="Done"/> is false for <c>d=0</c> (more follows).
    /// </summary>
    internal sealed record NotifyPart(string Id, string Part, string Text, bool Done) : Signal;
    /// <summary>A user variable set (an empty <paramref name="Value"/> unsets it): name checked, value sanitized.</summary>
    internal sealed record UserVar(string Name, string Value) : Signal;
    /// <summary>An OSC 7501 report or feature-detection query, parsed to the spec (<see cref="ProgramStatusProtocol"/>).</summary>
    internal sealed record ProgramStatus(ProgramStatusProtocol.Parsed Parsed) : Signal;
    /// <summary>
    /// Where the shell says it is: <c>OSC 7;file://host/path</c> (bash/zsh/fish integrations) or ConEmu's
    /// <c>OSC 9;9;"path"</c> (Windows Terminal's PowerShell prompt, oh-my-posh, starship). <paramref name="Host"/> is
    /// the URL's host for OSC 7 (empty when none), null for OSC 9;9, which names none. The path is unchecked: the
    /// reader decides whether it is a directory of this computer (<see cref="ProcessCwd.AcceptReport"/>).
    /// </summary>
    internal sealed record CwdReport(string Path, string? Host) : Signal;
    /// <summary><c>OSC 133;A</c>: a new shell prompt begins.</summary>
    internal sealed record PromptStart : Signal
    {
        public static readonly PromptStart Instance = new();
    }

    internal const int MaxUserVarName = 64;
    internal const int MaxUserVarValue = 256;
    internal const int MaxNotifyIdChars = 64;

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

            case ProgramStatusProtocol.Code:
            {
                // The emulator hands over the payload alone: count ESC ] and the longer terminator (ESC \).
                var bytes = Encoding.UTF8.GetByteCount(payload) + 4;
                return ProgramStatusProtocol.Parse(rest, bytes) is { } parsed ? new ProgramStatus(parsed) : null;
            }

            case "7":
                return ParseOsc7(rest);

            case "133":
                return rest == "A" || rest.StartsWith("A;", StringComparison.Ordinal) ? PromptStart.Instance : null;

            case "1337":
            {
                var eq = rest.IndexOf('=');
                if (eq <= 0) return null;
                var key = rest[..eq];
                var value = rest[(eq + 1)..];
                if (key == "SetUserVar") return ParseSetUserVar(value);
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
    /// payload), <c>i=id</c>, and <c>d=0</c> (not done: more pieces follow under the same id). A piece is
    /// returned as it is; joining them is <see cref="Osc99Assembler"/>'s, which holds the per-terminal state.
    /// </summary>
    private static Signal? ParseOsc99(string rest)
    {
        var semi = rest.IndexOf(';');
        var meta = semi < 0 ? rest : rest[..semi];
        var payload = semi < 0 ? "" : rest[(semi + 1)..];
        string kind = "title";
        var base64 = false;
        var done = true;
        var id = "";
        foreach (var kv in meta.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = kv.IndexOf('=');
            if (eq <= 0) continue;
            var k = kv[..eq];
            var v = kv[(eq + 1)..];
            if (k == "p") kind = v;
            else if (k == "e") base64 = v == "1";
            else if (k == "d") done = v != "0";
            else if (k == "i") id = v;
        }
        if (kind is not ("title" or "body")) return null; // icons, buttons, queries and the rest are not shown
        // The id keys per-terminal state: a short clean token, or the piece is refused.
        if (id.Length > MaxNotifyIdChars || id.Any(c => char.IsControl(c) || IsBidiControl(c))) return null;
        if (base64)
        {
            try { payload = Encoding.UTF8.GetString(Convert.FromBase64String(payload)); }
            catch (FormatException) { return null; }
        }
        return new NotifyPart(id, kind, payload, done);
    }

    /// <summary>
    /// <c>SetUserVar=name=base64</c>. The name must look like an identifier; the value must be base64 of
    /// valid UTF-8, and is stripped of control and bidi characters and cut to <see cref="MaxUserVarValue"/>.
    /// Program-controlled text: shown, never acted on.
    /// </summary>
    private static Signal? ParseSetUserVar(string value)
    {
        var eq = value.IndexOf('=');
        if (eq <= 0) return null;
        var name = value[..eq];
        if (!IsUserVarName(name)) return null;
        string decoded;
        try
        {
            decoded = new UTF8Encoding(false, throwOnInvalidBytes: true)
                .GetString(Convert.FromBase64String(value[(eq + 1)..]));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { return null; }
        return new UserVar(name, Clean(decoded, MaxUserVarValue));
    }

    internal static bool IsUserVarName(string name)
    {
        if (name.Length is 0 or > MaxUserVarName) return false;
        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_')) return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')) return false;
        return true;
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

        if (rest.StartsWith("9;", StringComparison.Ordinal)) return ParseOsc99Cwd(rest[2..]);

        // Every other numbered 9;N[;...] is a ConEmu command, not text: 9;9;"path" is the working
        // directory a prompt reports (oh-my-posh, starship, Windows Terminal's shell integration),
        // sent on EVERY prompt, and was raised as a notification each time. 9;1..9;12 are ConEmu's
        // (sleep, message box, tab title, progress, wait, macro, run, env, cwd, ...). Same ambiguity
        // as 9;4: a notification whose text is a bare number then ';' is not told apart.
        if (IsConEmuCommand(rest)) return null;

        var text = Clean(rest, MaxTextChars);
        return text.Length == 0 ? null : new Notify("", text);
    }

    /// <summary>The longest working directory a shell report is taken with (Windows' long-path limit).</summary>
    internal const int MaxCwdChars = 32767;

    /// <summary>
    /// <c>OSC 7;file://host/path</c>: the path percent-decoded. A Windows drive path loses the URL's leading slash and
    /// takes Windows' separator: a URL spells <c>C:\x</c> as <c>C:/x</c>, and every other place the daemon learns a
    /// directory (the launch cwd, the OS, a ledger) spells it <c>C:\x</c>, so the two never compared equal.
    /// </summary>
    private static Signal? ParseOsc7(string rest)
    {
        if (!rest.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        var afterScheme = rest[7..];
        var slash = afterScheme.IndexOf('/');
        if (slash < 0) return null;
        var host = afterScheme[..slash];
        string path;
        try { path = Uri.UnescapeDataString(afterScheme[slash..]); }
        catch (Exception) { return null; }
        // file:///C:/Users/x — the drive is the path's first segment.
        if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':') path = path[1..].Replace('/', '\\');
        return CwdOf(path, host);
    }

    /// <summary><c>OSC 9;9;"C:\path"</c> (quotes optional): ConEmu's working-directory report.</summary>
    private static Signal? ParseOsc99Cwd(string arg)
    {
        var path = arg.Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        return CwdOf(path, null);
    }

    private static Signal? CwdOf(string path, string? host)
    {
        if (path.Length == 0 || path.Length > MaxCwdChars) return null;
        foreach (var ch in path) if (char.IsControl(ch)) return null;
        return new CwdReport(path, host);
    }

    /// <summary>
    /// Control characters removed (they would reach a toast / OS notification), and the bidi marks,
    /// embeddings, overrides and isolates with them (they make text read backwards, which can forge what
    /// a line appears to say), then cut to length.
    /// </summary>
    internal static string Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, max));
        foreach (var ch in text)
        {
            if (sb.Length >= max) break;
            if (char.IsControl(ch)) { if (ch is '\t' or '\n' or '\r') sb.Append(' '); continue; }
            if (IsBidiControl(ch)) continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    /// <summary>LRM, RLM, ALM, and the embedding/override (U+202A-202E) and isolate (U+2066-2069) controls.</summary>
    internal static bool IsBidiControl(char ch) =>
        ch is '\u200E' or '\u200F' or '\u061C' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}
