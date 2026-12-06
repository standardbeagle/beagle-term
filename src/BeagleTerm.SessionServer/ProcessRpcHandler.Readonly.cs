using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Read-only terminals fed from a stream (docs/features/readonly-terminals.md):
/// <c>process.createReadonly</c> makes one, <c>process.feed</c> streams bytes into it.
///
/// <para>
/// A read-only terminal is a daemon-owned process entry with a screen and no child: a
/// <see cref="ManagedProcess"/> over a <see cref="FeedConnection"/>. Everything a reader does with a
/// terminal works unchanged — <c>term list</c>, <c>term read</c>, <c>term watch</c>, the dock, a desktop
/// tile, attach and reattach painting the current screen — because they all read the pump, and the fed
/// bytes go through the pump (and so through the same token and secret redaction as a program's output,
/// before the ring, the screen and every observer). Everything a writer does is refused: input from any
/// caller, the user's window included, is <c>read-only</c> (<see cref="TerminalInputWriter"/>).
/// </para>
/// <para>
/// <b>Who feeds.</b> Only its creator: the connection that created it, or a caller whose process token
/// proves it is the terminal that created it (security requirement 6 — never a claimed id). Anyone else is
/// <c>not-feeder</c>. When the creating connection goes, the feed ends: the terminal keeps its final screen,
/// reads idle with evidence "feed ended", and stays until the user (or anyone allowed to) closes it — or, if
/// it was created with <c>onEnd: "close"</c>, it exits (code 0) once the bytes it holds are on its screen.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>Live read-only terminals one daemon holds at once; the next create is refused (<c>too-many</c>).</summary>
    internal const int MaxReadonlyTerminals = 256;

    /// <summary>The longest base64 a feed may carry, so an oversized one is refused before it is decoded.</summary>
    private static readonly int MaxFeedBase64Chars = (FeedConnection.MaxChunkBytes + 2) / 3 * 4;

    /// <summary>What a read-only terminal's listing calls its program when no title is given.</summary>
    internal const string ReadonlyCommand = "readonly";

    /// <summary>
    /// The tag every read-only terminal carries, set by the daemon and refused from clients
    /// (<see cref="IsReservedTag"/>). It is how a read-only terminal is still known as one after the
    /// daemon that fed it is gone: tags are mirrored onto the desktop row bound to the process, and the
    /// row outlives the daemon, so restore can tell a tombstoned read-only tile from one it could
    /// restart (there is nothing to re-run, and its feeder owns it).
    /// </summary>
    internal const string ReadonlyTag = "beagle:readonly";

    /// <summary>Who created a read-only terminal, and what its end does.</summary>
    private sealed record Feeder(string ClientId, string? ProcessId, bool CloseOnEnd);

    private readonly ConcurrentDictionary<string, Feeder> _feeders = new(StringComparer.Ordinal);

    /// <summary>
    /// Asks every window to place a terminal on a desktop (<c>desktop.placeRequested</c>); returns how many
    /// windows were told. Wired by <see cref="SessionServer"/> to the desktop feed's window subscriptions.
    /// </summary>
    internal Func<string, object, int>? NotifyWindows { get; set; }

    /// <summary>Test seam: makes the read-only terminal without a session manager.</summary>
    internal Func<string, string, int, int, ManagedProcess>? CreateFeedOverride { get; set; }

    private void RegisterReadonlyMethods()
    {
        Register("process.createReadonly", RpcWork.Plumbing, HandleCreateReadonly);
        Register("process.feed", RpcWork.Plumbing, HandleFeed);
        // Its terminals are fed with process.feed, refuse input, and carry the daemon's beagle:readonly tag.
        Feature("process.createReadonly.feed");
    }

    /// <summary>Whether <paramref name="processId"/> is a read-only terminal this daemon still holds a feeder for.</summary>
    internal bool IsFeedTerminal(string processId) => _feeders.ContainsKey(processId);

    /// <summary>
    /// <c>process.createReadonly {sessionManagerId, title?, cols?, rows?, onEnd?: "keep"|"close", desktop?, tags?}</c>
    /// → <c>{processId, sessionManagerId, command, title, readonly: true, onEnd, placeRequested?}</c>. With
    /// <c>desktop</c> (a desktop reference, resolved by the window) the windows are asked to show it there;
    /// <c>placeRequested</c> says how many were told. Without, it waits in the dock's Unplaced list.
    /// </summary>
    private async Task HandleCreateReadonly(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var sessionManagerId = request.GetStringParam("sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionManagerId' parameter", ct);
            return;
        }
        SessionManagerInstance? sm = null;
        if (CreateFeedOverride is null && !_sessionManagers.TryGetValue(sessionManagerId, out sm))
        {
            await ReplySessionManagerNotFoundAsync(client, request, sessionManagerId, ct);
            return;
        }

        var cols = GetIntParam(request, "cols") is int c and > 0 ? c : 120;
        var rows = GetIntParam(request, "rows") is int r and > 0 ? r : 40;
        if (!TerminalGeometry.IsValid(cols, rows))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, TerminalGeometry.InvalidMessage, ct);
            return;
        }

        var onEnd = request.GetStringParam("onEnd") ?? "keep";
        if (onEnd is not ("keep" or "close"))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "onEnd must be \"keep\" or \"close\"", new { reason = "bad-on-end" }, ct);
            return;
        }

        var desktop = request.GetStringParam("desktop") is { } d && d.Trim() is { Length: > 0 } dt
            ? new string(dt.Where(ch => !char.IsControl(ch)).Take(MaxPaneTitleChars).ToArray())
            : null;

        var (tags, tagsError) = ReadTags(request, "tags");
        if (tags is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, tagsError!, new { reason = "bad-tags" }, ct);
            return;
        }

        // Bounded: each holds a screen and up to a feed buffer. Entries for terminals that are gone are dropped first.
        foreach (var id in _feeders.Keys)
            if (!_processIndex.ContainsKey(id)) _feeders.TryRemove(id, out _);
        if (_feeders.Count >= MaxReadonlyTerminals)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"At most {MaxReadonlyTerminals} read-only terminals at once; close some first", new { reason = "too-many" }, ct);
            return;
        }

        var title = Title(request);
        var command = title ?? ReadonlyCommand;
        ManagedProcess managed;
        try
        {
            managed = CreateFeedOverride is { } make
                ? make(sessionManagerId, command, cols, rows)
                : sm!.CreateFeedProcess(command, cols, rows, OnProcessExited);
        }
        catch (InvalidOperationException ex)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ex.Message, new { reason = "stopping" }, ct);
            return;
        }

        // A tmux pane of its own window, like every terminal: list-panes shows it, and its title is the tab's.
        var pane = _panes.Allocate();
        _panes.Bind(managed.Id, pane, window: pane, title: title);
        _feeders[managed.Id] = new Feeder(client.Id, CallerIdentity.Of(client, request).ProcessId, onEnd == "close");
        _processIndex.TryAdd(managed.Id, managed);
        SetInitialTags(managed.Id, [ReadonlyTag, .. tags.Take(MaxTags - 1)]);
        WireIndexed(managed);
        // Nobody holds it yet: the creator feeds, it does not read. A window that shows it attaches, and
        // the bytes fed meanwhile are on the screen it paints.
        managed.AttachAndStartReading(null);
        // The creator may already be gone (a create that outlived its connection): its feed ends now.
        if (client.DisconnectCleanupStarted) EndFeed(managed.Id);
        ServerLog.Log($"process.createReadonly: id={managed.Id} sm={sessionManagerId} onEnd={onEnd} desktop={(desktop is null ? "-" : "named")}");

        int? placeRequested = null;
        if (desktop is not null)
        {
            try
            {
                placeRequested = NotifyWindows?.Invoke("desktop.placeRequested", new
                {
                    process = managed.Id,
                    desktop,
                    sessionManagerId = managed.Model.SessionManagerId,
                    command = managed.Model.Command,
                    args = Array.Empty<string>(),
                    title,
                    @readonly = true,
                }) ?? 0;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"process.createReadonly: place request failed: {ex.GetType().Name}");
                placeRequested = 0;
            }
        }

        await client.ReplyAsync(request, new
        {
            processId = managed.Id,
            sessionManagerId = managed.Model.SessionManagerId,
            command,
            title,
            @readonly = true,
            onEnd,
            paneId = PaneRegistry.PaneId(pane),
            placeRequested,
        }, ct);
    }

    /// <summary>
    /// <c>process.feed {processId, data?, eof?}</c> → <c>{processId, accepted, ended}</c>. <c>data</c> is base64,
    /// at most <see cref="FeedConnection.MaxChunkBytes"/> decoded. The reply comes once the bytes are taken, which
    /// is late while the terminal has <see cref="FeedConnection.PauseBytes"/> unread: that wait is the throttle,
    /// so a feeder sends its next chunk after the reply. <c>eof</c> ends the feed after this chunk.
    /// </summary>
    private async Task HandleFeed(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'processId' parameter", ct);
            return;
        }
        if (!_processIndex.TryGetValue(processId, out var managed))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Process '{processId}' not found",
                new { processId, daemonInstanceId = SessionServer.InstanceId, reason = "not-found" }, ct);
            return;
        }
        if (managed.Feed is not { } feed || !_feeders.TryGetValue(processId, out var feeder))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "That terminal is not a read-only terminal; type into it with process.input", new { reason = "not-readonly" }, ct);
            return;
        }
        // The creator only: its connection, or the terminal that created it, proved by its token.
        var callerPid = CallerIdentity.Of(client, request).ProcessId;
        if (client.Id != feeder.ClientId && (callerPid is null || callerPid != feeder.ProcessId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Only the client that created this read-only terminal may feed it", new { reason = "not-feeder" }, ct);
            return;
        }

        var data = request.GetStringParam("data");
        if (data is { Length: > 0 } && data.Length > MaxFeedBase64Chars)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"At most {FeedConnection.MaxChunkBytes} bytes per feed", new { reason = "too-large", maxBytes = FeedConnection.MaxChunkBytes }, ct);
            return;
        }
        byte[] bytes;
        try { bytes = string.IsNullOrEmpty(data) ? [] : Convert.FromBase64String(data); }
        catch (FormatException)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "'data' must be base64", new { reason = "bad-input" }, ct);
            return;
        }
        if (bytes.Length > FeedConnection.MaxChunkBytes)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"At most {FeedConnection.MaxChunkBytes} bytes per feed", new { reason = "too-large", maxBytes = FeedConnection.MaxChunkBytes }, ct);
            return;
        }

        FeedConnection.FeedResult result;
        try { result = await feed.FeedAsync(bytes, ct); }
        catch (OperationCanceledException) { return; }
        if (result == FeedConnection.FeedResult.Ended)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "The feed has ended", new { reason = "ended" }, ct);
            return;
        }
        var eof = request.GetParam("eof") is { ValueKind: JsonValueKind.True };
        if (eof) EndFeed(processId);
        await client.ReplyAsync(request, new { processId, accepted = bytes.Length, ended = eof }, ct);
    }

    /// <summary>Ends a read-only terminal's feed: kept with its final screen, or closed, as it was created.</summary>
    private void EndFeed(string processId)
    {
        if (!_feeders.TryGetValue(processId, out var feeder)) return;
        if (!_processIndex.TryGetValue(processId, out var managed) || managed.Feed is not { } feed) return;
        if (feed.IsEnded && !feeder.CloseOnEnd) return;
        feed.End(close: feeder.CloseOnEnd);
        ServerLog.Log($"process.feed: {processId} ended ({(feeder.CloseOnEnd ? "closing" : "kept")})");
        // Its activity is now "idle, feed ended": tell watchers and the activity publisher without waiting a tick.
        NudgeActivity();
    }

    /// <summary>A client went away: every feed it created ends (its terminals stay, unless created to close).</summary>
    private void EndFeedsOf(string clientId)
    {
        foreach (var (processId, feeder) in _feeders)
            if (feeder.ClientId == clientId) EndFeed(processId);
    }

    /// <summary>Whether a listing should say "read-only" / "ended" for this process (null when it is neither).</summary>
    private static bool? ReadonlyFlag(ManagedProcess managed) => managed.IsReadOnly ? true : null;

    private static bool? FeedEndedFlag(ManagedProcess managed) => managed.Feed is { IsEnded: true } ? true : null;
}
