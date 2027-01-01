using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.Agents.Turns;

/// <summary>
/// Reduces each ACP chat's running turn to its work fold (<see cref="ChatTurnFold"/>, design §4.6),
/// from the <see cref="AcpService"/>'s own events. One per service: the daemon's <c>acp.*</c> handler
/// and the GUI's no-bridge <see cref="LocalAcpChannel"/> each hold one, so both send the same fold.
///
/// <para>
/// <see cref="Changed"/> is raised on the event's own thread with a whole snapshot: while the turn
/// runs, whenever a call starts or changes (never for streamed output or prose); once, final, when
/// it ends. A turn with no tool calls raises nothing unless the user stopped it.
/// </para>
/// <para>
/// Subscribe this BEFORE the owner's own handlers: a multicast delegate runs in subscription
/// order, so the final fold is then sent ahead of the owner's <c>acp.idle</c>.
/// </para>
/// </summary>
public sealed class AcpTurnTracker : IDisposable
{
    private readonly AcpService _service;
    private readonly TimeProvider _time;
    private readonly EventSubscriptionTracker _tracker = new();
    private readonly ConcurrentDictionary<string, ChatTurnFold> _folds = new(StringComparer.Ordinal);

    /// <summary>sessionId, snapshot. <see cref="ChatTurnFoldSnapshot.Final"/> on the turn's last one.</summary>
    public event Action<string, ChatTurnFoldSnapshot>? Changed;

    /// <summary>
    /// sessionId, what one call brought. Apart from the fold, which goes out whole on every change and would carry each
    /// call's output again every time.
    /// </summary>
    public event Action<string, ChatCallResult>? CallReported;

    public AcpTurnTracker(AcpService service, TimeProvider? time = null)
    {
        _service = service;
        _time = time ?? TimeProvider.System;
        Action<string, AgentTurnSnapshot> onBegan = OnTurnBegan;
        Action<string, string, JsonElement> onUpdate = OnUpdate;
        Action<string, string> onPermission = OnPermission;
        // Settled without the user's own answer: taken back, or allowed by a level or rule that came meanwhile.
        Action<string, string> onSettled = (sid, requestId) => NoteSettled(sid, requestId);
        Action<string, AcpAutoApproval> onAutoAnswered = (sid, approval) => NoteSettled(sid, approval.RequestId);
        Action<string, AgentTurnSnapshot> onIdle = OnIdle;
        Action<string, int?> onExited = (sid, _) => OnExited(sid);
        _tracker.Track(() => _service.TurnBegan += onBegan, () => _service.TurnBegan -= onBegan);
        _tracker.Track(() => _service.SessionUpdateReceived += onUpdate, () => _service.SessionUpdateReceived -= onUpdate);
        _tracker.Track(() => _service.PermissionRequested += onPermission, () => _service.PermissionRequested -= onPermission);
        _tracker.Track(() => _service.PermissionSettled += onSettled, () => _service.PermissionSettled -= onSettled);
        _tracker.Track(() => _service.PermissionAutoAnswered += onAutoAnswered, () => _service.PermissionAutoAnswered -= onAutoAnswered);
        _tracker.Track(() => _service.SessionIdle += onIdle, () => _service.SessionIdle -= onIdle);
        _tracker.Track(() => _service.SessionExited += onExited, () => _service.SessionExited -= onExited);
    }

    /// <summary>The text segment a delta streamed now belongs to (<c>acp.delta</c>'s <c>segKey</c>), or null.</summary>
    public string? SegmentKeyOf(string sessionId)
    {
        if (!_folds.TryGetValue(sessionId, out var fold)) return null;
        lock (fold) return fold.OpenSegmentKey;
    }

    /// <summary>The running turn's fold, for an attach to state; null when no turn with a fold is running.</summary>
    public ChatTurnFoldSnapshot? Current(string sessionId)
    {
        if (!_folds.TryGetValue(sessionId, out var fold)) return null;
        lock (fold) return fold.HasFold && !fold.Ended ? fold.Snapshot() : null;
    }

    /// <summary>One request is settled, with the option the user chose if they did. Others the turn asked stay open.</summary>
    public void NoteSettled(string sessionId, string requestId, string? optionId = null)
        => Mutate(sessionId, f => f.Settled(requestId, optionId));

    /// <summary>The chat was closed: its running turn, if any, is no one's to report.</summary>
    public void Forget(string sessionId) => _folds.TryRemove(sessionId, out _);

    private void OnTurnBegan(string sessionId, AgentTurnSnapshot state)
    {
        // A previous turn whose end was never heard still gets its final fold, so it settles on screen.
        if (_folds.TryGetValue(sessionId, out var previous) && previous.Ordinal < state.TurnOrdinal)
            Finish(sessionId, previous, ChatTurnStates.Completed);
        _folds[sessionId] = new ChatTurnFold(state.TurnOrdinal, _time);
    }

    private void OnUpdate(string sessionId, string kind, JsonElement update)
    {
        ChatCallResult? result = null;
        Mutate(sessionId, f =>
        {
            var changed = AcpTurnMapper.Apply(f, kind, update, out _);
            result = AcpTurnMapper.ResultOf(f, kind, update);
            return changed;
        });
        if (result is not null) CallReported?.Invoke(sessionId, result);
    }

    private void OnPermission(string sessionId, string requestJson)
        => Mutate(sessionId, f => AcpTurnMapper.ApplyPermission(f, requestJson));

    private void OnIdle(string sessionId, AgentTurnSnapshot state)
    {
        if (!_folds.TryGetValue(sessionId, out var fold)) return;
        // An idle that ended no turn of this fold (a resumed load's) leaves it running.
        if (state.CompletedOrdinal < fold.Ordinal) return;
        var outcome = state.LastOutcome is { } last && last.Ordinal == fold.Ordinal ? last.Outcome : null;
        Finish(sessionId, fold, ChatTurnStates.FromOutcome(outcome));
    }

    private void OnExited(string sessionId)
    {
        if (_folds.TryGetValue(sessionId, out var fold)) Finish(sessionId, fold, ChatTurnStates.Failed);
    }

    private void Finish(string sessionId, ChatTurnFold fold, string state)
    {
        ChatTurnFoldSnapshot? snapshot = null;
        lock (fold)
        {
            if (fold.End(state) && fold.HasFold) snapshot = fold.Snapshot();
        }
        _folds.TryRemove(new KeyValuePair<string, ChatTurnFold>(sessionId, fold));
        if (snapshot is not null) Changed?.Invoke(sessionId, snapshot);
    }

    private void Mutate(string sessionId, Func<ChatTurnFold, bool> change)
    {
        if (!_folds.TryGetValue(sessionId, out var fold)) return;
        ChatTurnFoldSnapshot? snapshot = null;
        lock (fold)
        {
            if (change(fold) && fold.HasFold) snapshot = fold.Snapshot();
        }
        if (snapshot is not null) Changed?.Invoke(sessionId, snapshot);
    }

    public void Dispose()
    {
        _tracker.Dispose();
        _folds.Clear();
    }
}
