using System.Buffers;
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
        "--model", "--effort", "--permission-mode", "--fallback-model", "--output-format", "--input-format", "--max-turns",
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
/// <c>{"type":"system","subtype":"init","session_id":…}</c> line the CLI writes at each turn. Reports once per distinct
/// id (a <c>/clear</c> starts a new conversation and announces it, however late in the chat).
/// <para>
/// The line also lists every tool, command, skill and plugin, so it has no useful upper bound: with many plugins it is over
/// 64 KB. The id stands before those lists, so a line longer than <see cref="MaxHeadBytes"/> is read from its head and
/// the rest is skipped. A chat whose id is missed cannot be resumed, and every upgrade of the session server asks about it.
/// </para>
/// </summary>
internal sealed class ClaudeInitScanner(Action<string> onSessionId)
{
    internal const int MaxHeadBytes = 64 * 1024;

    private readonly ArrayBufferWriter<byte> _line = new();
    private bool _overlong;
    private string? _last;

    public void Feed(ReadOnlySpan<byte> chunk)
    {
        while (!chunk.IsEmpty)
        {
            var newline = chunk.IndexOf((byte)'\n');
            var part = newline < 0 ? chunk : chunk[..newline];
            if (!_overlong)
            {
                var room = MaxHeadBytes - _line.WrittenCount;
                _line.Write(part[..Math.Min(part.Length, room)]);
                if (part.Length > room)
                {
                    Inspect(whole: false);
                    LosePlace();
                }
            }
            if (newline < 0) return;
            if (!_overlong) Inspect(whole: true);
            _line.ResetWrittenCount();
            _overlong = false;
            chunk = chunk[(newline + 1)..];
        }
    }

    private void Inspect(bool whole)
    {
        // Cheap prefilter: only an init line is parsed.
        var line = _line.WrittenSpan;
        if (line.Length < 20 || line[0] != (byte)'{' || line.IndexOf("\"init\""u8) < 0) return;
        if (SessionIdOf(line, whole) is not { } id || !ClaudeTurnTail.IsUuid(id) || id == _last) return;
        _last = id;
        onSessionId(id);
    }

    /// <summary>
    /// The <c>session_id</c> of an init line, or null for any other. Only top-level fields count: a tool's output can carry the
    /// same words. Of a line that is not <paramref name="whole"/>, what its head says.
    /// </summary>
    private static string? SessionIdOf(ReadOnlySpan<byte> line, bool whole)
    {
        string? type = null, subtype = null, id = null;
        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: whole, state: default);
            if (!reader.Read()) return null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                if (!reader.Read()) break;
                var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                switch (name)
                {
                    case "type": type = value; break;
                    case "subtype": subtype = value; break;
                    case "session_id": id = value; break;
                }
                if (!reader.TrySkip()) break;
            }
        }
        catch (JsonException) { return null; }
        return type == "system" && subtype == "init" ? id : null;
    }

    /// <summary>Output is missing here: what follows may be the middle of another line.</summary>
    internal void LosePlace()
    {
        _line.ResetWrittenCount();
        _overlong = true;
    }

    /// <summary>The scanner's state for a live upgrade: the partial line and the id it last saw.</summary>
    internal HandedClaudeInit ExportForHandover() =>
        new(_overlong ? null : Convert.ToBase64String(_line.WrittenSpan), _overlong, _last);

    /// <summary>Carries on from <see cref="ExportForHandover"/>; announces nothing (the record is already on disk).</summary>
    internal void RestoreFromHandover(HandedClaudeInit state)
    {
        _line.ResetWrittenCount();
        _overlong = state.Overlong;
        if (!_overlong && state.Line is { } b64)
        {
            var bytes = Convert.FromBase64String(b64);
            if (bytes.Length > MaxHeadBytes) _overlong = true;
            else _line.Write(bytes);
        }
        _last = ClaudeTurnTail.IsUuid(state.SessionId) ? state.SessionId : null;
    }

    /// <summary>The conversation id the CLI named, or null before its init line.</summary>
    internal string? SessionId => _last;

    /// <summary>For tests: the bytes of one stream-json line.</summary>
    internal static byte[] Line(string json) => Encoding.UTF8.GetBytes(json + "\n");
}

/// <summary>A <see cref="ClaudeInitScanner"/> as a live upgrade carries it (base64 partial line).</summary>
internal sealed record HandedClaudeInit(string? Line, bool Overlong, string? SessionId);
