using System.Text.Json;

namespace BeagleTerm.Agents.Turns;

/// <summary>
/// /claude's half of the one point where the two chat adapters differ (design §4.6): one line of the
/// CLI's <c>--output-format stream-json</c> → the common turn-event calls on <see cref="ChatTurnFold"/>.
///
/// <para>
/// What it reads: an <c>assistant</c> message's <c>text</c> blocks (prose, keyed by the message id, so
/// the window's message for it can be named) and <c>tool_use</c> blocks (a call: its tool name typed
/// onto <see cref="ChatToolKinds"/>, its title and path read from its input); a <c>user</c> message's
/// <c>tool_result</c> blocks (the call ended; <c>is_error</c> failed it). A call made inside a Task
/// subagent carries <c>parent_tool_use_id</c>: it is a row under its parent and counts in the totals.
/// <c>thinking</c> blocks are not prose and are never read. Everything else is ignored.
/// </para>
/// <para>
/// The caller bounds the line (the pipes read loop's line assembler caps it); a line that is not JSON
/// changes nothing.
/// </para>
/// </summary>
public static class ClaudeTurnMapper
{
    /// <summary>What one line did to the fold.</summary>
    /// <param name="Changed">Something the fold line shows changed (a call started or ended).</param>
    /// <param name="SegmentKey">The text segment the line's prose went into, if it had any.</param>
    /// <param name="Result">A <c>result</c> line: the turn is over (the caller ends it with its outcome).</param>
    public readonly record struct Effect(bool Changed, string? SegmentKey, bool Result);

    public static Effect Apply(ChatTurnFold fold, ReadOnlySpan<byte> line)
    {
        JsonDocument doc;
        try
        {
            var brace = line.IndexOf((byte)'{');
            if (brace < 0) return default;
            doc = JsonDocument.Parse(line[brace..].ToArray());
        }
        catch (JsonException)
        {
            return default;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            switch (Str(root, "type"))
            {
                case "assistant":
                    return Assistant(fold, root);
                case "user":
                    return new Effect(ToolResults(fold, root), null, false);
                case "result":
                    return new Effect(false, null, true);
                default:
                    return default;
            }
        }
    }

    private static Effect Assistant(ChatTurnFold fold, JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return default;
        var messageId = Str(message, "id");
        var parent = Str(root, "parent_tool_use_id");
        var changed = false;
        string? segment = null;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            switch (Str(block, "type"))
            {
                // A subagent's prose is its own business: only its calls show, under its parent.
                case "text" when parent is null:
                    segment = fold.Text(Str(block, "text") ?? "", messageId) ?? segment;
                    break;
                case "tool_use":
                {
                    var id = Str(block, "id");
                    if (id is null) break;
                    var input = block.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
                    var (kind, title, path) = Describe(Str(block, "name") ?? "tool", input);
                    changed |= fold.ToolStarted(id, kind, title, path, ChatToolStatuses.InProgress, parent);
                    break;
                }
            }
        }
        return new Effect(changed, segment, false);
    }

    private static bool ToolResults(ChatTurnFold fold, JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return false;
        var changed = false;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || Str(block, "type") != "tool_result") continue;
            var id = Str(block, "tool_use_id");
            if (id is null) continue;
            var failed = block.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
            changed |= fold.ToolUpdated(id, failed ? ChatToolStatuses.Failed : ChatToolStatuses.Completed);
        }
        return changed;
    }

    /// <summary>A Claude Code tool, typed: its kind, a one-line title, and the file it touches.</summary>
    internal static (string Kind, string Title, string? Path) Describe(string name, JsonElement input)
    {
        string? In(string prop) => input.ValueKind == JsonValueKind.Object ? Str(input, prop) : null;
        switch (name)
        {
            case "Edit" or "MultiEdit" or "Write":
            {
                var path = In("file_path");
                return (ChatToolKinds.Edit, path ?? name, path);
            }
            case "NotebookEdit":
            {
                var path = In("notebook_path");
                return (ChatToolKinds.Edit, path ?? name, path);
            }
            case "Read":
            {
                var path = In("file_path");
                return (ChatToolKinds.Read, path ?? name, path);
            }
            case "Bash":
                return (ChatToolKinds.Execute, In("command") ?? In("description") ?? name, null);
            case "Grep" or "Glob":
                return (ChatToolKinds.Search, In("pattern") ?? name, In("path"));
            case "WebFetch":
                return (ChatToolKinds.Fetch, In("url") ?? name, null);
            case "WebSearch":
                return (ChatToolKinds.Fetch, In("query") ?? name, null);
            case "AskUserQuestion":
                return (ChatToolKinds.Question, FirstQuestion(input) ?? "Question", null);
            case "ExitPlanMode":
                return (ChatToolKinds.Plan, "Plan", null);
            case "Task" or "Agent":
                return (ChatToolKinds.Other, In("description") ?? name, null);
            case "TodoWrite":
                return (ChatToolKinds.Other, "Update the plan", null);
            default:
                return (ChatToolKinds.Other, name, null);
        }
    }

    private static string? FirstQuestion(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object
            || !input.TryGetProperty("questions", out var qs) || qs.ValueKind != JsonValueKind.Array) return null;
        foreach (var q in qs.EnumerateArray())
            if (q.ValueKind == JsonValueKind.Object && Str(q, "question") is { } text) return text;
        return null;
    }

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
