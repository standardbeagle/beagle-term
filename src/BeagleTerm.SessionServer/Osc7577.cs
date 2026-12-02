using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// OSC 7577, program resume (https://www.superlogical.com/rex/docs/build/program-resume): a program
/// tells its terminal how to start it again — <c>ESC ] 7577 ; pid=…:time=…:argv=b64,b64[:cwd=b64]:mac=hex ST</c>,
/// or <c>…:clear=1:mac=…</c> to withdraw. The MAC is <c>sha256(body-before-":mac=" + ":" + token)</c>,
/// where the token is a per-terminal secret the terminal put in the program's environment
/// (<see cref="TokenEnvVar"/>). Untrusted output (a <c>cat</c>ed file, a remote host) cannot forge a
/// report because it does not know the token.
///
/// <para>
/// This file is the wire half: framing raw PTY bytes (<see cref="Osc7577Framer"/> — a report split across
/// read chunks still frames), authenticating a body, and validating its fields strictly. What a report
/// DOES — owner checks, the record, persistence — is <see cref="ProgramResumeTracker"/>'s. A report is
/// never a launch: nothing here runs anything.
/// </para>
///
/// <para>
/// Two outcomes, as the spec names them: a report is <b>ignored</b> (null from <see cref="Authenticate"/>)
/// when it fails the MAC or time check or was not received whole — it changes nothing; it is
/// <b>rejected</b> (a <see cref="Report"/> whose <see cref="Report.Action"/> is null) when it authenticated
/// but does not validate — and a rejection removes that owner's record.
/// </para>
/// </summary>
internal static class Osc7577
{
    public const string TokenEnvVar = "OSC7577_TOKEN";

    /// <summary>The largest whole sequence kept, opener and terminator included (the spec's minimum is 2048).</summary>
    public const int Limit = 8192;
    public const int MaxArgs = 64;
    /// <summary>The time window either side of the daemon's clock, in seconds (the spec's SHOULD).</summary>
    public const long WindowSeconds = 60;

    internal static ReadOnlySpan<byte> Open => "\u001b]7577;"u8;

    private static readonly string[] KnownKeys = ["pid", "time", "mac", "argv", "cwd", "clear", "need"];

    internal abstract record Action;
    internal sealed record Clear : Action;
    internal sealed record Set(IReadOnlyList<string> Argv, string? Cwd) : Action;

    /// <param name="Action">Null: authenticated but invalid — a rejection.</param>
    internal sealed record Report(int Pid, long Time, Action? Action);

    /// <summary>A fresh token: 32 random bytes as unpadded base64url (43 chars of <c>[A-Za-z0-9_-]</c>).</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The MAC of <paramref name="body"/> (everything before <c>:mac=</c>) under <paramref name="token"/>.</summary>
    internal static string Mac(ReadOnlySpan<byte> body, string token)
    {
        var input = new byte[body.Length + 1 + Encoding.UTF8.GetByteCount(token)];
        body.CopyTo(input);
        input[body.Length] = (byte)':';
        Encoding.UTF8.GetBytes(token, input.AsSpan(body.Length + 1));
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    /// <summary>
    /// Authenticates one framed body (no opener, no terminator) against <paramref name="token"/> at
    /// <paramref name="nowSeconds"/>. Null = ignored. The MAC is checked before anything is decoded.
    /// </summary>
    public static Report? Authenticate(ReadOnlySpan<byte> body, string token, long nowSeconds)
    {
        const int suffixLength = 5 + 64; // ":mac=" + 64 hex
        if (body.Length < suffixLength || string.IsNullOrEmpty(token)) return null;
        var signed = body[..^suffixLength];
        var suffix = body[^suffixLength..];
        if (!suffix[..5].SequenceEqual(":mac="u8)) return null;
        Span<byte> expected = stackalloc byte[64];
        Encoding.ASCII.GetBytes(Mac(signed, token), expected);
        if (!CryptographicOperations.FixedTimeEquals(suffix[5..], expected)) return null;

        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(signed); }
        catch (ArgumentException) { return null; }

        if (Envelope(text, "time") is not { } timeText || !TryNumber(timeText, out var time)) return null;
        if (Math.Abs(nowSeconds - time) > WindowSeconds) return null;
        if (Envelope(text, "pid") is not { } pidText || !TryNumber(pidText, out var pid) || pid > int.MaxValue) return null;
        return new Report((int)pid, time, Parse(text));
    }

    /// <summary>A key's value when every occurrence agrees, else null (a duplicate is rejected later, in <see cref="Parse"/>).</summary>
    private static string? Envelope(string body, string key)
    {
        string? found = null;
        foreach (var pair in body.Split(':'))
        {
            if (pair.Length <= key.Length || pair[key.Length] != '=' || !pair.StartsWith(key, StringComparison.Ordinal)) continue;
            var value = pair[(key.Length + 1)..];
            if (found is not null && found != value) return null;
            found = value;
        }
        return found;
    }

    /// <summary><c>[1-9][0-9]*</c> that fits a long.</summary>
    private static bool TryNumber(string s, out long value)
    {
        value = 0;
        if (s.Length == 0 || s[0] is < '1' or > '9') return false;
        foreach (var c in s) if (c is < '0' or > '9') return false;
        return long.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValueChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ',' or '+' or '/' or '=' or '-';

    /// <summary>The fields of an authenticated body (mac stripped), or null when it must be rejected.</summary>
    internal static Action? Parse(string body)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { "mac" };
        IReadOnlyList<string>? argv = null;
        string? cwd = null;
        var clear = false;
        foreach (var pair in body.Split(':'))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) return null;
            var key = pair[..eq];
            var value = pair[(eq + 1)..];
            if (!key.All(char.IsAsciiLetterLower) || !seen.Add(key) || !value.All(IsValueChar)) return null;
            switch (key)
            {
                case "argv":
                {
                    var parts = value.Split(',');
                    if (parts.Length > MaxArgs) return null;
                    var args = new List<string>(parts.Length);
                    foreach (var part in parts)
                    {
                        if (Decode(part) is not { } arg) return null;
                        args.Add(arg);
                    }
                    if (!IsCommand(args[0])) return null;
                    argv = args;
                    break;
                }
                case "cwd":
                    if (Decode(value) is not { } dir || !IsAbsolute(dir)) return null;
                    cwd = dir;
                    break;
                case "clear":
                    if (value != "1") return null;
                    clear = true;
                    break;
                case "need":
                    // A key we do not implement is a reason to reject, never to guess.
                    if (!value.Split(',').All(k => KnownKeys.Contains(k))) return null;
                    break;
            }
        }
        return (clear, argv) switch
        {
            (true, null) => new Clear(),
            (false, { } a) => new Set(a, cwd),
            _ => null,
        };
    }

    /// <summary>
    /// Standard base64 of UTF-8, padding optional but exact when present, canonical (no stray trailing
    /// bits), and free of C0, DEL and C1 controls once decoded. Null when any of that fails.
    /// </summary>
    internal static string? Decode(string text)
    {
        if (text.Length % 4 == 1) return null;
        foreach (var c in text)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')) return null;
        var padded = text.Length % 4 == 0 ? text : text + new string('=', 4 - text.Length % 4);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(padded); }
        catch (FormatException) { return null; }
        var canonical = Convert.ToBase64String(bytes);
        if (text != canonical && text != canonical.TrimEnd('=')) return null;
        string decoded;
        try { decoded = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (ArgumentException) { return null; }
        return decoded.Any(char.IsControl) ? null : decoded;
    }

    /// <summary>A POSIX absolute path. The feature is only offered by daemons on Linux (see <see cref="ProgramResumeTracker"/>).</summary>
    internal static bool IsAbsolute(string path) => path.StartsWith('/');

    /// <summary>An absolute path, or a bare command name: no separator, not an option, not <c>.</c>/<c>..</c>.</summary>
    internal static bool IsCommand(string text) =>
        IsAbsolute(text)
        || (text.Length > 0 && text[0] != '-' && text is not ("." or "..") && !text.Contains('/') && !text.Contains('\\'));
}

/// <summary>
/// Finds OSC 7577 sequences in a raw PTY byte stream, across read-chunk boundaries, and hands back each
/// whole body. Terminated by BEL or ST (<c>ESC \</c>); a CAN/SUB, a new escape, or an over-long body
/// discards it — a report that was cut short or too large for <see cref="Osc7577.Limit"/> is never
/// seen. Other OSC, DCS, SOS, PM and APC strings are skipped whole, so a <c>7577;</c> inside one of
/// them is not mistaken for a report. Not thread-safe: one per PTY, fed from its read loop.
/// </summary>
internal sealed class Osc7577Framer
{
    private enum State { Ground, Escape, EscapeInBody, Osc, Body, DiscardSt, DiscardBel }

    private State _state = State.Ground;
    private int _oscIndex;
    private readonly List<byte> _body = new();

    public List<byte[]> Feed(ReadOnlySpan<byte> bytes)
    {
        var open = Osc7577.Open;
        var reports = new List<byte[]>();
        var i = 0;
        while (i < bytes.Length)
        {
            if (_state == State.Ground)
            {
                var esc = bytes[i..].IndexOf((byte)0x1b);
                if (esc < 0) break;
                i += esc;
            }
            var b = bytes[i++];
            var state = _state;

            if ((state == State.EscapeInBody && b == (byte)'\\') || (state == State.Body && b == 0x07))
            {
                var terminator = b == 0x07 ? 1 : 2;
                if (open.Length + _body.Count + terminator <= Osc7577.Limit) reports.Add(_body.ToArray());
                _body.Clear();
                _state = State.Ground;
                continue;
            }
            if (state is State.Escape or State.EscapeInBody || b is 0x07 or 0x18 or 0x1a) _body.Clear();

            if (b == 0x1b) { _state = state == State.Body ? State.EscapeInBody : State.Escape; continue; }
            if (state is State.Escape or State.EscapeInBody)
            {
                _state = b switch
                {
                    (byte)']' => State.Osc,
                    (byte)'P' or (byte)'X' or (byte)'^' or (byte)'_' => State.DiscardSt,
                    _ => State.Ground,
                };
                _oscIndex = 2;
                continue;
            }
            if (state == State.Ground || b is 0x18 or 0x1a) { _state = State.Ground; continue; }
            if (state == State.DiscardSt) continue; // DCS/SOS/PM/APC end only with ST, never BEL
            if (b == 0x07) { _state = State.Ground; continue; }
            if (state == State.Osc && b == open[_oscIndex])
            {
                _oscIndex++;
                _state = _oscIndex == open.Length ? State.Body : State.Osc;
                continue;
            }
            if (state == State.Body && open.Length + _body.Count + 1 < Osc7577.Limit)
            {
                _body.Add(b);
                continue;
            }
            _state = State.DiscardBel;
        }
        return reports;
    }
}
