using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>What a reattach found: moved, already a tab, or unknown — three different answers.</summary>
internal sealed record ReattachResult(bool Reattached, bool Known, LayoutSnapshot? Snapshot);

/// <summary>
/// Where a desktop's arrangement is kept. <see cref="LayoutHandler"/> speaks to this and nothing
/// else, so it neither knows nor cares whether a desktop lives in the GUI's own database (the
/// in-process <see cref="LocalDesktopBackend"/>, which the unit tests use) or on a daemon
/// (<see cref="DaemonDesktopBackend"/>, which production uses).
/// </summary>
internal interface IDesktopBackend
{
    /// <summary>
    /// The desktops owned by <paramref name="host"/> (null = this computer's daemon). With
    /// <paramref name="makeATabIfNone"/> (this computer only) a desktop is made there when it has no
    /// attached one — for restore to ask once it has seen that NO host has one; a host with none of
    /// its own while the window has others' is not a reason to make anything.
    /// </summary>
    Task<LayoutSnapshot> GetLayoutAsync(string? host, bool makeATabIfNone = false);
    /// <summary>
    /// The other hosts (connection URIs) this backend holds a live, subscribed bridge to: what a restore
    /// lists besides this computer's daemon when the window names no hosts. Only live ones — asking a
    /// host that is down connects it (or waits out the list budget), which a reload must never do.
    /// </summary>
    IReadOnlyCollection<string> ConnectedHosts { get; }
    /// <summary>
    /// One desktop wherever its owner is, or null when its owner has none by that id.
    /// <paramref name="hostHint"/> is the host the window listed it from, used only when this backend has not
    /// met the desktop (it restarted since): asking this computer's daemon instead answered "no such desktop",
    /// which reads as already shut down.
    /// </summary>
    Task<DesktopSnapshot?> FindDesktopAsync(string id, string? hostHint = null);
    /// <summary>
    /// The user goes to another tab, now: the place of that among such acts, to be given with it once it runs. A desktop on a host
    /// that takes its time then does not take the front from a tab the user went to since.
    /// </summary>
    long AskFront() => 0;
    Task CreateAsync(string? host, string? name, string? id, long? asked = null);
    /// <summary>
    /// The user opened a desktop on <paramref name="host"/>, or the one named, wherever its owner is
    /// (<see cref="Pty.Transport.ISessionBridgeManager.OpenedByUser"/>). Called before the request that needs the host.
    /// </summary>
    void OpenedByUser(string? host, string? desktopId, IReadOnlyCollection<string> seenDisconnects) { }
    Task DetachAsync(string id, string? replacementId, string? replacementName, DesktopCloseSummary? closeSummary = null);
    Task<ReattachResult> ReattachAsync(string id, long? asked = null);
    /// <summary>
    /// Shuts the desktop down on its owner. On a daemon that ends the work its rows record on that
    /// host and then forgets them (<c>desktop.shutdown</c>); <paramref name="stoppedElsewhere"/> names
    /// the records the caller already ended (on other hosts, or that only it could reach),
    /// <paramref name="onOwnerHost"/> the records the caller routed to the owner's own host and left
    /// to it, and <paramref name="force"/> forgets the rows without stopping anything (the user
    /// confirmed abandoning unverifiable work). <paramref name="abandoned"/> names single records the user
    /// confirmed abandoning: everything else is still ended, and only those may be left.
    /// </summary>
    Task ShutdownAsync(string id, DesktopSnapshot? expected, IReadOnlyCollection<string>? stoppedElsewhere = null,
        bool force = false, IReadOnlyCollection<string>? onOwnerHost = null, IReadOnlyCollection<string>? abandoned = null);
    /// <summary>
    /// The daemon that ends <paramref name="desktopId"/>'s own host's work on shutdown, or null when
    /// no daemon does (the GUI's own layout) and the caller must end every record itself.
    /// </summary>
    DesktopWorkOwner? WorkOwnerOf(string desktopId);
    Task RenameAsync(string id, string name);
    /// <summary>The user's choice of the desktop's home machine (DesktopHomeHost): the only act that changes it.</summary>
    Task SetHomeHostAsync(string id, string homeHostKey);
    Task ReorderAsync(int fromIndex, int toIndex);
    Task SetActiveAsync(string id, long? asked = null);
    /// <summary>
    /// The active tab among <paramref name="attached"/>, the tabs of every host a restore listed (this computer's first):
    /// the remembered one if it is there, else the first, which is remembered from then on. Asked once everything is
    /// listed. Each listing used to decide it, and this computer's comes first, so a reload in front of an SSH or WSL
    /// desktop came back on a local one.
    /// </summary>
    string? SettleActive(IReadOnlyList<string> attached);
    Task AddProcessAsync(string desktopId, DesktopProcess process);
    Task RemoveProcessAsync(string processId);
    Task SetForegroundAsync(string desktopId, string processId);
    Task UpdateProcessAsync(string processId, string? state, int? pid, string? cwd, string? daemonProcessId,
        string? daemonInstanceId, string? sessionKey, string? name, string? command = null, string? nameSource = null, string? place = null);
    Task RecordAttachmentAsync(string desktopId, string id, string kind, string? command, string? ownerProcessId,
        string? sourceKind, string? sourceUri, string? daemonInstanceId, string? payload);
    /// <param name="continued">Its terminal was reopened, so the user did not close it.</param>
    Task ForgetAttachmentAsync(string id, bool continued = false);
    /// <summary>Moves a process to another desktop in one write (two when the desktops have different owners).</summary>
    Task MoveProcessAsync(string processId, string toDesktopId);
    /// <summary>A change to a desktop's pane tabs, applied by its owner; answers <c>{seq, groups}</c>.</summary>
    Task<JsonElement> ChangePaneTabsAsync(string desktopId, JsonElement change);
    /// <summary>Pane or drawer, a pinned size, and the dock column; null leaves a field as it was.</summary>
    Task SetPlacementAsync(string processId, string? placement, int? size, bool? pinned, string? column = null);
    /// <summary>A desktop's dock columns, in order (validated by the caller, <see cref="DockColumns.Validate"/>).</summary>
    Task SetDockColumnsAsync(string desktopId, IReadOnlyList<DockColumn> columns);
    /// <summary>
    /// A CLI op (<see cref="ConsoleOps"/>) on the owner of the console's desktop. Answers the op's result object;
    /// throws <see cref="ConsoleOpException"/> (or <see cref="DesktopHostException"/> carrying the owner's refusal).
    /// </summary>
    Task<JsonElement> ConsoleAsync(string op, JsonElement payload);
    /// <summary>Test reset: forget every desktop.</summary>
    Task ClearAsync();

    /// <summary>The host <paramref name="id"/> is known to live on, as its queue is named; null when nobody has heard of it.</summary>
    string? OwnerOf(LayoutIdKind kind, string id) => HostQueues.Here;
    /// <summary>
    /// The live terminals on <paramref name="host"/>'s daemon that no desktop shows (<c>process.unplaced</c>):
    /// the daemon decides, given the ids this window shows (<paramref name="placed"/>).
    /// </summary>
    Task<JsonElement> UnplacedAsync(string? host, IReadOnlyCollection<string> placed);
}

/// <summary>
/// The frontend request a layout write is being made for, so the daemon can echo it in
/// <c>desktop.changed</c>'s <c>origin.requestId</c> and the window that made the edit recognises its
/// own echo. Ambient rather than a parameter on every <see cref="IDesktopBackend"/> method:
/// <see cref="LayoutHandler"/> sets it around one queued write and nothing else reads it.
/// </summary>
internal static class DesktopOrigin
{
    public static readonly AsyncLocal<string?> RequestId = new();
}

/// <summary>A host could not be asked for its desktops. The message is fixed, client-safe text.</summary>
internal sealed class DesktopHostException(string message, bool unsupported = false, JsonRpcError? refusal = null) : Exception(message)
{
    /// <summary>The daemon's own refusal, when the host DID answer; null when it could not be asked.</summary>
    public JsonRpcError? Refusal { get; } = refusal;

    /// <summary>The other host that could not be reached or did not answer, so nobody knows whether it has the change. Null for this computer, and when it answered.</summary>
    public string? Away { get; init; }

    /// <summary>The refusal's <c>data.reason</c> word (<c>changed</c>, <c>work-running</c>, …), or null.</summary>
    public string? Reason => Refusal?.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var r)
        && r.ValueKind == JsonValueKind.String ? r.GetString() : null;

    /// <summary>The ids of the records a refused <c>desktop.shutdown</c> could not end (<c>data.failures</c>).</summary>
    public IReadOnlyList<string> FailedRecords => Refusal?.Data is { ValueKind: JsonValueKind.Object } d
        && d.TryGetProperty("failures", out var f) && f.ValueKind == JsonValueKind.Array
        ? f.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String)
            .Select(e => e.GetProperty("id").GetString()!).ToList()
        : [];

    /// <summary>True when the host answered but has no desktop RPCs (an older daemon).</summary>
    public bool Unsupported { get; } = unsupported;
}

/// <summary>The GUI's own <see cref="LayoutService"/>, unchanged: what every desktop used to be.</summary>
internal sealed class LocalDesktopBackend(LayoutService layout) : IDesktopBackend
{
    public Task<LayoutSnapshot> GetLayoutAsync(string? host, bool makeATabIfNone = false) => Task.FromResult(layout.GetLayout());
    public IReadOnlyCollection<string> ConnectedHosts => [];
    public Task<DesktopSnapshot?> FindDesktopAsync(string id, string? hostHint = null) =>
        Task.FromResult(layout.GetLayout().Desktops.FirstOrDefault(d => d.Id == id));
    /// <summary>No daemon owns these desktops: the GUI ends every record itself.</summary>
    public DesktopWorkOwner? WorkOwnerOf(string desktopId) => null;
    public Task CreateAsync(string? host, string? name, string? id, long? asked = null) { layout.CreateDesktop(name, id); return Task.CompletedTask; }
    public Task DetachAsync(string id, string? replacementId, string? replacementName, DesktopCloseSummary? closeSummary = null)
    { layout.DetachDesktop(id, replacementId, replacementName, closeSummary); return Task.CompletedTask; }

    public Task<ReattachResult> ReattachAsync(string id, long? asked = null)
    {
        if (!layout.ReattachDesktop(id)) return Task.FromResult(new ReattachResult(false, layout.IsKnownDesktop(id), null));
        return Task.FromResult(new ReattachResult(true, true, layout.GetLayout()));
    }

    public Task ShutdownAsync(string id, DesktopSnapshot? expected, IReadOnlyCollection<string>? stoppedElsewhere = null,
        bool force = false, IReadOnlyCollection<string>? onOwnerHost = null, IReadOnlyCollection<string>? abandoned = null)
    { layout.ShutdownDesktop(id, force ? null : expected); return Task.CompletedTask; }
    public Task RenameAsync(string id, string name) { layout.RenameDesktop(id, name); return Task.CompletedTask; }
    public Task SetHomeHostAsync(string id, string homeHostKey) { layout.SetHomeHost(id, homeHostKey); return Task.CompletedTask; }
    public Task ReorderAsync(int fromIndex, int toIndex) { layout.ReorderDesktop(fromIndex, toIndex); return Task.CompletedTask; }
    public Task SetActiveAsync(string id, long? asked = null) { layout.SetActiveDesktop(id); return Task.CompletedTask; }
    public string? SettleActive(IReadOnlyList<string> attached) => layout.GetLayout().ActiveDesktopId;
    public Task AddProcessAsync(string desktopId, DesktopProcess process) { layout.AddProcess(desktopId, process); return Task.CompletedTask; }
    public Task RemoveProcessAsync(string processId) { layout.RemoveProcess(processId); return Task.CompletedTask; }
    public Task SetForegroundAsync(string desktopId, string processId) { layout.SetForeground(desktopId, processId); return Task.CompletedTask; }

    public Task UpdateProcessAsync(string processId, string? state, int? pid, string? cwd, string? daemonProcessId,
        string? daemonInstanceId, string? sessionKey, string? name, string? command = null, string? nameSource = null, string? place = null)
    {
        layout.UpdateProcess(processId, state: state, pid: pid, cwd: cwd, daemonProcessId: daemonProcessId,
            daemonInstanceId: daemonInstanceId, sessionKey: sessionKey, name: name, command: command, nameSource: nameSource, place: place);
        return Task.CompletedTask;
    }

    public Task RecordAttachmentAsync(string desktopId, string id, string kind, string? command, string? ownerProcessId,
        string? sourceKind, string? sourceUri, string? daemonInstanceId, string? payload)
    {
        layout.RecordAttachment(desktopId, id, kind, command: command, ownerProcessId: ownerProcessId,
            sourceKind: sourceKind, sourceUri: sourceUri, daemonInstanceId: daemonInstanceId, payload: payload);
        return Task.CompletedTask;
    }

    public Task ForgetAttachmentAsync(string id, bool continued = false) { layout.ForgetAttachment(id); return Task.CompletedTask; }
    public Task MoveProcessAsync(string processId, string toDesktopId) { layout.MoveProcess(processId, toDesktopId); return Task.CompletedTask; }
    public Task<JsonElement> ChangePaneTabsAsync(string desktopId, JsonElement change) =>
        Task.FromResult(JsonSerializer.SerializeToElement(layout.ChangePaneTabs(desktopId, change), ConsoleJson));
    public Task SetPlacementAsync(string processId, string? placement, int? size, bool? pinned, string? column = null)
    {
        if (column is not null)
        {
            // The daemon's rule (DesktopRpcHandler.HandleSetPlacement): a column by id, position or type.
            var owner = layout.ListDesktops().Desktops.FirstOrDefault(d => d.Processes.Any(p => p.Id == processId));
            column = owner is null ? null : DockColumns.Find(owner.DockColumns, column)?.Id;
            if (column is null) throw new ArgumentException("Unknown column");
        }
        layout.SetPlacement(processId, placement, size, pinned, column);
        return Task.CompletedTask;
    }
    public Task SetDockColumnsAsync(string desktopId, IReadOnlyList<DockColumn> columns)
    { layout.SetDockColumns(desktopId, columns); return Task.CompletedTask; }
    public Task ClearAsync() { layout.Clear(); return Task.CompletedTask; }
    public Task<JsonElement> ConsoleAsync(string op, JsonElement payload) =>
        LayoutFileOps.All.Contains(op) ? throw new DesktopHostException("This store reads no layout files", unsupported: true) :
        Task.FromResult(JsonSerializer.SerializeToElement(ConsoleOps.Invoke(layout, op, payload).Result, ConsoleJson));
    private static readonly JsonSerializerOptions ConsoleJson = new(JsonSerializerDefaults.Web);
    public Task<JsonElement> UnplacedAsync(string? host, IReadOnlyCollection<string> placed) =>
        throw new DesktopHostException("This store holds no processes", unsupported: true);
}

/// <summary>
/// Relays desktop operations to the daemon that owns the desktop (<c>desktop.*</c>). A desktop's
/// owner is the host it was listed from or created on; every later operation names only the
/// desktop (or process, or attachment), so this remembers which host each one belongs to. Anything
/// it has not met belongs to this computer's daemon — the default owner.
///
/// <para>
/// What stays in the GUI is only what belongs to this window: which desktop is the active tab.
/// A daemon-owned desktop is never copied here, and an unreachable host's desktops are simply not
/// listed — nothing is deleted because a host could not be asked.
/// </para>
/// </summary>
internal sealed partial class DaemonDesktopBackend : IDesktopBackend
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<string?, CancellationToken, Task<ISessionBridge>> _acquire;
    private readonly ConcurrentDictionary<string, string?> _desktopHost = new();
    private readonly ConcurrentDictionary<string, string?> _processHost = new();
    private readonly ConcurrentDictionary<string, string?> _attachmentHost = new();
    // Which desktop each remembered process / attachment belongs to, so a shutdown can forget
    // them with it. The two host maps used to keep an entry per process and attachment a desktop
    // ever had: ShutdownAsync forgot only the desktop itself.
    private readonly ConcurrentDictionary<string, string> _processDesktop = new();
    private readonly ConcurrentDictionary<string, string> _attachmentDesktop = new();
    private string? _activeId;
    /// <summary>How many times the user went to a tab, and which of them the front one is from.</summary>
    private long _frontAsks, _frontFrom;
    private readonly Lock _frontGate = new();

    /// <summary>Sizes of the routing tables (diagnostics and tests).</summary>
    internal (int Desktops, int Processes, int Attachments) RoutingCounts =>
        (_desktopHost.Count, _processHost.Count, _attachmentHost.Count);

    /// <param name="acquire">The bridge to a host's daemon; a null host is this computer's.</param>
    /// <param name="listBudget">How long listing another host may take; default 8 seconds.</param>
    /// <param name="notify">
    /// Sends a message to the frontend (<c>desktop:changed</c>, <c>desktop:focusRequested</c>,
    /// <c>desktop:splitRequested</c>). Null: no live updates — each bridge is then never subscribed.
    /// </param>
    /// <param name="windows">
    /// Performs a daemon's <c>window.call</c> in the page (<c>window.callRequested</c> →
    /// <c>window:call</c>). Null: such requests are answered <c>no-window</c>.
    /// </param>
    public DaemonDesktopBackend(Func<string?, CancellationToken, Task<ISessionBridge>> acquire, TimeSpan? listBudget = null,
        Action<string, object>? notify = null, WindowHub? windows = null)
    {
        _acquire = acquire;
        _listBudget = listBudget ?? TimeSpan.FromSeconds(8);
        _notify = notify;
        _windows = windows;
    }

    /// <summary>
    /// How long listing ANOTHER host may take before it is reported unreachable. A listing is a
    /// question the sidebar asks about every connected host, so it must never start a long connect
    /// or wait on one: a host that misses the budget is greyed out and asked again later.
    /// </summary>
    private readonly TimeSpan _listBudget;

    /// <summary>The instance this window is, which decides whether <see cref="ClearAsync"/> may end terminals.</summary>
    internal string Instance { get; init; } = BeagleTermPaths.InstanceName;

    /// <summary>Told the host the user opened something on and the disconnects their window had heard of. Null: no host is ever held.</summary>
    public Action<string, IReadOnlyCollection<string>>? HostOpenedByUser { get; init; }

    /// <summary>
    /// Told another host's answer to a listing: the host, and whether it has any desktop. A host that could not be asked, or
    /// whose answer names no list, is not told of. Must not block: the listing waits for it. Null: nobody asks.
    /// </summary>
    public Action<string, bool>? HostListed { get; init; }

    public void OpenedByUser(string? host, string? desktopId, IReadOnlyCollection<string> seenDisconnects)
    {
        if ((desktopId is null ? Normalize(host) : OwnerOfDesktop(desktopId)) is { } owner)
            HostOpenedByUser?.Invoke(owner, seenDisconnects);
    }

    private async Task<JsonElement> CallAsync(string? host, string method, object? args, TimeSpan? budget = null)
    {
        using var budgetCts = budget is { } b ? new CancellationTokenSource(b) : null;
        var token = budgetCts?.Token ?? CancellationToken.None;
        ISessionBridge bridge;
        try { bridge = await _acquire(host, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || budgetCts?.IsCancellationRequested == true)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] {method}: host unreachable: {ex}");
            throw new DesktopHostException("That host could not be reached") { Away = host };
        }
        EnsureLive(host, bridge);
        args = WithOrigin(args);

        JsonRpcResponse response;
        try { response = await bridge.SendRequestAsync(method, args, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || budgetCts?.IsCancellationRequested == true)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] {method} failed on the bridge: {ex}");
            throw new DesktopHostException("That host did not answer") { Away = host };
        }

        if (response.IsError)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] {method} refused: {response.Error?.Code} {response.Error?.Message}");
            // -32601: an older daemon with no desktop RPCs. Its desktops cannot live there yet.
            if (response.Error?.Code == -32601) throw new DesktopHostException("That host cannot own desktops yet", unsupported: true);
            throw new DesktopHostException("That host refused the request", refusal: response.Error);
        }
        return response.Result ?? default;
    }

    /// <summary>
    /// Whether a desktop this window knows of lives on the host of <paramref name="connectionKey"/>, or has a
    /// process that runs there. Closed (detached) desktops count: they keep their processes.
    /// </summary>
    public bool UsesHost(string connectionKey, Func<string, string?> keyOf)
    {
        bool On(string? uri) => uri is not null && keyOf(uri) == connectionKey;
        return _rows.Values.Any(row => On(row.Host) || row.Row.Processes.Any(p => On(p.SourceUri)));
    }

    public string? OwnerOf(LayoutIdKind kind, string id) =>
        (kind switch { LayoutIdKind.Desktop => _desktopHost, LayoutIdKind.Process => _processHost, _ => _attachmentHost })
            .TryGetValue(id, out var host) ? HostQueues.KeyOf(host) : null;

    private string? OwnerOfDesktop(string id) => _desktopHost.TryGetValue(id, out var h) ? h : null;

    private static string? Normalize(string? host) =>
        string.IsNullOrWhiteSpace(host) || host.Equals("local", StringComparison.OrdinalIgnoreCase) ? null : host;

    private void Learn(string? host, IEnumerable<DesktopSnapshot> desktops)
    {
        foreach (var d in desktops)
        {
            _desktopHost[d.Id] = host;
            foreach (var p in d.Processes) { _processHost[p.Id] = host; _processDesktop[p.Id] = d.Id; }
            foreach (var a in d.Attachments ?? []) { _attachmentHost[a.Id] = host; _attachmentDesktop[a.Id] = d.Id; }
            _rows[d.Id] = (host, d with { Attachments = null });
        }
    }

    /// <summary>Forgets the routing of a desktop that has been shut down, and of everything on it.</summary>
    private void ForgetDesktop(string id, DesktopSnapshot? expected)
    {
        _desktopHost.TryRemove(id, out _);
        _rows.TryRemove(id, out _);
        foreach (var p in expected?.Processes ?? []) { _processHost.TryRemove(p.Id, out _); _processDesktop.TryRemove(p.Id, out _); }
        foreach (var a in expected?.Attachments ?? []) { _attachmentHost.TryRemove(a.Id, out _); _attachmentDesktop.TryRemove(a.Id, out _); }
        // Whatever was added after `expected` was taken: a shutdown runs once per desktop, so the
        // scan is paid then, never per message.
        foreach (var (processId, desktopId) in _processDesktop)
        {
            if (desktopId != id) continue;
            _processHost.TryRemove(processId, out _);
            _processDesktop.TryRemove(processId, out _);
        }
        foreach (var (attachmentId, desktopId) in _attachmentDesktop)
        {
            if (desktopId != id) continue;
            _attachmentHost.TryRemove(attachmentId, out _);
            _attachmentDesktop.TryRemove(attachmentId, out _);
        }
    }

    /// <summary>
    /// This computer's daemon's desktops, attached and detached, as it lists them: a read with no side effect on
    /// the window (no tab is made, the active tab is not moved).
    /// </summary>
    internal Task<DesktopSnapshot[]> ListLocalAsync() => ListAsync(null);

    private async Task<DesktopSnapshot[]> ListAsync(string? host)
    {
        var result = await CallAsync(host, "desktop.list", null, host is null ? null : _listBudget).ConfigureAwait(false);
        var listed = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("desktops", out var arr)
            ? arr.Deserialize<DesktopSnapshot[]>(Json) : null;
        var desktops = listed ?? [];
        Learn(host, desktops);
        ForgetUnlisted(host, desktops);
        if (host is not null && listed is not null) HostListed?.Invoke(host, listed.Length > 0);
        return desktops;
    }

    /// <summary>
    /// A full listing is the host's truth: a row this backend remembers for that host that the
    /// listing no longer has is gone. Without this the directory (<see cref="DirectoryFor"/>) kept
    /// every desktop it had ever seen on a host until the window closed — one shut down by another
    /// window or a CLI while this bridge was not subscribed (a reconnect, a daemon restart, an
    /// announcement it missed) was published to every daemon forever, and <c>bctl desktop
    /// list</c> showed it beside the real one of the same name.
    /// </summary>
    private void ForgetUnlisted(string? host, IReadOnlyCollection<DesktopSnapshot> listed)
    {
        var ids = listed.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        var forgot = false;
        foreach (var (id, row) in _rows)
            if (row.Host == host && !ids.Contains(id) && _rows.TryRemove(id, out _)) forgot = true;
        if (forgot) ScheduleDirectory();
    }

    public async Task<LayoutSnapshot> GetLayoutAsync(string? host, bool makeATabIfNone = false)
    {
        host = Normalize(host);
        var desktops = await ListAsync(host).ConfigureAwait(false);

        // The window must always have a desktop to show — the window, not each host: restore asks
        // for this only after seeing that no host has an attached desktop. Asking on every listing
        // of this computer made a "Desktop N" here whenever its own were all closed, however many
        // tabs other hosts had. Only THIS computer's daemon is ever made to hold one.
        if (makeATabIfNone && host is null && desktops.All(d => d.DetachedAt is not null))
        {
            var id = Guid.NewGuid().ToString("N");
            await CallAsync(null, "desktop.create", new { id }).ConfigureAwait(false);
            desktops = await ListAsync(null).ConfigureAwait(false);
        }

        var attached = desktops.Where(d => d.DetachedAt is null).ToList();
        // One host's listing never decides which tab is active: the active one may be another host's (SettleActive).
        var active = attached.FirstOrDefault(d => d.Id == _activeId)?.Id ?? (host is null ? attached.FirstOrDefault()?.Id : null);
        var shaped = desktops.Select((d, i) => d with { SortOrder = i, IsActive = d.Id == active }).ToList();
        return new LayoutSnapshot(shaped, active);
    }

    public string? SettleActive(IReadOnlyList<string> attached)
    {
        if (_activeId is null || !attached.Contains(_activeId)) _activeId = attached.FirstOrDefault();
        return _activeId;
    }

    public async Task<DesktopSnapshot?> FindDesktopAsync(string id, string? hostHint = null)
    {
        var host = _desktopHost.TryGetValue(id, out var known) ? known : Normalize(hostHint);
        return (await ListAsync(host).ConfigureAwait(false)).FirstOrDefault(d => d.Id == id);
    }

    public async Task CreateAsync(string? host, string? name, string? id, long? asked = null)
    {
        var ask = asked ?? AskFront();
        host = Normalize(host);
        id ??= Guid.NewGuid().ToString("N");
        var result = await CallAsync(host, "desktop.create", new { id, name }).ConfigureAwait(false);
        var made = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("id", out var v) ? v.GetString() ?? id : id;
        _desktopHost[made] = host;
        BringToFront(made, ask);
    }

    public async Task DetachAsync(string id, string? replacementId, string? replacementName, DesktopCloseSummary? closeSummary = null)
    {
        var host = OwnerOfDesktop(id);
        // An older daemon ignores `closeSummary`; its Closed-here row then simply has no summary.
        await CallAsync(host, "desktop.detach", new { id, replacementId, replacementName, closeSummary }).ConfigureAwait(false);
        if (replacementId is not null) _desktopHost.TryAdd(replacementId, host);
        if (_activeId == id) _activeId = null;
    }

    public async Task<ReattachResult> ReattachAsync(string id, long? asked = null)
    {
        var ask = asked ?? AskFront();
        var host = OwnerOfDesktop(id);
        var r = await CallAsync(host, "desktop.reattach", new { id }).ConfigureAwait(false);
        var reattached = r.TryGetProperty("reattached", out var a) && a.ValueKind == JsonValueKind.True;
        var known = r.TryGetProperty("known", out var k) && k.ValueKind == JsonValueKind.True;
        if (!reattached) return new ReattachResult(false, known, null);

        var desktop = r.TryGetProperty("desktop", out var d) && d.ValueKind == JsonValueKind.Object
            ? d.Deserialize<DesktopSnapshot>(Json) : null;
        if (desktop is null) return new ReattachResult(true, true, null);
        Learn(host, [desktop]);
        BringToFront(id, ask);
        return new ReattachResult(true, true, new LayoutSnapshot([desktop with { IsActive = true }], id));
    }

    /// <summary>The daemon a desktop lives on ends its own host's work: this computer's unless it is learned elsewhere.</summary>
    public DesktopWorkOwner? WorkOwnerOf(string desktopId) => new(OwnerOfDesktop(desktopId));

    public async Task ShutdownAsync(string id, DesktopSnapshot? expected, IReadOnlyCollection<string>? stoppedElsewhere = null,
        bool force = false, IReadOnlyCollection<string>? onOwnerHost = null, IReadOnlyCollection<string>? abandoned = null)
    {
        // The owner's daemon ends the work its rows record on its own host and refuses to forget
        // anything it could not end; `expected` (what the user saw) makes it refuse a desktop that
        // gained work since, `stopped` names what this window ended (other hosts, legacy
        // bindings), and `onOwnerHost` the records this window routed to the daemon's own host
        // — a fact a remote daemon cannot work out from a URI. The layout and attachment payloads
        // are left out: the daemon compares identities only.
        var host = OwnerOfDesktop(id);
        var seen = expected is null ? null : expected with
        {
            Layout = null,
            Attachments = expected.Attachments?.Select(a => a with { Payload = null }).ToList(),
        };
        try
        {
            await CallAsync(host, "desktop.shutdown",
                new { id, expected = seen, stopped = stoppedElsewhere, onOwnerHost, force, abandoned }).ConfigureAwait(false);
        }
        // A daemon from before `abandoned` ended everything it could, then refused over exactly the records the
        // user agreed to leave. Only then are the rows forgotten without it: nothing else is left running.
        catch (DesktopHostException ex) when (!force && abandoned is { Count: > 0 } && ex.Reason == "work-running"
            && ex.FailedRecords is { Count: > 0 } failed && failed.All(abandoned.Contains))
        {
            await CallAsync(host, "desktop.shutdown", new { id, force = true }).ConfigureAwait(false);
        }
        ForgetDesktop(id, expected);
        if (_activeId == id) _activeId = null;
    }

    public Task RenameAsync(string id, string name) => CallAsync(OwnerOfDesktop(id), "desktop.rename", new { id, name });

    public Task SetHomeHostAsync(string id, string homeHostKey) =>
        CallAsync(OwnerOfDesktop(id), "desktop.setHomeHost", new { id, homeHostKey });

    // Tab order is one list, but each daemon keeps its own. Reordering is applied to this
    // computer's daemon, whose desktops are the tabs a window always has.
    public Task ReorderAsync(int fromIndex, int toIndex) => CallAsync(null, "desktop.reorder", new { fromIndex, toIndex });

    // The active tab belongs to this window, not to the daemon that owns the desktop.
    public long AskFront() => Interlocked.Increment(ref _frontAsks);

    /// <summary>The front is the tab the user went to LAST, whichever host was the slower one.</summary>
    private void BringToFront(string id, long asked)
    {
        lock (_frontGate)
        {
            if (asked < _frontFrom) return;
            _frontFrom = asked;
            _activeId = id;
        }
    }

    public Task SetActiveAsync(string id, long? asked = null) { BringToFront(id, asked ?? AskFront()); return Task.CompletedTask; }

    public async Task AddProcessAsync(string desktopId, DesktopProcess p)
    {
        var host = OwnerOfDesktop(desktopId);
        // A re-add onto another host's desktop is a move (the frontend moves a process this way):
        // the old owner's row, and the work the process runs there, must not stay behind for a
        // shutdown of the old desktop to stop. Same-host moves are the daemon's to carry.
        var knownFrom = _processHost.TryGetValue(p.Id, out var fh);
        if (knownFrom && fh != host && await FindProcessAsync(fh, p.Id).ConfigureAwait(false) is { } leaving) RefuseShellMove(leaving);
        await CallAsync(host, "desktop.addProcess", new { desktopId, process = p }).ConfigureAwait(false);
        if (knownFrom && fh != host)
            await LeaveHostAsync(fh, host, p.Id, desktopId).ConfigureAwait(false);
        _processHost[p.Id] = host;
        _processDesktop[p.Id] = desktopId;
    }

    /// <summary>A console's shells stay on their desktop: each daemon refuses the move among its own, and this between two.</summary>
    private static void RefuseShellMove(ProcessSnapshot row)
    {
        if (row.Role is CliRoles.Cli or CliRoles.MachineShell)
            throw new DesktopHostException("The desktop's console stays on its desktop");
    }

    /// <summary>
    /// The second half of a cross-host move, after the process was added on <paramref name="to"/>:
    /// the session attachments it owns on <paramref name="from"/> (inline PTYs, agent chats) are
    /// recorded on the new desktop FIRST and only then forgotten on the old owner, and the process
    /// row is removed there. A failure between the writes leaves a row on both hosts, never on
    /// neither. Each daemon carries same-host moves itself (<c>LayoutService.MoveProcess</c>); two
    /// daemons cannot share a transaction, so this ordering is the cross-host equivalent.
    /// </summary>
    private async Task LeaveHostAsync(string? from, string? to, string processId, string toDesktopId)
    {
        var owned = (await ListAsync(from).ConfigureAwait(false))
            .SelectMany(d => d.Attachments ?? [])
            .Where(a => a.OwnerProcessId == processId && DesktopAttachmentKinds.IsSession(a.Kind))
            .ToList();
        foreach (var a in owned)
        {
            object? body = a.Payload is null ? null : JsonDocument.Parse(a.Payload).RootElement.Clone();
            await CallAsync(to, "desktop.recordAttachment", new
            {
                desktopId = toDesktopId, id = a.Id, kind = a.Kind, command = a.Command, ownerProcessId = a.OwnerProcessId,
                sourceKind = a.SourceKind, sourceUri = a.SourceUri, daemonInstanceId = a.DaemonInstanceId, payload = body,
            }).ConfigureAwait(false);
            _attachmentHost[a.Id] = to;
            _attachmentDesktop[a.Id] = toDesktopId;
        }
        await CallAsync(from, "desktop.removeProcess", new { processId, reason = "moved" }).ConfigureAwait(false);
        foreach (var a in owned)
            await CallAsync(from, "desktop.forgetAttachment", new { id = a.Id, reason = "moved" }).ConfigureAwait(false);
    }

    public async Task RemoveProcessAsync(string processId)
    {
        var host = _processHost.TryGetValue(processId, out var h) ? h : null;
        await CallAsync(host, "desktop.removeProcess", new { processId }).ConfigureAwait(false);
        _processHost.TryRemove(processId, out _);
        _processDesktop.TryRemove(processId, out _);
    }

    public Task SetForegroundAsync(string desktopId, string processId) =>
        CallAsync(OwnerOfDesktop(desktopId), "desktop.setForeground", new { desktopId, processId });

    public Task UpdateProcessAsync(string processId, string? state, int? pid, string? cwd, string? daemonProcessId,
        string? daemonInstanceId, string? sessionKey, string? name, string? command = null, string? nameSource = null, string? place = null) =>
        CallAsync(_processHost.TryGetValue(processId, out var h) ? h : null, "desktop.updateProcess",
            new { processId, state, pid, cwd, daemonProcessId, daemonInstanceId, sessionKey, name, command, nameSource, place });

    public async Task RecordAttachmentAsync(string desktopId, string id, string kind, string? command, string? ownerProcessId,
        string? sourceKind, string? sourceUri, string? daemonInstanceId, string? payload)
    {
        var host = OwnerOfDesktop(desktopId);
        // The payload is stored verbatim as an object; the RPC carries it as JSON, not as a string.
        object? body = payload is null ? null : JsonDocument.Parse(payload).RootElement.Clone();
        await CallAsync(host, "desktop.recordAttachment", new
        {
            desktopId, id, kind, command, ownerProcessId, sourceKind, sourceUri, daemonInstanceId, payload = body,
        }).ConfigureAwait(false);
        _attachmentHost[id] = host;
        _attachmentDesktop[id] = desktopId;
    }

    public async Task ForgetAttachmentAsync(string id, bool continued = false)
    {
        var host = _attachmentHost.TryGetValue(id, out var h) ? h : null;
        await CallAsync(host, "desktop.forgetAttachment", new { id, reason = continued ? "continued" : null }).ConfigureAwait(false);
        _attachmentHost.TryRemove(id, out _);
        _attachmentDesktop.TryRemove(id, out _);
    }

    public async Task<JsonElement> ChangePaneTabsAsync(string desktopId, JsonElement change)
    {
        var reply = await CallAsync(OwnerOfDesktop(desktopId), "desktop.changePaneTabs", new { desktopId, change }).ConfigureAwait(false);
        return reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("result", out var r) ? r.Clone() : reply;
    }

    public async Task MoveProcessAsync(string processId, string toDesktopId)
    {
        var from = _processHost.TryGetValue(processId, out var h) ? h : null;
        var to = OwnerOfDesktop(toDesktopId);
        if (from == to)
        {
            await CallAsync(to, "desktop.moveProcess", new { processId, toDesktopId }).ConfigureAwait(false);
        }
        else
        {
            // Two owners, so two writes: add on the new owner FIRST, then forget on the old. A failure
            // between them leaves the process on both desktops, never on neither.
            var row = await FindProcessAsync(from, processId).ConfigureAwait(false)
                ?? throw new DesktopHostException("That host refused the request");
            RefuseShellMove(row);
            await CallAsync(to, "desktop.addProcess", new { desktopId = toDesktopId, process = AsProcess(row) }).ConfigureAwait(false);
            await LeaveHostAsync(from, to, processId, toDesktopId).ConfigureAwait(false);
            if (row.Placement is { } placement)
                await CallAsync(to, "desktop.setPlacement", new
                {
                    processId, placement = placement.Kind, size = placement.Size, pinned = placement.Pinned,
                }).ConfigureAwait(false);
        }
        _processHost[processId] = to;
        _processDesktop[processId] = toDesktopId;
    }

    public Task<JsonElement> UnplacedAsync(string? host, IReadOnlyCollection<string> placed) =>
        CallAsync(host, "process.unplaced", new { placed }, host is null ? null : _listBudget);

    /// <summary>
    /// Relays a CLI op to the daemon that owns the console's desktop (found by the console, or by the extra shell
    /// a fold names). The request's own ids stay in the window; the daemon gets the facts. Its answer is
    /// <c>{result, rev}</c>; the result is what the window gets.
    /// </summary>
    public async Task<JsonElement> ConsoleAsync(string op, JsonElement payload)
    {
        var routeId = Str(payload, "consoleId") ?? Str(payload, "processId");
        var host = routeId is not null ? _processHost.GetValueOrDefault(routeId)
            : Str(payload, "desktopId") is { } desktopId ? _desktopHost.GetValueOrDefault(desktopId) : null;
        var args = new JsonObject();
        foreach (var property in payload.EnumerateObject())
            if (property.Name is not ("correlationId" or "requestId" or "type" or "originRequestId"))
                args[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        var reply = await CallAsync(host, "desktop." + op, args).ConfigureAwait(false);
        if (op == "openLayout" && reply.ValueKind == JsonValueKind.Object && Str(reply, "id") is { } opened) _desktopHost[opened] = host;
        return reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("result", out var r) ? r.Clone() : reply;
    }


    public Task SetPlacementAsync(string processId, string? placement, int? size, bool? pinned, string? column = null) =>
        CallAsync(_processHost.TryGetValue(processId, out var h) ? h : null, "desktop.setPlacement",
            new { processId, placement, size, pinned, column });

    public Task SetDockColumnsAsync(string desktopId, IReadOnlyList<DockColumn> columns) =>
        CallAsync(_desktopHost.TryGetValue(desktopId, out var h) ? h : null, "desktop.setDockColumns",
            new { desktopId, columns = columns.Select(c => new { id = c.Id, type = c.Type }).ToArray() });

    public async Task ClearAsync()
    {
        // Forget each host's daemon's desktops one by one, through the same RPC a user's
        // shutdown ends in — there is deliberately no RPC that wipes a daemon's desktops, and the
        // one that ends its terminals exists on a test instance only.
        // Rows only (force): a test reset must not be refused over a record on a host it cannot verify.
        await EndTerminalsForTestsAsync(null).ConfigureAwait(false);
        foreach (var d in await ListAsync(null).ConfigureAwait(false))
            await CallAsync(null, "desktop.shutdown", new { id = d.Id, force = true }).ConfigureAwait(false);

        // And every other host this backend has listed a desktop on. Restore makes a tab only when
        // NO host has one (bd8edec2), so a remote desktop an earlier spec left — an SSH or WSL
        // `?auto-session=` page that was closed, not shut down — came back as the reset page's
        // ONLY tab, and the "local" page ran its next /acp on that host. A reset is "the next page
        // starts from one local desktop"; a host that cannot be reached is logged and skipped
        // (bounded by the listing budget), never a reason to fail the reset.
        var hosts = _rows.Values.Select(r => r.Host).Concat(_desktopHost.Values)
            .Where(h => h is not null).Distinct(StringComparer.Ordinal).ToList();
        foreach (var host in hosts)
        {
            try
            {
                await EndTerminalsForTestsAsync(host).ConfigureAwait(false);
                foreach (var d in await ListAsync(host).ConfigureAwait(false))
                    await CallAsync(host, "desktop.shutdown", new { id = d.Id, force = true }, _listBudget).ConfigureAwait(false);
            }
            catch (DesktopHostException ex)
            {
                DiagnosticLog.Log($"[DaemonDesktopBackend] reset: could not forget the desktops on {host}: {ex.Message}");
            }
        }
        _desktopHost.Clear(); _processHost.Clear(); _attachmentHost.Clear();
        _processDesktop.Clear(); _attachmentDesktop.Clear(); _rows.Clear();
        _activeId = null;
    }

    /// <summary>
    /// On a test instance, ends every terminal of <paramref name="host"/>'s daemon (<c>sm.resetForTests</c>), before its
    /// rows are forgotten. The caller has ended the sessions this window has a context for, and a terminal tile has none:
    /// its shell outlived every reset, and the dock lists a terminal no desktop shows. Any other instance is never asked,
    /// and its daemon does not have the method.
    /// </summary>
    private async Task EndTerminalsForTestsAsync(string? host)
    {
        if (!BeagleTermPaths.IsTestInstance(Instance)) return;
        try { await CallAsync(host, "sm.resetForTests", new { }, _listBudget).ConfigureAwait(false); }
        // A remote host that does not answer (Away) is skipped whole by the caller, not asked again for its desktops.
        catch (DesktopHostException ex) when (ex.Away is null)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] reset: could not end the terminals on {host ?? "this computer"}: {ex.Message}");
        }
    }
}
