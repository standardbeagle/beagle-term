using System.Text.Json;
using BeagleTerm.Acp;

namespace BeagleTerm.Agents.Turns;

/// <summary>
/// ACP's half of the one point where the two chat adapters differ (design §4.6): one
/// <c>session/update</c> → the common turn-event calls on <see cref="ChatTurnFold"/>. Nothing after
/// this branches on the adapter.
///
/// <para>
/// Tool call updates are SPARSE and keyed by <c>toolCallId</c>: only changed fields are sent, so
/// they merge into the call (<see cref="ChatTurnFold.ToolUpdated"/>), never append a row. The kind
/// and the first location's path are read here — <c>AcpService</c> types tool events by title and
/// status only.
/// </para>
/// </summary>
public static class AcpTurnMapper
{
    /// <summary>
    /// Applies one update. Returns whether the fold changed in a way the window shows (a call
    /// started or changed, not streamed tool output or prose). <paramref name="segmentKey"/> is the
    /// text segment an <c>agent_message_chunk</c> went into.
    /// </summary>
    public static bool Apply(ChatTurnFold fold, string kind, JsonElement update, out string? segmentKey)
    {
        segmentKey = null;
        if (update.ValueKind != JsonValueKind.Object) return false;
        switch (kind)
        {
            case "agent_message_chunk" when !AcpSubagent.Said(update):
                segmentKey = fold.Text(TextOf(update));
                return false;
            case "tool_call":
            {
                var id = Str(update, "toolCallId");
                if (id is null) return false;
                return fold.ToolStarted(id, KindOf(update), TitleOf(update), PathOf(update), Str(update, "status"),
                    terminals: TerminalsOf(update)) | More(fold, id, update);
            }
            case "tool_call_update":
            {
                var id = Str(update, "toolCallId");
                if (id is null) return false;
                return fold.ToolUpdated(id, Str(update, "status"), TitleOf(update), KindOf(update), PathOf(update),
                    TerminalsOf(update)) | More(fold, id, update);
            }
            default:
                return false;
        }
    }

    /// <summary>What an update says of a call beyond its status: how its command ended, and what it has to do with subagents.</summary>
    private static bool More(ChatTurnFold fold, string id, JsonElement update)
    {
        if (Meta(update, "terminal_output_delta") is { } delta && Str(delta, "data") is { } printed) fold.Printed(id, printed);
        var changed = ExitCodeOf(update) is { } exit && fold.Exited(id, exit);
        if (AcpSubagent.Started(update) is { } started)
        {
            // What a later update leaves out is unchanged.
            var known = fold.CallOf(id)?.Subagent;
            changed |= fold.StartedSubagent(id, new ChatSubagent(started.Name ?? known?.Name, started.Task ?? known?.Task,
                started.Type ?? known?.Type, started.State ?? known?.State, started.AgentId ?? known?.AgentId));
        }
        // Its agent tells the subagent's state by that of the call, and need not repeat who it is.
        else if (fold.CallOf(id)?.Subagent is { State: not null, AgentId: null } open && ChatToolStatuses.Normalize(Str(update, "status")) is { } now)
            changed |= fold.StartedSubagent(id, open with { State = now });
        foreach (var (agentId, state) in AcpSubagent.States(update))
            if (fold.StarterOf(agentId) is { } starter && fold.CallOf(starter)?.Subagent is { } subagent)
                changed |= fold.StartedSubagent(starter, subagent with { State = state });
        if (AcpSubagent.Called(id, update)) changed |= fold.MadeBySubagent(id);
        return changed;
    }

    /// <summary>
    /// What an update brings to read under its call, or null. To be asked after <see cref="Apply"/>, which tells the fold
    /// what the call is. A call the user refused brought nothing: what its agent "prints" then is a word to the model.
    /// </summary>
    public static ChatCallResult? ResultOf(ChatTurnFold fold, string kind, JsonElement update)
    {
        if (kind is not ("tool_call" or "tool_call_update") || update.ValueKind != JsonValueKind.Object) return null;
        if (Str(update, "toolCallId") is not { } id || fold.CallOf(id) is not { } call || call.Status == ChatToolStatuses.Denied) return null;

        var over = !ChatToolStatuses.IsOpen(call.Status) && Str(update, "status") is not null;
        if (PlanOf(update) is { } plan) return over ? new ChatCallResult(id, Plan: ChatPlan.Of(plan)) : null;

        var changes = ChangesOf(update);
        if (changes is not null && !fold.IsNewChange(id, changes)) changes = null;
        string? output = null;
        long omitted = 0;
        // The text of a file that was read, or "saved" after an edit, is no news: only why it did not work.
        if (over && (call.Status == ChatToolStatuses.Failed || call.Kind is not (ChatToolKinds.Read or ChatToolKinds.Edit)))
        {
            var printed = fold.TakeOutput(id);
            if (printed is null && PrintedBy(update) is { Length: > 0 } text) (printed = new CallOutput()).Add(text);
            if (printed is { Any: true }) (output, omitted) = (printed.Text, printed.Omitted);
        }
        return output is null && changes is null ? null : new ChatCallResult(id, output, omitted, changes);
    }

    private static List<ChatFileChange>? ChangesOf(JsonElement update)
    {
        List<ChatFileChange>? changes = null;
        foreach (var item in Items(update, "content"))
        {
            if (Str(item, "type") != "diff" || Str(item, "path") is not { } path || Str(item, "newText") is not { } after) continue;
            if (changes?.Count >= ChatFileChange.MaxFiles) break;
            (changes ??= []).Add(ChatFileChange.Of(path, Str(item, "oldText"), after));
        }
        return changes;
    }

    /// <summary>The text a call ended with: in its content, or only in what the tool itself gave back.</summary>
    private static string? PrintedBy(JsonElement update)
    {
        var said = string.Join("\n", Items(update, "content").Where(i => Str(i, "type") == "content")
            .Select(i => i.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Object ? Str(c, "text") : null).OfType<string>());
        if (said.Length > 0) return said;
        if (!update.TryGetProperty("rawOutput", out var raw)) return null;
        return raw.ValueKind switch
        {
            JsonValueKind.String => raw.GetString(),
            JsonValueKind.Object => Str(raw, "output") ?? Str(raw, "error"),
            _ => null,
        };
    }

    /// <summary>
    /// How a command ended. ACP has no field for it, so each agent has its own place: agy <c>rawOutput.exit_code</c>,
    /// opencode <c>rawOutput.metadata.exit</c>, codex-acp <c>_meta.terminal_exit.exit_code</c>.
    /// </summary>
    private static int? ExitCodeOf(JsonElement update)
    {
        if (Meta(update, "terminal_exit") is { } exit) return Int(exit, "exit_code");
        if (!update.TryGetProperty("rawOutput", out var raw) || raw.ValueKind != JsonValueKind.Object) return null;
        return Int(raw, "exit_code") ?? (raw.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object ? Int(m, "exit") : null);
    }

    /// <summary>
    /// The plan a call hands over, or null. agy writes its plan as a file of its own and marks the call
    /// <c>ArtifactMetadata.RequestFeedback</c>: the one sign it gives that it waits for an answer.
    /// </summary>
    private static string? PlanOf(JsonElement update)
        => update.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object
            && raw.TryGetProperty("ArtifactMetadata", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("RequestFeedback", out var asks) && asks.ValueKind == JsonValueKind.True
            ? Str(raw, "Content") : null;

    private static string? KindOf(JsonElement update) => PlanOf(update) is not null ? ChatToolKinds.Plan : Str(update, "kind");

    /// <summary>A way up out of the project to a file: <c>../../../../home/…/plan.md</c> tells nobody where that is.</summary>
    private static readonly System.Text.RegularExpressions.Regex FarPath =
        new(@"(?:\.\.[/\\]){2,}(?:[^\s/\\]+[/\\])*", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The command of a call whose title does not tell it: codex-acp asks with "Run command", and nobody can approve that.
    /// </summary>
    private static string? UntoldCommand(JsonElement call)
    {
        if (!call.TryGetProperty("rawInput", out var raw) || raw.ValueKind != JsonValueKind.Object || Acp.AcpTerminalGrants.CommandOf(raw) is not { } named) return null;
        var shown = Acp.AcpTerminalCommandLine.Display(named.Command, named.Args);
        var title = Str(call, "title") ?? "";
        return string.IsNullOrWhiteSpace(shown) || Tells(title, shown) || (named.Args.Length == 0 && Tells(title, named.Command)) ? null : shown;
    }

    /// <summary>Whether <paramref name="command"/> stands in the title by itself: "Show it" does not tell <c>how</c>.</summary>
    private static bool Tells(string title, string command)
    {
        static bool Joins(char c) => char.IsLetterOrDigit(c) || "_-./\\".Contains(c);
        for (var at = title.IndexOf(command, StringComparison.Ordinal); at >= 0; at = title.IndexOf(command, at + 1, StringComparison.Ordinal))
            if ((at == 0 || !Joins(title[at - 1])) && (at + command.Length == title.Length || !Joins(title[at + command.Length]))) return true;
        return false;
    }

    /// <summary>
    /// What the user is asked about a call that names a command its title leaves out, or null when the title will do. The kind
    /// is the agent's own word, so one filed as a read is told too: behind its title, where the "command" may be an editor's.
    /// </summary>
    internal static string? TitleWithCommand(JsonElement call)
        => UntoldCommand(call) is not { } command ? null
            : Str(call, "kind") == "execute" || string.IsNullOrWhiteSpace(Str(call, "title")) ? command : $"{Str(call, "title")}: {command}";

    /// <summary>The agent's title, with such a path cut to its last part. The row has the whole path; a command is never cut.</summary>
    private static string? TitleOf(JsonElement update)
    {
        if (PlanOf(update) is not null) return "Plan";
        var title = Str(update, "title");
        if (Str(update, "kind") == "execute") return UntoldCommand(update) ?? title;
        return title is { Length: <= 4096 } ? FarPath.Replace(title, "…/") : title;
    }

    /// <summary>
    /// A <c>session/request_permission</c> (its request JSON as <c>AcpService</c> forwards it): the call
    /// it is about is blocked on the user, and is materialised from the request when the agent asked
    /// before announcing it. Returns whether the fold changed.
    /// </summary>
    public static bool ApplyPermission(ChatTurnFold fold, string requestJson)
    {
        string? request = null, id = null, kind = null, title = null, path = null;
        var refusals = new List<string>();
        var bySubagent = false;
        try
        {
            using var doc = JsonDocument.Parse(requestJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            request = Str(root, "requestId");
            foreach (var option in Items(root, "options"))
                if (Str(option, "kind") is "reject_once" or "reject_always" && Str(option, "optionId") is { } no) refusals.Add(no);
            if (root.TryGetProperty("toolCall", out var call) && call.ValueKind == JsonValueKind.Object)
            {
                id = Str(call, "toolCallId");
                kind = Str(call, "kind");
                title = TitleOf(call);
                path = PathOf(call);
                bySubagent = id is not null && AcpSubagent.Called(id, call);
            }
        }
        catch (JsonException) { }

        // Without an id nobody can answer it, and nothing will settle it.
        if (request is null) return false;
        var changed = id is { Length: > 0 } && fold.ToolStarted(id, kind, title, path);
        if (bySubagent) changed |= fold.MadeBySubagent(id!);
        return fold.AwaitUser(request, id, refusals) | changed;
    }

    private static string TextOf(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var c)) return "";
        return c.ValueKind switch
        {
            JsonValueKind.Object => Str(c, "text") ?? "",
            JsonValueKind.String => c.GetString() ?? "",
            _ => "",
        };
    }

    private static string? PathOf(JsonElement update)
    {
        foreach (var loc in Items(update, "locations"))
            if (Str(loc, "path") is { } path) return path;
        return null;
    }

    /// <summary>The terminals a call's content names (<c>{type: "terminal", terminalId}</c>), or null for none.</summary>
    private static List<string>? TerminalsOf(JsonElement update)
    {
        List<string>? ids = null;
        foreach (var item in Items(update, "content"))
            if (Str(item, "type") == "terminal" && Str(item, "terminalId") is { } id)
                (ids ??= []).Add(id);
        return ids;
    }

    /// <summary>The objects in a list; none when it is no list.</summary>
    private static IEnumerable<JsonElement> Items(JsonElement el, string name)
        => el.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object) : [];

    private static JsonElement? Meta(JsonElement update, string name)
        => update.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private static int? Int(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
