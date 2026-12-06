using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.App;

namespace BeagleTerm.Web;

/// <summary>
/// What a paired device may send and be sent (docs/design/web-client/W3-contract.md §3.1–3.2). Deny by default:
/// a type is allowed only when one of the device's scopes lists it, and the router's own gate
/// (<see cref="RouterGate"/>) is the union of every scope, so a type no scope names is refused twice over —
/// before the fallback handler (which takes <c>plugin:*</c>) could ever see it.
///
/// <list type="bullet">
/// <item><b>observe</b> (granted on approval): reads of what needs the user — desktop names and processes,
/// host state, prompt previews, surfaces, notices.</item>
/// <item><b>respond</b> (granted on approval): an agent's own question — surface actions and notice answers.
/// A surface the session server itself posted (its ids are under
/// <c>SurfaceRpcHandler.DaemonQuestionNamespace</c>: consent, overuse, auto-continue) is not an agent's
/// question; acting on it is an <b>approve</b> act.</item>
/// <item><b>approve</b> and <b>terminal</b>: empty in v1. Consent needs WebAuthn user verification and raw keys
/// need a per-target agent/shell check; until those land nothing can grant them.</item>
/// <item><b>never</b>: secrets, SSH credentials, files, settings, plugins, spawning, desktop shutdown and every
/// other layout write, server replace — none of it is on any list.</item>
/// </list>
/// </summary>
internal static partial class DeviceGate
{
    public const string Observe = "observe";
    public const string Respond = "respond";
    public const string Approve = "approve";
    public const string Terminal = "terminal";

    /// <summary>The session server's own questions (kept in step with <c>SurfaceRpcHandler.DaemonQuestionNamespace</c>).</summary>
    internal const string DaemonQuestionNamespace = "beagle-";

    // --- Remote hosts (W3-contract.md §3.3) ---------------------------------------------------------------------
    // Which of the user's WSL/SSH hosts the web host is attached to (attach-only: RemoteHostWatch). The reads and
    // answers a device sends to a remote host are the observe/respond types in Scopes, addressed with the host's route
    // id as `sessionManagerId`; nothing a remote host is sent is outside those lists.

    /// <summary>Observe: the remote hosts and their state.</summary>
    private static readonly string[] RemoteHostReads = ["hosts:list"];

    /// <summary>Pushed: the remote host list changed (one came online, went offline).</summary>
    private static readonly string[] RemoteHostPushes = ["hosts:changed"];

    // Declared before Scopes and Pushes: static fields initialize in order.
    // ------------------------------------------------------------------------------------------------------------

    public static readonly FrozenDictionary<string, FrozenSet<string>> Scopes = new Dictionary<string, FrozenSet<string>>
    {
        [Observe] = new[]
        {
            "rpc:cancel",
            "config:trace:subscribe",
            "desktop:list",
            "process:unplaced",
            "connections:list",
            "process:preview",
            "process:look",
            "process:listActivity",
            "surface:list", "surface:listArchive", "surface:getArchived",
            "notice:list", "notice:get", "post:list", "post:get", "project:list",
        }.Concat(RemoteHostReads).ToFrozenSet(StringComparer.Ordinal),
        [Respond] = new[]
        {
            "surface:action", "surface:dismiss",
            "notice:answer", "notice:action", "notice:dismiss", "notice:read",
            "post:answer", "post:action", "post:dismiss", "post:read",
        }.ToFrozenSet(StringComparer.Ordinal),
        [Approve] = FrozenSet<string>.Empty,
        [Terminal] = FrozenSet<string>.Empty,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The web host router's gate: every type any scope lists, and nothing else.</summary>
    public static MessageGate RouterGate { get; } = MessageGate.Allow(Scopes.Values.SelectMany(s => s));

    /// <summary>Why a device with <paramref name="scopes"/> may not send this message, or null when it may.</summary>
    public static string? Refuse(IReadOnlyCollection<string> scopes, string type, JsonElement payload)
    {
        if (!scopes.Any(s => Scopes.TryGetValue(s, out var types) && types.Contains(type))) return "scope";
        // An action on a session-server question (consent, overuse, auto-continue) is an approve act, not an
        // answer to an agent: refused until approve exists. Dismissing one declines it, which stays allowed.
        if (type == "surface:action" && !scopes.Contains(Approve))
        {
            var id = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("id", out var i)
                && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            if (id is null || id.StartsWith(DaemonQuestionNamespace, StringComparison.Ordinal)) return "approve";
        }
        return null;
    }

    /// <summary>
    /// The pushes every device connection is sent (contract §3.5): what needs the user, as it changes. The local
    /// daemon sends them to the web host because it is a (remote) window there, subscribed at start.
    /// </summary>
    public static readonly FrozenSet<string> Pushes = new[]
    {
        "process:activity", "process:exited",
        "sm:daemon-stopped",
        "surface:changed", "surface:removed", "surface:archived", "surface:archiveRemoved",
        "post:changed", "post:removed",
        "notice:changed", "notice:removed",
        "project:changed", "project:removed",
        "desktop:changed",
        "config:trace",
    }.Concat(RemoteHostPushes).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Replies whose type is not <c>&lt;request&gt;:result</c> (legacy names an allowed request answers with).</summary>
    private static readonly FrozenSet<string> LegacyReplies = new[] { "desktop:listed" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether a device may be sent a frame of this type. An allowlist: the replies to what a device may ask
    /// (<c>:result</c> / <c>:error</c> / <c>:progress</c>, the generic <c>error</c> and <c>rpc:progress</c>) and
    /// <see cref="Pushes"/>. Everything else — terminal output, credential prompts, secrets, dialogs, other
    /// windows' replies to requests no device may make — is dropped before it reaches a socket.
    /// </summary>
    public static bool MaySend(string type)
    {
        if (type is "error" or "rpc:progress" || Pushes.Contains(type) || LegacyReplies.Contains(type)) return true;
        foreach (var suffix in ReplySuffixes)
            if (type.EndsWith(suffix, StringComparison.Ordinal) && RouterGate.Allows(type[..^suffix.Length])) return true;
        return false;
    }

    private static readonly string[] ReplySuffixes = [":result", ":error", ":progress"];

    /// <summary>The <c>type</c> of a serialized frame, or null when it has none.</summary>
    public static string? TypeOf(string json)
    {
        var head = json.Length > 200 ? json[..200] : json;
        var m = LeadingType().Match(head);
        if (m.Success) return m.Groups[1].Value;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var t)
                && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex("""^\{\s*"type"\s*:\s*"([^"\\]{1,128})"\s*,""")]
    private static partial Regex LeadingType();

    /// <summary>The scopes a device row names, keeping only known ones; approve and terminal only when asked for.</summary>
    public static IReadOnlyList<string> Known(IEnumerable<string> scopes) =>
        scopes.Where(Scopes.ContainsKey).Distinct(StringComparer.Ordinal).ToList();
}
