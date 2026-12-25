using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The resume command BeagleTerm synthesises for a Claude Code conversation when the program did not
/// report one itself (OSC 7577): <c>claude &lt;the flags it ran with&gt; --resume &lt;session id&gt;</c>.
///
/// <para>
/// One rule, held by two implementations — this one (the daemon: a <c>/claude</c> pipes chat, and a
/// terminal whose argv names its conversation) and bctl's Claude Code SessionStart hook
/// (<c>claudeResumeArgv</c>, which reports the same command over OSC 7577) — and pinned for both by
/// <c>tests/fixtures/claude-resume-vectors.json</c>. Change the rule, the vectors and both together.
/// </para>
/// <para>
/// The flags the user chose come back and nothing else: <c>--dangerously-skip-permissions</c> is in the
/// result only because it was in the original. What chose a conversation goes (it is replaced by the
/// one that is resumed), and so does a prompt or subcommand — a resume must not send the first prompt
/// again. <c>-p</c> is kept only for a pipes chat, whose stream-json protocol it is part of.
/// </para>
/// </summary>
internal static class ClaudeResumeArgv
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "--model", "--permission-mode", "--fallback-model", "--output-format", "--input-format", "--max-turns",
        "--append-system-prompt", "--system-prompt", "--system-prompt-file", "--append-system-prompt-file",
        "--settings", "--setting-sources", "--agents", "--agent", "--permission-prompt-tool", "--max-budget-usd",
        "--json-schema", "--debug-file",
    };

    private static readonly HashSet<string> VariadicOptions = new(StringComparer.Ordinal)
    {
        "--add-dir", "--allowedTools", "--allowed-tools", "--disallowedTools", "--disallowed-tools",
        "--mcp-config", "--plugin-dir", "--betas", "--tools",
    };

    /// <summary>The program name of <paramref name="argv0"/>: basename, lowercased, without <c>.exe</c>.</summary>
    internal static string ProgramName(string argv0)
    {
        var slash = argv0.LastIndexOfAny(['/', '\\']);
        var name = (slash >= 0 ? argv0[(slash + 1)..] : argv0).ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    internal static bool IsClaude(string? argv0) => !string.IsNullOrEmpty(argv0) && ProgramName(argv0) == "claude";

    private static bool IsAbsolute(string path) =>
        path.StartsWith('/') || path.StartsWith(@"\\", StringComparison.Ordinal)
        || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    /// <summary>
    /// <c>claude … --resume <paramref name="sessionId"/></c> from the argv claude ran with (program first),
    /// or null when it is not claude or the id is not a UUID.
    /// </summary>
    internal static IReadOnlyList<string>? Build(IReadOnlyList<string> argv, string? sessionId, bool keepPrint)
    {
        if (!ClaudeTurnTail.IsUuid(sessionId) || UserFlags(argv, keepPrint) is not { } result) return null;
        result.Add("--resume");
        result.Add(sessionId!);
        return result;
    }

    /// <summary>
    /// The program and the flags the user chose, without what names a conversation, a prompt or a subcommand: the
    /// command for another conversation set up the same way. Null when it is not claude.
    /// </summary>
    internal static List<string>? UserFlags(IReadOnlyList<string> argv, bool keepPrint)
    {
        if (argv.Count == 0 || !IsClaude(argv[0])) return null;
        var program = argv[0];
        if (!IsAbsolute(program) && program.IndexOfAny(['/', '\\']) >= 0) program = "claude";
        var result = new List<string> { program };
        for (var i = 1; i < argv.Count; i++)
        {
            var a = argv[i];
            if (a == "--") break;
            if (!a.StartsWith('-')) continue; // a prompt or subcommand
            if (a is "--continue" or "-c" or "--fork-session") continue;
            if (a.StartsWith("--resume=", StringComparison.Ordinal) || a.StartsWith("--session-id=", StringComparison.Ordinal)) continue;
            if (a is "--resume" or "-r" or "--session-id")
            {
                if (i + 1 < argv.Count && !argv[i + 1].StartsWith('-')) i++;
                continue;
            }
            if (a is "-p" or "--print")
            {
                if (keepPrint) result.Add(a);
                continue;
            }
            result.Add(a);
            if (ValueOptions.Contains(a))
            {
                if (i + 1 < argv.Count) result.Add(argv[++i]);
            }
            else if (VariadicOptions.Contains(a))
            {
                while (i + 1 < argv.Count && !argv[i + 1].StartsWith('-')) result.Add(argv[++i]);
            }
        }
        return result;
    }

    /// <summary>
    /// The record for a terminal whose argv already names its conversation (<c>--resume &lt;id&gt;</c>,
    /// <c>--session-id &lt;id&gt;</c>): the same conversation, with the same flags. Null otherwise — the
    /// newest conversation of a directory (<c>--continue</c>, a bare <c>claude</c>) is never guessed here;
    /// the SessionStart hook reports the real id. A fork (<c>--fork-session</c>) names the conversation it copies, not
    /// its own: that one is never recorded, only the id a fork was given with <c>--session-id</c>.
    /// </summary>
    internal static ResumeCommand? ForNamedSession(IReadOnlyList<string> argv, string? cwd)
    {
        var id = OwnSessionId(argv);
        return id is not null && Build(argv, id, keepPrint: false) is { } resume
            ? new ResumeCommand(resume, cwd) { Synthesized = true }
            : null;
    }

    /// <summary>The conversation this argv runs in, not one it only copies; null when it does not say.</summary>
    internal static string? OwnSessionId(IReadOnlyList<string> argv) =>
        argv.TakeWhile(a => a != "--").Contains("--fork-session", StringComparer.Ordinal)
            ? GivenSessionId(argv) : ClaudeTurnTail.FromArgv(argv)?.SessionId;

    private static string? GivenSessionId(IReadOnlyList<string> argv)
    {
        for (var i = 1; i < argv.Count && argv[i] != "--"; i++)
        {
            if (argv[i].StartsWith("--session-id=", StringComparison.Ordinal)) return argv[i]["--session-id=".Length..];
            if (argv[i] == "--session-id" && i + 1 < argv.Count) return argv[i + 1];
        }
        return null;
    }
}

/// <summary>
/// Finds the conversation id of a <c>/claude</c> pipes chat in its stream-json output: the
/// <c>{"type":"system","subtype":"init","session_id":…}</c> line the CLI writes when it starts. Reads
/// at most <see cref="MaxBytes"/> of the stream and lines of at most <see cref="MaxLineBytes"/>; reports
/// once per distinct id (a <c>/clear</c> starts a new conversation and announces it).
/// </summary>
internal sealed class ClaudeInitScanner(Action<string> onSessionId)
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal const int MaxLineBytes = 64 * 1024;

    private readonly List<byte> _line = new();
    private long _seen;
    private bool _overlong;
    private string? _last;

    public void Feed(ReadOnlySpan<byte> chunk)
    {
        if (_seen >= MaxBytes) return;
        _seen += chunk.Length;
        foreach (var b in chunk)
        {
            if (b == (byte)'\n')
            {
                if (!_overlong) Inspect();
                _line.Clear();
                _overlong = false;
                continue;
            }
            if (_overlong) continue;
            if (_line.Count >= MaxLineBytes) { _overlong = true; _line.Clear(); continue; }
            _line.Add(b);
        }
    }

    private void Inspect()
    {
        // Cheap prefilter: only an init line is parsed.
        if (_line.Count < 20 || _line[0] != (byte)'{') return;
        var bytes = _line.ToArray();
        if (bytes.AsSpan().IndexOf("\"init\""u8) < 0) return;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "system"
                || !root.TryGetProperty("subtype", out var sub) || sub.ValueKind != JsonValueKind.String || sub.GetString() != "init"
                || !root.TryGetProperty("session_id", out var sid) || sid.ValueKind != JsonValueKind.String) return;
            var id = sid.GetString();
            if (!ClaudeTurnTail.IsUuid(id) || id == _last) return;
            _last = id;
            onSessionId(id!);
        }
        catch (JsonException) { }
    }

    /// <summary>Output is missing here: what follows may be the middle of another line.</summary>
    internal void LosePlace()
    {
        _line.Clear();
        _overlong = true;
    }

    /// <summary>The scanner's state for a live upgrade: the partial line, how much it has read, and the id it last saw.</summary>
    internal HandedClaudeInit ExportForHandover() =>
        new(_overlong ? null : Convert.ToBase64String(_line.ToArray()), _seen, _overlong, _last);

    /// <summary>Carries on from <see cref="ExportForHandover"/>; announces nothing (the record is already on disk).</summary>
    internal void RestoreFromHandover(HandedClaudeInit state)
    {
        _line.Clear();
        _overlong = state.Overlong;
        if (!_overlong && state.Line is { } b64)
        {
            var bytes = Convert.FromBase64String(b64);
            if (bytes.Length >= MaxLineBytes) _overlong = true;
            else _line.AddRange(bytes);
        }
        _seen = Math.Max(0, state.Seen);
        _last = ClaudeTurnTail.IsUuid(state.SessionId) ? state.SessionId : null;
    }

    /// <summary>The conversation id the CLI named, or null before its init line.</summary>
    internal string? SessionId => _last;

    /// <summary>For tests: the bytes of one stream-json line.</summary>
    internal static byte[] Line(string json) => Encoding.UTF8.GetBytes(json + "\n");
}

/// <summary>A <see cref="ClaudeInitScanner"/> as a live upgrade carries it (base64 partial line).</summary>
internal sealed record HandedClaudeInit(string? Line, long Seen, bool Overlong, string? SessionId);
