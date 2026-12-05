using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer;

/// <summary>What a Claude Code conversation's last turn was doing when the daemon that ran it went away.</summary>
internal enum TurnAtCut
{
    /// <summary>Nothing the reader recognises: never auto-continued.</summary>
    Unknown,
    /// <summary>The model owed an answer: the last entry is the user's prompt, a tool result, or an unanswered tool call.</summary>
    Open,
    /// <summary>The model finished its turn (<c>end_turn</c>).</summary>
    Ended,
    /// <summary>The turn ended on an API error Claude Code recorded (<c>isApiErrorMessage</c>).</summary>
    EndedError,
    /// <summary>The user interrupted it (<c>[Request interrupted by user…]</c>).</summary>
    UserInterrupted,
}

/// <summary>
/// Reads the tail of a Claude Code conversation file and says whether its turn was open at the cut
/// (docs: web-client design, "Auto-continue"). Claude Code's JSONL is not a stable interface, so the
/// parser is small, the rules are pinned by fixtures (<c>ClaudeTurnTailTests</c>), and anything it does not
/// recognise is <see cref="TurnAtCut.Unknown"/>, which means "don't send".
///
/// <para>
/// Containment is <see cref="ClaudeSessionDirectory"/>'s: a session id is held to a UUID before it becomes
/// part of a path, no reparse point is followed (project directory or file), the file must be a direct child
/// of a direct child of the projects root, and the read is bounded (<see cref="MaxTailBytes"/>, the END of
/// the file). The conversation's text is never logged.
/// </para>
/// </summary>
internal static class ClaudeTurnTail
{
    /// <summary>How much of the end of a conversation file is read.</summary>
    internal const int MaxTailBytes = 256 * 1024;

    /// <summary>The most entries looked at from the end before giving up (unknown).</summary>
    internal const int MaxEntries = 400;

    /// <summary>The most files a <c>--continue</c> lookup considers in one project directory.</summary>
    internal const int MaxFilesConsidered = 5000;

    private static readonly Regex Uuid = new(
        "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
        RegexOptions.CultureInvariant);

    internal static bool IsUuid(string? s) => s is not null && Uuid.IsMatch(s);

    /// <summary>Which conversation a <c>claude</c> command line resumes: a named session, the directory's newest, or none.</summary>
    internal sealed record SessionRef(string? SessionId, bool Continue);

    /// <summary>
    /// The conversation <paramref name="argv"/> (program first) resumes: <c>--resume/-r &lt;uuid&gt;</c>,
    /// <c>--resume=&lt;uuid&gt;</c>, <c>--session-id &lt;uuid&gt;</c>, or <c>--continue/-c</c>. Null for anything
    /// that is not claude, or names no conversation.
    /// </summary>
    internal static SessionRef? FromArgv(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0 || ActivityClassifier.ProgramName(argv[0])?.ToLowerInvariant() != "claude") return null;
        var cont = false;
        for (var i = 1; i < argv.Count; i++)
        {
            var a = argv[i];
            if (a == "--") break;
            string? value = null;
            if (a is "--resume" or "-r" or "--session-id") value = i + 1 < argv.Count ? argv[i + 1] : null;
            else if (a.StartsWith("--resume=", StringComparison.Ordinal)) value = a["--resume=".Length..];
            else if (a.StartsWith("--session-id=", StringComparison.Ordinal)) value = a["--session-id=".Length..];
            else if (a is "--continue" or "-c") cont = true;
            if (value is not null) return IsUuid(value) ? new SessionRef(value, false) : null;
        }
        return cont ? new SessionRef(null, true) : null;
    }

    /// <summary>
    /// The turn state of the conversation <paramref name="session"/> names, read under <paramref name="projectsRoot"/>.
    /// A <c>--continue</c> reads the newest conversation of <paramref name="cwd"/> written no later than
    /// <paramref name="notAfterUtc"/> (the spawn: a file newer than that is the resumed program's own, not the cut's).
    /// Never throws for what the filesystem holds. <paramref name="sessionId"/> is the conversation read, when one was.
    /// </summary>
    internal static TurnAtCut Read(string projectsRoot, SessionRef session, string? cwd, DateTime notAfterUtc, out string? sessionId)
    {
        sessionId = null;
        try
        {
            var root = new DirectoryInfo(Path.GetFullPath(projectsRoot));
            if (!root.Exists) return TurnAtCut.Unknown;
            var file = session.SessionId is { } id ? FindById(root, id) : FindNewest(root, cwd, notAfterUtc);
            if (file is null) return TurnAtCut.Unknown;
            sessionId = Path.GetFileNameWithoutExtension(file.Name);
            return Classify(ReadTail(file.FullName, out var fromStart), fromStart);
        }
        catch (Exception ex) when (IsFilesystemError(ex))
        {
            return TurnAtCut.Unknown;
        }
    }

    private static FileInfo? FindById(DirectoryInfo root, string sessionId)
    {
        if (!IsUuid(sessionId)) return null;
        // Claude Code names its files by the lowercase id; an argv may spell it in either case, and
        // a case-sensitive filesystem would miss the file.
        string[] names = sessionId == sessionId.ToLowerInvariant() ? [sessionId] : [sessionId, sessionId.ToLowerInvariant()];
        foreach (var project in root.EnumerateDirectories())
        {
            if ((project.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var name in names)
            {
                var file = new FileInfo(Path.Combine(project.FullName, name + ".jsonl"));
                if (Contained(root, project, file)) return file;
            }
        }
        return null;
    }

    private static FileInfo? FindNewest(DirectoryInfo root, string? cwd, DateTime notAfterUtc)
    {
        if (string.IsNullOrEmpty(cwd) || !Path.IsPathFullyQualified(cwd)) return null;
        var project = new DirectoryInfo(Path.Combine(root.FullName, ClaudeSessionDirectory.Encode(cwd)));
        if (!project.Exists || (project.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        FileInfo? newest = null;
        var seen = 0;
        foreach (var file in project.EnumerateFiles("*.jsonl"))
        {
            if (++seen > MaxFilesConsidered) break;
            if (!IsUuid(Path.GetFileNameWithoutExtension(file.Name)) || !Contained(root, project, file)) continue;
            if (file.LastWriteTimeUtc > notAfterUtc) continue;
            if (newest is null || file.LastWriteTimeUtc > newest.LastWriteTimeUtc) newest = file;
        }
        return newest;
    }

    /// <summary>The file exists, is no link, and is a direct child of a direct child of the root.</summary>
    private static bool Contained(DirectoryInfo root, DirectoryInfo project, FileInfo file)
    {
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var rootPath = Path.TrimEndingDirectorySeparator(root.FullName);
        var projectPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.FullName));
        var full = Path.GetFullPath(file.FullName);
        return string.Equals(Path.GetDirectoryName(full), projectPath, PathComparison)
               && string.Equals(Path.GetDirectoryName(projectPath), rootPath, PathComparison);
    }

    private static byte[] ReadTail(string path, out bool fromStart)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, stream.Length - MaxTailBytes);
        fromStart = start == 0;
        stream.Seek(start, SeekOrigin.Begin);
        var bytes = new byte[(int)(stream.Length - start)];
        var read = 0;
        while (read < bytes.Length)
        {
            var n = stream.Read(bytes, read, bytes.Length - read);
            if (n == 0) break;
            read += n;
        }
        if (read < bytes.Length) Array.Resize(ref bytes, read);
        return bytes;
    }

    /// <summary>
    /// The turn state the last conversational entry of <paramref name="tail"/> says. <paramref name="fromStart"/>:
    /// the tail is the whole file (otherwise its first, cut-off line is dropped). A last line with no newline that
    /// does not parse is a write in progress and is skipped.
    /// </summary>
    internal static TurnAtCut Classify(ReadOnlySpan<byte> tail, bool fromStart)
    {
        if (!fromStart)
        {
            var first = tail.IndexOf((byte)'\n');
            tail = first < 0 ? [] : tail[(first + 1)..];
        }
        var entries = 0;
        while (tail.Length > 0 && entries < MaxEntries)
        {
            var end = tail.Length;
            while (end > 0 && tail[end - 1] is (byte)'\n' or (byte)'\r') end--;
            if (end == 0) break;
            var startOfLine = tail[..end].LastIndexOf((byte)'\n') + 1;
            var line = tail[startOfLine..end];
            tail = tail[..startOfLine];
            entries++;
            var verdict = ClassifyLine(line);
            if (verdict is { } v) return v;
        }
        return TurnAtCut.Unknown;
    }

    /// <summary>One entry's verdict, or null when it is not part of the conversation (skipped).</summary>
    private static TurnAtCut? ClassifyLine(ReadOnlySpan<byte> line)
    {
        JsonDocument doc;
        try
        {
            var reader = new Utf8JsonReader(line);
            doc = JsonDocument.ParseValue(ref reader);
        }
        catch (JsonException) { return null; }
        using (doc)
        {
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object) return null;
            if (IsTrue(e, "isSidechain") || IsTrue(e, "isMeta")) return null;
            var type = Str(e, "type");
            if (type == "assistant")
            {
                if (IsTrue(e, "isApiErrorMessage")) return TurnAtCut.EndedError;
                if (!e.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object) return TurnAtCut.Unknown;
                var blocks = Blocks(m);
                if (blocks.Contains("tool_use")) return TurnAtCut.Open;
                switch (Str(m, "stop_reason"))
                {
                    case "end_turn": return TurnAtCut.Ended;
                    case "tool_use": return TurnAtCut.Open;
                    case null when blocks.Count > 0 && blocks.All(b => b is "thinking" or "redacted_thinking"):
                        // Thinking is always followed by text or a tool call: the reply was cut mid-way.
                        return TurnAtCut.Open;
                    default: return TurnAtCut.Unknown;
                }
            }
            if (type == "user")
            {
                if (!e.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object
                    || !m.TryGetProperty("content", out var content)) return TurnAtCut.Unknown;
                if (content.ValueKind == JsonValueKind.String) return UserText(content.GetString());
                if (content.ValueKind != JsonValueKind.Array) return TurnAtCut.Unknown;
                var any = false;
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Object) continue;
                    any = true;
                    var text = Str(block, "type") switch
                    {
                        "text" => Str(block, "text"),
                        "tool_result" => block.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                            ? c.GetString() : null,
                        _ => null,
                    };
                    if (text is not null && text.StartsWith("[Request interrupted by user", StringComparison.Ordinal))
                        return TurnAtCut.UserInterrupted;
                    if (Str(block, "type") == "text" && UserText(text) == TurnAtCut.Unknown) return TurnAtCut.Unknown;
                }
                return any ? TurnAtCut.Open : TurnAtCut.Unknown;
            }
            // summary, system, file-history-snapshot, attachment, progress, …: not a turn.
            return null;
        }
    }

    /// <summary>A user prompt's text: an interruption, a local slash command's record (not a turn), or a prompt.</summary>
    private static TurnAtCut UserText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return TurnAtCut.Unknown;
        if (text.StartsWith("[Request interrupted by user", StringComparison.Ordinal)) return TurnAtCut.UserInterrupted;
        var t = text.TrimStart();
        if (t.StartsWith("<command-name>", StringComparison.Ordinal) || t.StartsWith("<command-message>", StringComparison.Ordinal)
            || t.StartsWith("<local-command-", StringComparison.Ordinal) || t.StartsWith("Caveat:", StringComparison.Ordinal))
            return TurnAtCut.Unknown;
        return TurnAtCut.Open;
    }

    private static List<string> Blocks(JsonElement message)
    {
        var list = new List<string>();
        if (message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array)
            foreach (var b in c.EnumerateArray())
                if (b.ValueKind == JsonValueKind.Object && Str(b, "type") is { } t) list.Add(t);
        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool IsTrue(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsFilesystemError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException
            or NotSupportedException;
}
