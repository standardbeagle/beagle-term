using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Tags (docs/design/process-model §4.2): labels on a live process, such as <c>team:refactor</c> or
/// <c>role:tester</c>, that the <c>tag:</c> selector picks events by. They are set with
/// <c>process.tag</c> (<c>bctl tag</c>) or <c>tags</c> on <c>process.spawn</c>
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
    private static readonly Regex TagPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,63}\z", RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, string[]> _tags = new();

    private void RegisterTagMethods() => Register("process.tag", RpcWork.Plumbing, HandleTag);

    /// <summary>A live process's tags, in the order they were added; empty when it has none.</summary>
    internal IReadOnlyList<string> TagsOf(string processId) => _tags.TryGetValue(processId, out var t) ? t : [];

    private void ForgetTags(string processId) => _tags.TryRemove(processId, out _);

    /// <summary>
    /// Told a live process's tags after every change (<c>process.tag</c>, and an adoption below), so
    /// the daemon can mirror them onto the desktop rows bound to it — what keeps them across a restart.
    /// A process that exits keeps its row's tags: the row is the record, this map is the live set.
    /// </summary>
    internal Action<string, IReadOnlyList<string>>? TagsChanged { get; set; }

    private void ReportTags(string processId, IReadOnlyList<string> tags)
    {
        try { TagsChanged?.Invoke(processId, tags); }
        catch (Exception ex) { ServerLog.Log($"process.tag: mirroring {processId}'s tags failed: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// A desktop row was bound to <paramref name="processId"/> (its spawn recorded, or a restart's new
    /// process): the row's recorded tags are added to the live set, at most <see cref="MaxTags"/>, and
    /// the union is mirrored back, so tags given at spawn reach the row too. A process that is not live
    /// is left alone. The tags arrive after <c>process.started</c>, which carried only the spawn's own.
    /// </summary>
    /// <summary>Both directions at once: changes go onto <paramref name="layout"/>'s rows, rows bound give theirs back.</summary>
    internal void MirrorTagsOnto(BeagleTerm.Layout.LayoutService layout)
    {
        TagsChanged = (pid, tags) => layout.SetTagsForDaemonProcess(pid, tags);
        layout.RowBound = AdoptRecordedTags;
    }

    internal void AdoptRecordedTags(string processId, IReadOnlyList<string>? recorded)
    {
        if (!TryGetLiveProcess(processId, out var live)) return;
        // The reserved tag is the daemon's statement about THIS process, never inherited from a row:
        // a row once bound to a read-only terminal and now bound to a real one must not mark it.
        var valid = (recorded ?? []).Where(t => t is not null && TagPattern.IsMatch(t) && !IsReservedTag(t))
            .Concat(live.IsReadOnly ? [ReadonlyTag] : []).ToArray();
        var result = _tags.AddOrUpdate(processId,
            _ => valid.Distinct().Take(MaxTags).ToArray(),
            (_, had) => had.Concat(valid).Distinct().Take(MaxTags).ToArray());
        if (result.Length == 0) _tags.TryRemove(new KeyValuePair<string, string[]>(processId, result));
        if (!TryGetLiveProcess(processId, out _)) { ForgetTags(processId); return; }
        ReportTags(processId, result);
    }

    /// <summary>
    /// Reads a tag list param, or says why it is not one. <paramref name="daemonSelf"/>: the request is the daemon's own
    /// (<see cref="ServerClient.IsDaemonSelf"/>), the only caller that may put an add-on's tag on what it spawns.
    /// </summary>
    internal static (List<string>? Tags, string? Error) ReadTags(JsonRpcRequest request, string name, bool daemonSelf = false)
    {
        var list = new List<string>();
        if (request.GetParam(name) is not { } el || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return (list, null);
        if (el.ValueKind != JsonValueKind.Array) return (null, $"'{name}' must be a list of tags");
        foreach (var item in el.EnumerateArray())
        {
            var tag = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (tag is null || !TagPattern.IsMatch(tag))
                return (null, $"A tag is 1-{MaxTagChars} letters, digits, '.', '_', ':' or '-' (e.g. team:refactor)");
            if (IsReservedTag(tag) && !(daemonSelf && IsSupervisedTag(tag)))
                return (null, $"'{tag}' is set by the daemon, never by a client");
            if (!list.Contains(tag)) list.Add(tag);
            if (list.Count > MaxTags) return (null, $"At most {MaxTags} tags");
        }
        return (list, null);
    }

    /// <summary>Sets a new process's tags before anything is said about it (process.started carries them).</summary>
    internal void SetInitialTags(ManagedProcess managed, IReadOnlyList<string>? tags)
    {
        if (tags is not { Count: > 0 }) return;
        _tags[managed.Id] = tags.ToArray();
        managed.IsService = tags.Any(IsServiceTag);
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
            // `clear` takes the client's tags; the daemon's own (ReadonlyTag) stay, as no client set them.
            var next = (clear ? (had ?? []).Where(IsReservedTag) : (had ?? [])).Where(t => !remove.Contains(t)).ToList();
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
        else ReportTags(processId, result);
        await client.WriteResponseAsync(request.Id, new { processId, tags = result }, ct);
    }

    /// <summary>
    /// A tag only the daemon sets, refused from every client: <see cref="ReadonlyTag"/>, and an add-on's or a service's
    /// (<see cref="AddonTagPrefix"/>, <see cref="ServiceTagPrefix"/>, <see cref="OutsideServiceTagPrefix"/>). The add-on supervisor adopts and ends processes by their tag
    /// (<c>Addons/AddonSupervisor</c>), so a client that could add one would make it end or adopt any terminal, and one
    /// that could remove one would make it start a second copy. Only the daemon's own spawn sets it.
    /// </summary>
    internal static bool IsReservedTag(string tag) => string.Equals(tag, ReadonlyTag, StringComparison.Ordinal) || IsSupervisedTag(tag);

    /// <summary>The prefix of an add-on's process tag (<see cref="Addons.SupervisedKind.Tag"/>).</summary>
    internal const string AddonTagPrefix = "addon:";

    /// <summary>The prefix of the tag of a service this daemon runs.</summary>
    internal const string ServiceTagPrefix = "service:";

    /// <summary>The prefix of the tag of a terminal an outside supervisor runs a service in: shown, never taken back or ended.</summary>
    internal const string OutsideServiceTagPrefix = "service-outside:";

    /// <summary>The prefix of the tag of a test that runs on a commit of a draft (<see cref="HistoryTests.HistoryTestRuns"/>).</summary>
    internal const string HistoryTestTagPrefix = "history-test:";

    internal static bool IsAddonTag(string tag) => tag.StartsWith(AddonTagPrefix, StringComparison.Ordinal);

    internal static bool IsServiceTag(string tag) => tag.StartsWith(ServiceTagPrefix, StringComparison.Ordinal)
        || tag.StartsWith(OutsideServiceTagPrefix, StringComparison.Ordinal);

    private static bool IsSupervisedTag(string tag) => IsAddonTag(tag) || IsServiceTag(tag)
        || IsHistoryTestTag(tag);

    private static bool IsHistoryTestTag(string tag) => tag.StartsWith(HistoryTestTagPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The daemon itself keeps this process running: an add-on, or a service of its own. Not the terminal an outside supervisor
    /// runs a service in, which is one the user opened and may work with.
    /// </summary>
    internal bool IsSupervised(string processId) => TagsOf(processId).Any(t => IsAddonTag(t) || t.StartsWith(ServiceTagPrefix, StringComparison.Ordinal));

    /// <summary>
    /// Marks a live terminal as the one an outside supervisor runs a service in, in place of any it was before; false when it
    /// is gone or has no room for a tag.
    /// </summary>
    internal bool TagOutsideService(string processId, string tag)
    {
        while (TryGetLiveProcess(processId, out var managed))
        {
            var had = _tags.TryGetValue(processId, out var current) ? current : null;
            if (had?.Contains(tag, StringComparer.Ordinal) == true) return true;
            var next = (had ?? []).Where(t => !t.StartsWith(OutsideServiceTagPrefix, StringComparison.Ordinal)).Append(tag).ToArray();
            if (next.Length > MaxTags) return false;
            if (!(had is null ? _tags.TryAdd(processId, next) : _tags.TryUpdate(processId, next, had))) continue;
            // It may have exited while we wrote: an exited process keeps no tags.
            if (!TryGetLiveProcess(processId, out _)) { ForgetTags(processId); return false; }
            managed.IsService = true;
            ReportTags(processId, next);
            UntagOutsideServices(t => t == tag, except: processId); // the terminal it was in before is an ordinary one again
            return true;
        }
        return false;
    }

    /// <summary>Takes the outside-service tags <paramref name="gone"/> names off every live terminal but one.</summary>
    internal void UntagOutsideServices(Func<string, bool> gone, string? except = null)
    {
        foreach (var process in LiveProcesses())
        {
            if (process.Id == except) continue;
            while (_tags.TryGetValue(process.Id, out var had) && had.Any(Goes))
            {
                var next = had.Where(t => !Goes(t)).ToArray();
                if (!_tags.TryUpdate(process.Id, next, had)) continue;
                process.IsService = next.Any(IsServiceTag);
                ReportTags(process.Id, next);
                break;
            }
        }

        bool Goes(string tag) => tag.StartsWith(OutsideServiceTagPrefix, StringComparison.Ordinal) && gone(tag);
    }

    /// <summary>One of <see cref="UndeclaredServices"/> failed: its name, its command and its exit code, null when nobody saw how it ended.</summary>
    internal Action<string, IReadOnlyList<string>, int?>? UndeclaredFailed { get; set; }

    /// <summary>
    /// The services' line is the only place that showed it, so its failure is said, as that of a service nothing starts again.
    /// Not one the user or this server stopped.
    /// </summary>
    private void TellIfUndeclaredFailed(ManagedProcess? process, int? exitCode, RunOutcome outcome)
    {
        if (exitCode == 0 || outcome.Outcome == RunOutcome.Cancelled || process is not { StaysOn: true, IsService: false, Stopped: false, NeverRan: false }) return;
        var command = AskedCommandOf(process);
        try { UndeclaredFailed?.Invoke(TerminalNameOf(process).Name, command is { } c ? [c.Command, .. c.Args] : [process.Model.Command], exitCode); }
        catch (Exception ex) { ServerLog.Log($"process.exited: the failure of {process.Model.Id} was not said: {ex.GetType().Name}"); }
    }

    /// <summary>The live programs that stay on and have no service's entry, as <c>service.list</c> shows them.</summary>
    internal IReadOnlyList<Addons.AddonView> UndeclaredServices()
    {
        var now = DateTime.UtcNow;
        return LiveProcesses().Where(p =>
        {
            if (p.IsService) return false;
            p.CurrentActivity(now); // looks its agent up
            return p.StaysOn;
        }).OrderBy(p => p.Model.StartedAt).Select(p => new Addons.AddonView(TerminalNameOf(p).Name,
            AskedCommandOf(p)?.Command ?? p.Model.Command,
            Posts.PostRpcHandler.HostName(), Enabled: true, Service: false, Addons.AddonStates.Running, p.Id,
            new DateTimeOffset(DateTime.SpecifyKind(p.Model.StartedAt, DateTimeKind.Utc)), RetryAt: null, LastError: null, LastErrorAt: null,
            LastOutput: null, RecentCrashes: 0, Says: Addons.DaemonAddonHost.WordOf(p))).ToList();
    }

    /// <summary>
    /// The program an operation's terminal was started to run, as it was asked (<c>bctl op start -- prog args</c>, before any
    /// booking wrapped it); null for a terminal that is not an operation. What Settings > Add-ons offers to keep running.
    /// </summary>
    internal (string Command, IReadOnlyList<string> Args)? OperationCommandOf(string processId) =>
        TryGetLiveProcess(processId, out var managed) ? AskedCommandOf(managed) : null;

    private static (string Command, IReadOnlyList<string> Args)? AskedCommandOf(ManagedProcess managed)
    {
        if (managed.RelaunchSpec is not { ValueKind: JsonValueKind.Object } spec
            || !spec.TryGetProperty("command", out var c) || c.GetString() is not { Length: > 0 } command) return null;
        var args = spec.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.GetRawText()).ToList() : [];
        return (command, args);
    }

    /// <summary>A handed-over terminal's tags: an add-on's, a service's or a test's only from a donor that kept that tag to itself.</summary>
    internal static IReadOnlyList<string>? TagsHandedOver(LiveUpgrade.HandedProcess handed) =>
        handed.Tags?.Where(t => (handed.AddonTagsReserved || !IsAddonTag(t)) && (handed.ServiceTagsReserved || !IsServiceTag(t))
            && (handed.HistoryTestTagsReserved || !IsHistoryTestTag(t))).ToArray();

    private static string EventsText(string? s) => Events.EventTypes.Bound(s, 64) ?? "";
}
