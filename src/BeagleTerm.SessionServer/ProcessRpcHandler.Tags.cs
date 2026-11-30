using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Tags (docs/design/process-model §4.2): labels on a live process, such as <c>team:refactor</c> or
/// <c>role:tester</c>, that the <c>tag:</c> selector picks events by. They are set with
/// <c>process.tag</c> (<c>beaglectl tag</c>) or <c>tags</c> on <c>process.spawn</c>
/// (<c>op start --tag</c>), and they go when the process does.
///
/// <para>
/// A tag is a label, never an authorization. Nothing reads one to decide who may do what, so any
/// client may set one on any live process it can see. The set is bounded (<see cref="MaxTags"/> per
/// process, each <see cref="MaxTagChars"/> chars from a plain alphabet), and every event about the
/// process carries the set as it stood when the event happened.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    internal const int MaxTags = 16;
    internal const int MaxTagChars = 64;
    private static readonly Regex TagPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,63}$", RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, string[]> _tags = new();

    private void RegisterTagMethods() => Register("process.tag", HandleTag);

    /// <summary>A live process's tags, in the order they were added; empty when it has none.</summary>
    internal IReadOnlyList<string> TagsOf(string processId) => _tags.TryGetValue(processId, out var t) ? t : [];

    private void ForgetTags(string processId) => _tags.TryRemove(processId, out _);

    /// <summary>Reads a tag list param, or says why it is not one.</summary>
    internal static (List<string>? Tags, string? Error) ReadTags(JsonRpcRequest request, string name)
    {
        var list = new List<string>();
        if (request.GetParam(name) is not { } el || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return (list, null);
        if (el.ValueKind != JsonValueKind.Array) return (null, $"'{name}' must be a list of tags");
        foreach (var item in el.EnumerateArray())
        {
            var tag = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (tag is null || !TagPattern.IsMatch(tag))
                return (null, $"A tag is 1-{MaxTagChars} letters, digits, '.', '_', ':' or '-' (e.g. team:refactor)");
            if (!list.Contains(tag)) list.Add(tag);
            if (list.Count > MaxTags) return (null, $"At most {MaxTags} tags");
        }
        return (list, null);
    }

    /// <summary>Sets a new process's tags before anything is said about it (process.started carries them).</summary>
    private void SetInitialTags(string processId, IReadOnlyList<string>? tags)
    {
        if (tags is { Count: > 0 }) _tags[processId] = tags.ToArray();
    }

    /// <summary>
    /// <c>process.tag {processId | target: %N, add?, remove?, clear?}</c> returns <c>{processId, tags}</c>.
    /// Removals and clear are applied before additions, so <c>clear</c> + <c>add</c> replaces the set.
    /// </summary>
    private async Task HandleTag(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var target = request.GetStringParam("processId") ?? request.GetStringParam("target");
        var processId = target is { Length: > 0 } && target[0] == '%' ? _panes.ResolveProcess(target) : target;
        if (string.IsNullOrEmpty(processId) || !TryGetLiveProcess(processId, out _))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"No live process '{EventsText(target)}'",
                new { reason = "not-found" }, ct);
            return;
        }
        var (add, addError) = ReadTags(request, "add");
        var (remove, removeError) = ReadTags(request, "remove");
        if (add is null || remove is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, addError ?? removeError!, new { reason = "bad-tags" }, ct);
            return;
        }
        var clear = request.GetParam("clear") is { ValueKind: JsonValueKind.True };

        string[] result;
        while (true)
        {
            var had = _tags.TryGetValue(processId, out var current) ? current : null;
            var next = (clear ? [] : (had ?? [])).Where(t => !remove.Contains(t)).ToList();
            foreach (var t in add)
                if (!next.Contains(t)) next.Add(t);
            if (next.Count > MaxTags)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"At most {MaxTags} tags",
                    new { reason = "too-many", max = MaxTags }, ct);
                return;
            }
            result = next.ToArray();
            var swapped = had is null
                ? result.Length == 0 || _tags.TryAdd(processId, result)
                : result.Length == 0 ? _tags.TryRemove(new KeyValuePair<string, string[]>(processId, had)) : _tags.TryUpdate(processId, result, had);
            if (swapped) break;
        }
        // It may have exited while we wrote: an exited process keeps no tags.
        if (!TryGetLiveProcess(processId, out _)) ForgetTags(processId);
        await client.WriteResponseAsync(request.Id, new { processId, tags = result }, ct);
    }

    private static string EventsText(string? s) => Events.EventTypes.Bound(s, 64) ?? "";
}
