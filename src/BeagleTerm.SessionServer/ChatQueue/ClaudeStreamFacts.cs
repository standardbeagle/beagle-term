using System.Buffers;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>What one stream-json line of a <c>/claude</c> chat says that its prompt queue needs to know.</summary>
internal enum ClaudeFactKind
{
    /// <summary>CLI → host <c>{"type":"system","subtype":"init","session_id":…}</c>: the conversation it runs.</summary>
    Init,
    /// <summary>CLI → host <c>control_request</c> <c>can_use_tool</c>: a permission prompt or a question, by request id.</summary>
    PermissionAsked,
    /// <summary>CLI → host <c>control_cancel_request</c>: a prompt withdrawn (an interrupt voided it).</summary>
    PermissionWithdrawn,
    /// <summary><c>control_response</c>, by request id. Host → CLI: a prompt answered. CLI → host: the CLI's answer to
    /// the host's own request (<c>initialize</c>, a setting).</summary>
    Answered,
    /// <summary>Host → CLI <c>control_request</c> <c>interrupt</c>: Stop.</summary>
    Interrupt,
    /// <summary>CLI → host <c>{"type":"result","result":…}</c>: a turn's end, with the agent's last message when it has one.</summary>
    Result,
    /// <summary>CLI → host <c>{"type":"system","subtype":"status","permissionMode":…}</c>: the mode it is in now.</summary>
    ModeChanged,
    /// <summary>Host → CLI <c>control_request</c> <c>set_model</c> or <c>apply_flag_settings</c>; the detail is the request itself.</summary>
    SettingAsked,
    /// <summary>Host → CLI <c>{"type":"user"}</c>: a message of the user's; its text blocks. Read from input only: the CLI's
    /// own <c>user</c> lines are tool results.</summary>
    Prompt,
    /// <summary>CLI → host <c>{"type":"assistant"}</c> of the conversation itself (no subagent's): its text blocks. The detail is
    /// <see cref="ClaudeStreamFacts.FromTheCli"/> where the CLI answered by itself, a command it does not have say.</summary>
    Said,
    /// <summary>The same line without text, but with a call: Claude does something.</summary>
    Acted,
    /// <summary>The CLI's own message in place of an answer: its words, with its <c>error</c> as the detail.</summary>
    Refused,
    /// <summary>CLI → host <c>rate_limit_event</c>: the limit's status, with its end in Unix milliseconds as the detail.</summary>
    Limit,
}

/// <summary>One fact: its kind and the id it carries (a session id or a request id; null for an interrupt), or the text of a result, a prompt or an answer.</summary>
/// <param name="Detail">An init's or a status's permission mode, a setting's request, or <c>error</c> for a request that was refused; else as its kind says.</param>
internal readonly record struct ClaudeFact(ClaudeFactKind Kind, string? Id, string? Detail = null);

/// <summary>
/// Reads the facts out of one line of the <c>/claude</c> stream-json control protocol (the shapes are documented,
/// as verified against the CLI, in the frontend's <c>claude-messages.ts</c>). Only TOP-LEVEL fields are read, plus
/// one level into <c>request</c> / <c>response</c>: a tool's output can carry any of these words in a nested value,
/// and is never read as the record's own. Anything it does not recognise is no fact.
/// </summary>
internal static class ClaudeStreamFacts
{
    /// <summary>The detail of a <see cref="ClaudeFactKind.Prompt"/> that has more than text, a picture say.</summary>
    internal const string MoreThanText = "more";
    /// <summary>The detail of a <see cref="ClaudeFactKind.Said"/> that no model said, and the name the CLI gives as its model.</summary>
    internal const string FromTheCli = "<synthetic>";

    /// <summary>The fact <paramref name="line"/> (no newline) states, or null.</summary>
    /// <param name="input">The line goes to the CLI, not from it.</param>
    public static ClaudeFact? Read(ReadOnlySpan<byte> line, bool input = false)
    {
        if (!line.IsEmpty && line[^1] == (byte)'\r') line = line[..^1];
        var brace = line.IndexOf((byte)'{');
        if (brace < 0) return null;
        line = line[brace..];
        // Cheap prefilter: every fact's line names one of these words; most lines (tool results, partial text) name none.
        if (line.IndexOf("\"control_"u8) < 0 && line.IndexOf("\"init\""u8) < 0 && line.IndexOf("\"result\""u8) < 0
            && line.IndexOf("\"permissionMode\""u8) < 0 && line.IndexOf("\"rate_limit_event\""u8) < 0 && line.IndexOf(input ? "\"user\""u8 : "\"assistant\""u8) < 0) return null;

        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            string? type = null, subtype = null, sessionId = null, requestId = null, innerSubtype = null, innerRequestId = null, result = null, mode = null, inner = null, text = null, error = null, limit = null, limitEnd = null;
            bool subagent = false, more = false, cli = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) return null;
                var name = reader.GetString();
                if (!reader.Read()) return null;
                switch (name)
                {
                    case "type": type = StringOrNull(ref reader); break;
                    case "subtype": subtype = StringOrNull(ref reader); break;
                    case "session_id": sessionId = StringOrNull(ref reader); break;
                    case "request_id": requestId = StringOrNull(ref reader); break;
                    case "result": result = StringOrNull(ref reader); break;
                    case "parent_tool_use_id": subagent = StringOrNull(ref reader) is not null; break;
                    case "message" when reader.TokenType == JsonTokenType.StartObject: text = ReadText(ref reader, out more, out cli); break;
                    case "error": error = StringOrNull(ref reader); break;
                    case "rate_limit_info" when reader.TokenType == JsonTokenType.StartObject: ReadLimit(ref reader, out limit, out limitEnd); break;
                    case "permissionMode": mode = StringOrNull(ref reader); break;
                    case "request" or "response" when reader.TokenType == JsonTokenType.StartObject:
                        var start = (int)reader.TokenStartIndex;
                        ReadInner(ref reader, out innerSubtype, out innerRequestId);
                        if (innerSubtype is "set_model" or "apply_flag_settings")
                            inner = System.Text.Encoding.UTF8.GetString(line[start..(int)reader.BytesConsumed]);
                        break;
                    default: reader.Skip(); break;
                }
            }

            return type switch
            {
                "system" when subtype == "init" && !string.IsNullOrEmpty(sessionId) => new ClaudeFact(ClaudeFactKind.Init, sessionId, mode),
                "system" when subtype == "status" && !string.IsNullOrEmpty(mode) => new ClaudeFact(ClaudeFactKind.ModeChanged, null, mode),
                "control_request" when innerSubtype == "can_use_tool" && !string.IsNullOrEmpty(requestId)
                    => new ClaudeFact(ClaudeFactKind.PermissionAsked, requestId),
                "control_request" when innerSubtype == "interrupt" => new ClaudeFact(ClaudeFactKind.Interrupt, requestId),
                "control_request" when inner is not null && !string.IsNullOrEmpty(requestId)
                    => new ClaudeFact(ClaudeFactKind.SettingAsked, requestId, inner),
                "control_cancel_request" when !string.IsNullOrEmpty(requestId) => new ClaudeFact(ClaudeFactKind.PermissionWithdrawn, requestId),
                "control_response" when !string.IsNullOrEmpty(innerRequestId) => new ClaudeFact(ClaudeFactKind.Answered, innerRequestId,
                    innerSubtype == "error" ? innerSubtype : null),
                "result" => new ClaudeFact(ClaudeFactKind.Result, result),
                "rate_limit_event" when !input && limit is not null => new ClaudeFact(ClaudeFactKind.Limit, limit, limitEnd),
                "user" when input && (more || !string.IsNullOrWhiteSpace(text)) => new ClaudeFact(ClaudeFactKind.Prompt, text ?? "", more ? MoreThanText : null),
                "assistant" when !input && !subagent && !string.IsNullOrEmpty(error) => new ClaudeFact(ClaudeFactKind.Refused, text ?? "", error),
                "assistant" when !input && !subagent && !string.IsNullOrWhiteSpace(text) => new ClaudeFact(ClaudeFactKind.Said, text, cli ? FromTheCli : null),
                "assistant" when !input && !subagent && more => new ClaudeFact(ClaudeFactKind.Acted, null),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? StringOrNull(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString();
        reader.Skip();
        return null;
    }

    /// <summary>The text of the message object the reader is on: its <c>content</c> string, or its text blocks. Leaves it on its end.</summary>
    /// <param name="more">It has blocks that say something else: a call, a picture. Thinking is none.</param>
    /// <param name="cli">The CLI itself wrote it.</param>
    private static string? ReadText(ref Utf8JsonReader reader, out bool more, out bool cli)
    {
        more = cli = false;
        string? text = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var content = reader.ValueTextEquals("content"u8);
            var model = reader.ValueTextEquals("model"u8);
            if (!reader.Read()) throw new JsonException();
            if (model) { cli = StringOrNull(ref reader) == FromTheCli; continue; }
            if (!content || reader.TokenType is not (JsonTokenType.String or JsonTokenType.StartArray)) { reader.Skip(); continue; }
            if (reader.TokenType == JsonTokenType.String) { text = reader.GetString(); continue; }
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
                string? type = null, block = null;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var name = reader.GetString();
                    if (!reader.Read()) throw new JsonException();
                    if (name == "type") type = StringOrNull(ref reader);
                    else if (name == "text") block = StringOrNull(ref reader);
                    else reader.Skip();
                }
                if (type is not (null or "text" or "thinking" or "redacted_thinking")) more = true;
                if (type == "text" && block is not null) text = text is null ? block : text + "\n" + block;
            }
        }
        return text;
    }

    /// <summary>The <c>status</c> of the limit the reader is on, and its end, which the CLI gives in seconds; leaves it on its end.</summary>
    private static void ReadLimit(ref Utf8JsonReader reader, out string? status, out string? end)
    {
        (status, end) = (null, null);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            if (!reader.Read()) throw new JsonException();
            if (name == "status") status = StringOrNull(ref reader);
            else if (name == "resetsAt" && reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var at) && at is > 0 and < 100_000_000_000_000)
                end = (at < 1_000_000_000_000 ? at * 1000 : at).ToString(System.Globalization.CultureInfo.InvariantCulture);
            else reader.Skip();
        }
    }

    /// <summary><c>subtype</c> and <c>request_id</c> of the object the reader is on; leaves it on its end.</summary>
    private static void ReadInner(ref Utf8JsonReader reader, out string? subtype, out string? requestId)
    {
        subtype = null;
        requestId = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            var name = reader.GetString();
            if (!reader.Read()) throw new JsonException();
            if (name == "subtype") subtype = StringOrNull(ref reader);
            else if (name == "request_id") requestId = StringOrNull(ref reader);
            else reader.Skip();
        }
    }

    /// <summary>The facts in <paramref name="input"/>, a write to the CLI's stdin, in order. A last line without its newline counts when it is complete JSON.</summary>
    public static List<ClaudeFact> ReadInput(ReadOnlySpan<byte> input)
    {
        var facts = new List<ClaudeFact>();
        while (!input.IsEmpty)
        {
            var newline = input.IndexOf((byte)'\n');
            var line = newline < 0 ? input : input[..newline];
            if (line.Length <= ClaudeStreamWatcher.MaxLineBytes && Read(line, input: true) is { } fact) facts.Add(fact);
            if (newline < 0) break;
            input = input[(newline + 1)..];
        }
        return facts;
    }
}

/// <summary>
/// Assembles a <c>/claude</c> chat's stdout into lines and hands each one's fact to <paramref name="onFact"/>. Fed
/// from the read loop (<see cref="ManagedProcess.StreamWatcher"/>), on the loop's own buffer, outside the ring's
/// lock; a line longer than <see cref="MaxLineBytes"/> is skipped whole (a permission prompt that large goes
/// unseen: the queue then does not pause for it, and a turn still cannot end while it is open). Never throws.
/// </summary>
internal sealed class ClaudeStreamWatcher(Action<ClaudeFact> onFact, bool startMidStream = false)
{
    internal const int MaxLineBytes = 1024 * 1024;

    private readonly System.Buffers.ArrayBufferWriter<byte> _tail = new();
    private bool _discarding = startMidStream;

    /// <summary>The partial line it holds and whether it skips the rest of one: the next session server's goes on from here.</summary>
    internal (byte[] Tail, bool Discarding) ExportForHandover() => (_tail.WrittenSpan.ToArray(), _discarding);

    internal void RestoreFromHandover(byte[] tail, bool discarding)
    {
        _tail.Clear();
        _discarding = discarding || tail.Length > MaxLineBytes;
        if (!_discarding) _tail.Write(tail);
    }

    /// <summary>Output is missing here: what follows may be the middle of another line.</summary>
    internal void LosePlace() => RestoreFromHandover([], discarding: true);

    public void Feed(ReadOnlySpan<byte> chunk)
    {
        try
        {
            while (!chunk.IsEmpty)
            {
                var newline = chunk.IndexOf((byte)'\n');
                if (newline < 0)
                {
                    if (_discarding) return;
                    if ((long)_tail.WrittenCount + chunk.Length > MaxLineBytes)
                    {
                        _tail.Clear();
                        _discarding = true;
                        return;
                    }
                    _tail.Write(chunk);
                    return;
                }

                var segment = chunk[..newline];
                chunk = chunk[(newline + 1)..];
                if (_discarding)
                {
                    _discarding = false;
                    continue;
                }
                if (_tail.WrittenCount > 0)
                {
                    if ((long)_tail.WrittenCount + segment.Length <= MaxLineBytes)
                    {
                        _tail.Write(segment);
                        Judge(_tail.WrittenSpan);
                    }
                    _tail.Clear();
                }
                else if (segment.Length <= MaxLineBytes)
                {
                    Judge(segment);
                }
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"[queue] claude stream watcher: {ex.GetType().Name}");
        }
    }

    private void Judge(ReadOnlySpan<byte> line)
    {
        if (ClaudeStreamFacts.Read(line) is { } fact) onFact(fact);
    }
}
