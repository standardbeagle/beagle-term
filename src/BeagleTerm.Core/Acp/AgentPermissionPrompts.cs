using System.Collections.Concurrent;
using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>What the user (or the session's end) decided about one tool permission request.</summary>
public enum AgentPermissionDecision
{
    /// <summary>The user allowed this one call.</summary>
    Approve,
    /// <summary>The user refused this one call; the turn goes on without it.</summary>
    Deny,
    /// <summary>The user refused the call AND stopped the turn.</summary>
    Cancel,
    /// <summary>
    /// Nobody can answer any more — the session was killed, shut down, aborted or disposed. A
    /// denial: an unanswered request is never an approval.
    /// </summary>
    Released,
}

/// <summary>
/// How a Copilot session answers the SDK's tool permission requests. <see cref="Ask"/> is the
/// default and the only safe one; <see cref="ApproveAll"/> exists only as a deliberate choice made
/// at create time (<c>permissionMode: "approveAll"</c>) and is never inferred.
/// </summary>
public enum AgentPermissionMode
{
    Ask,
    ApproveAll,
}

/// <summary>One pending permission request, as shown to the user. Bounded, display-only text.</summary>
public sealed record AgentPermissionPrompt(
    string RequestId,
    string Kind,
    string? ToolCallId,
    string Title,
    string? Detail,
    string? Intention);

/// <summary>
/// The pending tool permission requests of ONE agent session, SDK-agnostic so the daemon
/// (<c>CopilotRpcHandler</c>) and the GUI's no-bridge fallback (<c>CopilotService</c>) share one
/// rule set: a request waits for an explicit answer to its own id; nothing else — a replayed
/// transcript, a reattach, a client disconnect — answers it; and ending the session releases
/// every waiting request as a denial.
///
/// <para>
/// This replaced an <c>OnPermissionRequest</c> that returned <c>Approved</c> for every request, so
/// any shell command, file write or URL fetch the model chose ran without the user seeing it.
/// </para>
/// </summary>
public sealed class AgentPermissionPrompts
{
    /// <summary>Upper bound on any one display string carried to the client.</summary>
    internal const int MaxFieldChars = 4000;

    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private volatile bool _released;
    private long _sequence;

    private sealed record Pending(long Seq, AgentPermissionPrompt Prompt, TaskCompletionSource<AgentPermissionDecision> Decision);

    /// <summary>
    /// Opens a request and returns its prompt and the task that completes with the decision. A
    /// session already released resolves at once as <see cref="AgentPermissionDecision.Released"/>:
    /// a request the SDK raises while the session is ending must not wait for a user who can no
    /// longer answer.
    /// </summary>
    public (AgentPermissionPrompt Prompt, Task<AgentPermissionDecision> Decision) Open(
        string? kind, string? toolCallId, IReadOnlyDictionary<string, object>? extensionData)
    {
        var prompt = Describe("perm-" + Guid.NewGuid().ToString("N"), kind, toolCallId, extensionData);
        var tcs = new TaskCompletionSource<AgentPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[prompt.RequestId] = new Pending(Interlocked.Increment(ref _sequence), prompt, tcs);
        // Checked after insertion so a ReleaseAll racing this Open cannot miss the entry.
        if (_released && _pending.TryRemove(prompt.RequestId, out var raced))
            raced.Decision.TrySetResult(AgentPermissionDecision.Released);
        return (prompt, tcs.Task);
    }

    /// <summary>
    /// Answers the request <paramref name="requestId"/>. False when nothing with that id is
    /// waiting — already answered, released, or never asked — so a caller can say so rather
    /// than report a click that decided nothing.
    /// </summary>
    public bool Respond(string requestId, AgentPermissionDecision decision)
    {
        if (decision == AgentPermissionDecision.Released) return false; // only ReleaseAll releases
        return _pending.TryRemove(requestId, out var pending) && pending.Decision.TrySetResult(decision);
    }

    /// <summary>
    /// Resolves every waiting request as <see cref="AgentPermissionDecision.Released"/>. With
    /// <paramref name="final"/> (the session is ending), later <see cref="Open"/> calls resolve at
    /// once too; without it (an aborted turn) the session can ask again on its next turn.
    /// </summary>
    public int ReleaseAll(bool final = true)
    {
        if (final) _released = true;
        var count = 0;
        foreach (var id in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(id, out var pending) && pending.Decision.TrySetResult(AgentPermissionDecision.Released))
                count++;
        }
        return count;
    }

    /// <summary>The requests still waiting, oldest first — what an attach re-presents.</summary>
    public IReadOnlyList<AgentPermissionPrompt> Snapshot() =>
        _pending.Values.OrderBy(p => p.Seq).Select(p => p.Prompt).ToArray();

    public bool HasPending => !_pending.IsEmpty;

    /// <summary>Parses a client's answer. Only the three a user can give; never "released".</summary>
    public static bool TryParseDecision(string? value, out AgentPermissionDecision decision)
    {
        switch (value)
        {
            case "approve": decision = AgentPermissionDecision.Approve; return true;
            case "deny": decision = AgentPermissionDecision.Deny; return true;
            case "cancel": decision = AgentPermissionDecision.Cancel; return true;
            default: decision = default; return false;
        }
    }

    /// <summary>
    /// Parses a create-time permission mode. Absent, empty or anything unrecognised is
    /// <see cref="AgentPermissionMode.Ask"/>: only the exact opt-in grants unrestricted approval.
    /// </summary>
    public static AgentPermissionMode ParseMode(string? value) =>
        string.Equals(value, "approveAll", StringComparison.Ordinal) ? AgentPermissionMode.ApproveAll : AgentPermissionMode.Ask;

    public static string WireName(AgentPermissionDecision decision) => decision switch
    {
        AgentPermissionDecision.Approve => "approve",
        AgentPermissionDecision.Deny => "deny",
        AgentPermissionDecision.Cancel => "cancel",
        _ => "released",
    };

    /// <summary>The wire shape of a prompt, shared by the request notification and the attach summary.</summary>
    public static object ToPayload(string sessionId, AgentPermissionPrompt prompt) => new
    {
        sessionId,
        requestId = prompt.RequestId,
        kind = prompt.Kind,
        toolCallId = prompt.ToolCallId,
        title = prompt.Title,
        detail = prompt.Detail,
        intention = prompt.Intention,
    };

    /// <summary>
    /// Builds the display text for a Copilot CLI permission request from its kind and the
    /// kind-specific fields the SDK keeps in <c>ExtensionData</c> (<c>fullCommandText</c> for a
    /// shell command, <c>fileName</c> for a write, <c>path</c> for a read, <c>url</c>,
    /// <c>serverName</c>/<c>toolName</c> for MCP). Every field is bounded.
    /// </summary>
    internal static AgentPermissionPrompt Describe(
        string requestId, string? kind, string? toolCallId, IReadOnlyDictionary<string, object>? data)
    {
        kind = string.IsNullOrWhiteSpace(kind) ? "unknown" : Bound(kind)!;
        string? Field(string name) => data is not null && data.TryGetValue(name, out var v) ? Bound(Text(v)) : null;

        var (title, detail) = kind switch
        {
            "shell" => ("Run a shell command", Field("fullCommandText")),
            "write" => ("Write a file", Field("fileName") ?? Field("path")),
            "read" => ("Read a file", Field("path") ?? Field("fileName")),
            "url" => ("Fetch a URL", Field("url")),
            "mcp" => ("Use an MCP tool", Join(Field("serverName"), Field("toolTitle") ?? Field("toolName"))),
            "custom-tool" => ("Run a tool", Field("toolName")),
            _ => ($"Permission requested ({kind})", Field("toolName") ?? Field("path") ?? Field("url")),
        };
        return new AgentPermissionPrompt(requestId, kind, Bound(toolCallId), title, detail, Field("intention"));

        static string? Join(string? a, string? b) =>
            a is null ? b : b is null ? a : Bound($"{a}: {b}");
    }

    private static string? Text(object? value) => value switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement e => e.GetRawText(),
        _ => value.ToString(),
    };

    private static string? Bound(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        return value.Length <= MaxFieldChars ? value : value[..MaxFieldChars] + "…";
    }
}
