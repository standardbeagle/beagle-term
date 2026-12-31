using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The rules of "Open as chat panel": a Claude Code CLI the user runs in a terminal continues as a <c>/claude</c>
/// chat, in the same conversation (the reverse of <see cref="ClaudeTerminalHandovers"/>, which takes a chat to a
/// terminal and back). The daemon decides; the window only offers the action and opens the chat it is given.
///
/// <para>
/// One conversation can only have one live CLI: the terminal's CLI ends before the chat's starts. What it ends with it
/// is measured, not assumed (Claude Code 2.1.352, Dec 2026): ending it with SIGTERM — the same as <c>/exit</c> → "Exit
/// and stop tasks" — stops its background shells and subagents and interrupts a running tool call, and the transcript
/// is whole; <c>claude --resume</c> then continues with full context, but "Background Bash and monitor tasks aren't
/// restored" (Claude Code docs) — the resumed CLI only reads a note that they did not finish. SIGKILL would orphan them
/// instead, still running, and the resumed CLI wrongly believes them stopped; it is never used. "Move to background"
/// does not help either: the session moves to Claude's own daemon under a NEW id, background subagents are stopped,
/// and while it runs there every <c>--resume</c> of it (stream-json, the ACP adapter) is refused by the CLI.
/// So the rule is: never mid-turn, and background work is stopped only once the user has seen what it is and said so.
/// </para>
/// </summary>
internal static class ClaudeTerminalToChat
{
    /// <summary>The refusal reasons a window acts on (<c>data.reason</c>).</summary>
    internal static class Refusals
    {
        public const string NoConversation = "no-conversation";
        public const string TurnRunning = "turn-running";
        public const string NeedsInput = "needs-input";
        /// <summary>Background work would be stopped: the message says what, and <c>confirmStop</c> goes ahead.</summary>
        public const string BackgroundWork = "background-work";
        public const string StopTimedOut = "stop-timed-out";
        public const string Busy = "handover-busy";
        /// <summary>This host cannot end the CLI cleanly and prove it exited (no /proc: Windows, macOS; a root daemon).</summary>
        public const string UnsupportedHost = "unsupported-host";
    }

    /// <summary>
    /// Whether this host can do the switch at all. It must be able to see the terminal's claude and tell when it is gone,
    /// or it would start a second CLI on a conversation the first still runs; and ending it must be the CLI's own clean
    /// exit (SIGTERM). A Windows process has no such signal — a hard kill is the SIGKILL case, which orphans its
    /// background work — and the inspector reads <c>/proc</c>, which says "gone" for every pid where there is none.
    /// Null: go ahead.
    /// </summary>
    internal static (string Reason, string Message)? HostCheck(IResumeProcessInspector inspector) =>
        inspector.Supported ? null
            : (Refusals.UnsupportedHost,
                "This host cannot end Claude in the terminal and see it exit, so it cannot open it as a chat. "
                + "Exit Claude there (/exit), then resume the conversation with /claude --resume <session id>.");

    /// <summary>
    /// Whether the terminal's CLI may be ended now. Null: go ahead. <paramref name="state"/> and
    /// <paramref name="background"/> are the daemon's own activity verdict for the terminal (hooks first, the screen
    /// standing in); <paramref name="inBackground"/> means the turn is over and only background work keeps it working.
    /// </summary>
    internal static (string Reason, string Message)? Check(string? state, bool inBackground,
        ActivityClassifier.BackgroundWork? background, bool confirmStop)
    {
        if (state == ActivityClassifier.NeedsInput)
            return (Refusals.NeedsInput, "Claude is waiting for your answer in the terminal. Answer it there first.");
        if (state == ActivityClassifier.Working && !inBackground)
            return (Refusals.TurnRunning,
                "Claude is answering in the terminal. Wait for the turn to end (or stop it there), then open it as a chat panel.");
        if (background is { Any: true } work && !confirmStop)
            return (Refusals.BackgroundWork, BackgroundMessage(work));
        return null;
    }

    /// <summary>What the confirmation says will be stopped, named as the agent reported it.</summary>
    internal static string BackgroundMessage(ActivityClassifier.BackgroundWork work)
    {
        var sb = new StringBuilder("Claude still has background work running: ").Append(work.Phrase()).Append('.');
        foreach (var agent in work.Subagents)
            sb.Append("\n• subagent ").Append(agent.Kind).Append(agent.Doing is { Length: > 0 } d ? " — " + d : "");
        sb.Append("\nOpening it as a chat panel ends Claude in the terminal, which stops all of it. ")
          .Append("The chat continues the conversation, but the stopped work does not come back.");
        return sb.ToString();
    }

    /// <summary>
    /// The stream-json protocol a <c>/claude</c> chat speaks — the twin of the window's <c>CLAUDE_STREAM_JSON_ARGS</c>
    /// (claude-pty.ts). A chat started here is opened by that window, so the two must stay alike.
    /// </summary>
    internal static readonly string[] StreamJsonArgs =
    [
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--verbose",
        "--include-partial-messages",
        "--permission-prompt-tool", "stdio",
        "--print",
    ];

    /// <summary>
    /// The chat's command line from the terminal's resume record (<c>claude &lt;the user's flags&gt; --resume &lt;id&gt;</c>):
    /// the stream-json protocol, the user's own flags, the conversation. Null when it is not claude or the id is not one.
    /// </summary>
    internal static IReadOnlyList<string>? ChatArgv(IReadOnlyList<string> terminalArgv, string sessionId)
    {
        if (terminalArgv.Count == 0 || !ClaudeResumeArgv.IsClaude(terminalArgv[0])) return null;
        var argv = new List<string> { terminalArgv[0] };
        argv.AddRange(StreamJsonArgs);
        // An interactive CLI's own protocol flags (unlikely, but a record could carry them) must not be doubled.
        for (var i = 1; i < terminalArgv.Count; i++)
        {
            var a = terminalArgv[i];
            if (a is "--print" or "-p" or "--verbose" or "--include-partial-messages") continue;
            if (a is "--input-format" or "--output-format" or "--permission-prompt-tool") { i++; continue; }
            argv.Add(a);
        }
        return ClaudeResumeArgv.Build(argv, sessionId, keepPrint: true);
    }

    /// <summary>The largest tail of a Claude transcript read back into a chat.</summary>
    internal const long MaxSeedBytes = 8L * 1024 * 1024;

    /// <summary>Claude Code's config directory for a process: its <c>CLAUDE_CONFIG_DIR</c>, else <c>~/.claude</c>.</summary>
    internal static string ConfigDirOf(IReadOnlyDictionary<string, string> environment, string home) =>
        environment.TryGetValue("CLAUDE_CONFIG_DIR", out var dir) && Path.IsPathFullyQualified(dir) ? dir
            : Path.Combine(environment.TryGetValue("HOME", out var h) && Path.IsPathFullyQualified(h) ? h : home, ".claude");

    /// <summary>A process's environment from <c>/proc/&lt;pid&gt;/environ</c>; empty when it cannot be read.</summary>
    internal static IReadOnlyDictionary<string, string> EnvironmentOf(int pid)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!OperatingSystem.IsLinux()) return env;
        try
        {
            var raw = File.ReadAllBytes($"/proc/{pid}/environ");
            foreach (var entry in Encoding.UTF8.GetString(raw).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = entry.IndexOf('=');
                if (eq > 0) env[entry[..eq]] = entry[(eq + 1)..];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return env;
    }

    /// <summary>The last <see cref="MaxSeedBytes"/> of a transcript, as whole lines.</summary>
    internal static IEnumerable<string> ReadTail(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var skipFirst = false;
        if (stream.Length > MaxSeedBytes)
        {
            stream.Seek(-MaxSeedBytes, SeekOrigin.End);
            skipFirst = true;
        }
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = new List<string>();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (skipFirst) { skipFirst = false; continue; }
            lines.Add(line);
        }
        return lines;
    }

    /// <summary>The field a seeded line carries: the window shows a seeded user prompt as the user's message.</summary>
    internal const string SeedMarker = "beagleterm_seed";

    /// <summary>
    /// The conversation so far as the chat's stream would have carried it: one stream-json line per message of the
    /// main thread (<c>{"type":"user"|"assistant","message":…,"session_id":…}</c>), so the chat renders it as it renders
    /// its own replay. Subagent threads, meta entries, the summary a compaction leaves and the CLI's bookkeeping lines are left out; so is a user entry
    /// that is only the CLI's own wrapping (a slash command's output, a task notification).
    /// </summary>
    internal static List<byte[]> SeedFrom(IEnumerable<string> transcriptLines, string sessionId)
    {
        var seed = new List<byte[]>();
        foreach (var line in transcriptLines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? entry;
            try { entry = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { continue; }
            if (entry is null) continue;
            var type = (string?)entry["type"];
            if (type is not ("user" or "assistant")) continue;
            if (entry["isSidechain"] is JsonValue side && side.TryGetValue<bool>(out var s) && s) continue;
            if (entry["isMeta"] is JsonValue meta && meta.TryGetValue<bool>(out var m) && m) continue;
            if (entry["isCompactSummary"] is JsonValue summary && summary.TryGetValue<bool>(out var c) && c) continue;
            if (entry["message"] is not JsonObject message) continue;
            if (type == "user" && IsCliWrapping(message)) continue;
            var outLine = new JsonObject
            {
                ["type"] = type,
                ["message"] = message.DeepClone(),
                ["parent_tool_use_id"] = null,
                ["session_id"] = sessionId,
                [SeedMarker] = true,
            };
            if ((string?)entry["uuid"] is { } uuid) outLine["uuid"] = uuid;
            // When it was written. A chat without it would show every old message at the time it was resumed.
            if (entry["timestamp"] is JsonValue at && at.TryGetValue<string>(out var written)) outLine["timestamp"] = written;
            seed.Add(Encoding.UTF8.GetBytes(outLine.ToJsonString() + "\n"));
        }
        return seed;
    }

    /// <summary>What the user wrote, as a line of the chat's stream (see <see cref="SeedMarker"/>).</summary>
    internal static byte[] PromptLine(string text, DateTimeOffset at) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject { ["role"] = "user", ["content"] = text },
        ["parent_tool_use_id"] = null,
        ["uuid"] = Guid.NewGuid().ToString(),
        ["timestamp"] = at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        [SeedMarker] = true,
    }.ToJsonString() + "\n");

    /// <summary>The type of the line that says what the user answered.</summary>
    internal const string AnswerType = "beagleterm_answer";

    /// <summary>
    /// The user's answer in a message on its way to the CLI, as a line of the chat's stream: what was allowed or refused, or the
    /// answers to its questions. Without the tool's input, which the question in front of it has. Null when the bytes hold none.
    /// </summary>
    internal static byte[]? AnswerIn(ReadOnlySpan<byte> input, DateTimeOffset at)
    {
        if (input.IndexOf("\"control_response\""u8) < 0) return null;
        try
        {
            if (JsonNode.Parse(input) is not JsonObject message || (string?)message["type"] != "control_response"
                || message["response"] is not JsonObject { } reply || (string?)reply["request_id"] is not { } request
                || reply["response"] is not JsonObject { } said || (string?)said["behavior"] is not { } behavior) return null;
            var line = new JsonObject
            {
                ["type"] = AnswerType, ["uuid"] = Guid.NewGuid().ToString(),
                ["timestamp"] = at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                ["request_id"] = request, ["behavior"] = behavior,
            };
            if (said["message"] is JsonValue why) line["message"] = why.DeepClone();
            if ((said["updatedInput"] as JsonObject)?["answers"] is JsonObject answers) line["answers"] = answers.DeepClone();
            return Encoding.UTF8.GetBytes(line.ToJsonString() + "\n");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>The prompt in a message on its way to the CLI; null when the bytes hold none.</summary>
    internal static string? PromptIn(byte[] input)
    {
        try
        {
            using var message = JsonDocument.Parse(input);
            return message.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("message", out var said) ? UserText(said) : null;
        }
        catch (JsonException) { return null; }
    }

    private static readonly string[] CliWrappers =
        ["<command-name>", "<command-message>", "<local-command-stdout>", "<local-command-stderr>", "<task-notification>",
         "<local-command-caveat>", "<bash-input>", "<bash-stdout>", "<bash-stderr>"];

    private static bool IsCliWrapping(JsonObject message) =>
        message["content"] switch
        {
            JsonValue v when v.TryGetValue<string>(out var str) => str,
            JsonArray a when a.Count > 0 && a[0] is JsonObject first && (string?)first["type"] == "text" => (string?)first["text"],
            _ => null,
        } is { } text && IsCliWrapping(text);

    private static bool IsCliWrapping(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        foreach (var wrapper in CliWrappers)
            if (trimmed.StartsWith(wrapper, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>What the user wrote in one transcript <c>message</c>; null when it holds none of it (a tool's result, the CLI's own wrapping).</summary>
    internal static string? UserText(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
                if (block.ValueKind == JsonValueKind.Object && block.TryGetProperty("type", out var type) && type.ValueEquals("text")
                    && block.TryGetProperty("text", out var said)) { content = said; break; }
        }
        return content.ValueKind == JsonValueKind.String && content.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            && !IsCliWrapping(text) ? text : null;
    }
}
