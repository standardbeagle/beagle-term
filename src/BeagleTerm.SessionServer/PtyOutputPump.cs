using BeagleTerm.Utilities;
using System.Buffers;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The output half of a daemon-owned PTY: the ring, the server-side screen, who is attached, and
/// the one state machine that decides what reaches them and in what order. Both PTY id-spaces —
/// <see cref="ManagedSession"/> (<c>session.*</c>) and <see cref="ManagedProcess"/>
/// (<c>process.*</c>) — own one of these.
///
/// <para>
/// It used to be written out twice, once per id-space, and the copies drifted: only the
/// <c>process.*</c> copy had forwarding (background/foreground), the pipes transcript epoch and
/// the drop-marker suppression; the attach paint was ordered against the live drain in one copy
/// first and fixed in the other later; the pipes claim held nothing while the screen claim held
/// everything. One contract, one mechanism — the differences between the two id-spaces are the
/// options here, not a second copy.
/// </para>
///
/// <para><b>Modes.</b></para>
/// <list type="bullet">
/// <item><b>Screen</b> (a terminal): every chunk feeds a <see cref="PtyScreen"/>; a resume PAINTS
/// that screen and drops the ring through the snapshot's watermark; the ring is a hand-off buffer
/// and the fallback; delivered chunks are removed; an overflow is announced in-stream with a
/// truncation marker.</item>
/// <item><b>Pipes</b> (a line protocol, <c>/claude</c>): no screen — the ring is the retained
/// transcript and the mechanism. Delivery advances a watermark instead of removing; every claim
/// resets it and bumps an epoch, so the new reader is replayed from the top; no marker is ever
/// written into the protocol stream.</item>
/// </list>
///
/// <para><b>Reply-gated replay.</b> A claim (<see cref="TryClaim"/> with <c>holdForPaint</c>)
/// holds ALL delivery until <see cref="ResumeAsync"/> runs. The attach handlers write their reply
/// between the two, so nothing — no paint, no transcript replay, no live chunk — can reach the
/// client before the reply that tells it which id the output belongs to. A caller that claims
/// with the hold must call <see cref="ResumeAsync"/>, in a <c>finally</c>, or the output stalls.
/// </para>
///
/// <para><b>Ordering.</b> Every chunk goes through the ring (under <c>_lock</c>, with the screen
/// fed from the same chunk) and is then drained; the drain and the resume paint both run under
/// <c>_deliverGate</c>, so buffered output precedes live output with no gap and no duplicate. No
/// await is ever held across <c>_lock</c>. A send into a dead transport releases the client and
/// keeps the unsent tail for the next attach (the VPN-blip contract).</para>
///
/// <para><b>Notices that go first.</b> A notice the output must not overtake (a queued prompt was sent,
/// before its answer) holds delivery from <see cref="HoldForNotice"/> until <see cref="NoticeSent"/>. The
/// chunks wait in the ring; the read loop does not (docs/states/sent-notice-first.md).</para>
///
/// <para><b>Flow control.</b> A holder that acknowledges what it has consumed
/// (<see cref="AckOutput"/>) gets a credit window: the pump counts the bytes of every confirmed
/// send, the holder's acks subtract, and while more than <see cref="OutputAckWindow"/> is
/// unacknowledged the read loop waits in <see cref="WaitForOutputWindowAsync"/> before its next
/// read. The PTY's own buffer then fills and the program blocks in <c>write</c> — which is what
/// makes Ctrl+C land at once instead of behind megabytes already on their way to a terminal
/// (perf-pty-throughput.spec.ts measured 8.6 MB in flight and 4 s to quiet). The window counts
/// bytes wherever they are: in the GUI backend's socket queue, the browser, or xterm's parser.
/// Measuring only xterm's backlog missed the case that overflowed the GUI's per-client queue and
/// dropped the page — a page draining slower than xterm parses has no xterm backlog at all.
/// Delivery is never what is held: the ring evicts when full, so holding delivery would drop
/// output, while holding the reader loses nothing.</para>
///
/// <para>Off until the holder's first ack, so a client that never acks (the <c>/claude</c> pipe
/// reader, an older page) is never throttled. Only the holder's acks count, and the window never
/// outlives the claim — every claim, release, background and dead send turns it off, so a
/// detached program runs freely (ownership is not lifetime). A reader held for
/// <see cref="OutputAckStallLimit"/> with no ack at all (a lost stream, a page that died
/// mid-flood, a count that drifted) turns flow control off for the rest of the claim and logs it:
/// the worst case is the old behaviour, never a stuck or throttled program.</para>
/// </summary>
internal sealed class PtyOutputPump
{
    private readonly object _lock = new();
    private readonly DetachOutputRing _ring;
    private readonly PtyScreen _screen;
    private readonly bool _hasScreen;
    private readonly string _label;
    private readonly OutputNotificationFrame _frame;

    /// <summary>
    /// Most raw bytes one notification carries when a backlog drains as a run of chunks
    /// (<see cref="DetachOutputRing.TryPeekRun"/>). A page: a run never crosses one, and its frame
    /// (~44 KB of base64, in a 64 KB pooled buffer) stays off the large object heap.
    /// </summary>
    internal const int MaxCoalescedBytes = DetachOutputRing.PageSize;

    // Serializes the two deliverers (the resume paint/replay, and the post-append drain).
    // Dropped, never disposed: disposing a SemaphoreSlim abandons its queued async waiters (an
    // attach parked behind an in-flight drain never returned and heartbeated $/progress forever).
    // A semaphore whose wait handle was never touched owns nothing unmanaged.
    private readonly SemaphoreSlim _deliverGate = new(1, 1);

    private volatile ServerClient? _client;
    private bool _forwarding = true;
    // Set by a claim that holds for its paint; cleared once the resume has run. While set the
    // drain holds everything: a paint is only correct if the client has seen nothing yet, and a
    // replay must not overtake the attach reply. Guarded by _lock.
    private bool _paintPending;

    // Screen mode: the newest ring seq whose chunk restored a nested alternate screen and has not
    // yet been covered by a repaint or a resume paint, or -1. Guarded by _lock.
    private long _repaintOwedThroughSeq = -1;

    /// <summary>
    /// Resumes owed: one per held claim (and per <see cref="ResumeForwardingAsync"/>), each run
    /// after its own claim's reply. Only the resume that brings this to zero paints and releases
    /// the hold — an earlier claim's late resume would otherwise paint a NEWER holder and release
    /// its hold before that holder's reply was written, so live output overtook the reply.
    /// </summary>
    private int _resumesOwed;
    // Pipes only: the highest ring seq confirmed sent to the CURRENT claim's reader, and the claim
    // it belongs to (a send in flight across a claim must not move the new claim's watermark).
    private long _deliveredThroughSeq = -1;
    private long _claimEpoch;

    // Flow control (see the class remarks). Guarded by _lock. The signal is created by a waiting
    // reader and completed by every ack and by whatever turns flow control off.
    private bool _acksEnabled;
    private long _unackedBytes;
    private TaskCompletionSource? _ackSignal;
    // How much of what the holder still owes the reader does not wait for (StopWaitingForBacklog).
    private long _passedOver;

    // The program's end (docs/states/last-output.md). Guarded by _lock.
    private bool _programEnded;
    private bool _ended;
    private bool _repaintLacksLines;
    private bool _repaintLeftUnsaid; // the last repaint built lacks lines and does not say so
    private TaskCompletionSource? _resumesSettled;

    // Notices on their way to the holder that the output must not overtake. Guarded by _lock.
    private int _noticesOwed;
    private TaskCompletionSource? _noticesSettled;

    /// <summary>Unacknowledged bytes past which the reader waits. Settable for tests.</summary>
    internal long OutputAckWindow { get; set; } = 512 * 1024;

    /// <summary>How long a held reader waits with no ack before flow control is turned off.</summary>
    internal TimeSpan OutputAckStallLimit { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The clock <see cref="OutputAckStallLimit"/>, <see cref="WindowReturnLimit"/> and <see cref="TerminalQuestions.WindowReplies"/>
    /// are measured on. Settable for tests, before output flows.
    /// </summary>
    internal TimeProvider StallClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// True while a held reader is waiting on an ack, its stall timer armed (both happen under the
    /// lock). Tests use it to advance a fake clock only once the reader is waiting again.
    /// </summary>
    internal bool ReaderAwaitingAck { get { lock (_lock) return _ackSignal is not null; } }

    /// <summary>Whether the holder is acknowledging output (diagnostics and tests).</summary>
    internal bool OutputAcksEnabled { get { lock (_lock) return _acksEnabled; } }

    /// <summary>Bytes sent to the holder and not yet acknowledged (diagnostics and tests).</summary>
    internal long UnackedOutputBytes { get { lock (_lock) return _unackedBytes; } }

    // UTC ticks of the last chunk read, 0 before any. A plain timestamp write per chunk: classification
    // reads it on a poll, never on the read path (the throughput comment on Append is why).
    private long _lastOutputTicks;

    /// <summary>When output last arrived, or null if the program has not written anything yet.</summary>
    public DateTime? LastOutputAt =>
        Interlocked.Read(ref _lastOutputTicks) is var t and > 0 ? new DateTime(t, DateTimeKind.Utc) : null;

    /// <param name="label">"Session id" / "Process id" — names the PTY in the daemon log.</param>
    /// <param name="hasScreen">Screen mode (a terminal) or pipes mode (a line protocol).</param>
    /// <param name="frame">The output notification each chunk (or run of chunks) is sent as.</param>
    public PtyOutputPump(string label, bool hasScreen, int cols, int rows,
        long ringMaxBytes, int ringMaxChunks, OutputNotificationFrame frame)
    {
        _label = label;
        _hasScreen = hasScreen;
        _frame = frame;
        // A pipe's ring is replayed from its head, so the head is kept on a line boundary.
        _ring = new DetachOutputRing(ringMaxBytes, ringMaxChunks, lineProtocol: !hasScreen);
        _screen = new PtyScreen(label, cols, rows);
        _questions = new TerminalQuestions(new ClockOf(this));
    }

    public bool HasScreen => _hasScreen;

    /// <summary>
    /// What a screen's frames are numbered from: when this pump began, in microseconds. After a live upgrade or a crash the
    /// terminal has a new pump and a new ring that counts from 0, and a reply still on its way to an earlier frame must not
    /// carry the number of a new one (<see cref="AnsweredQuestions"/>). No terminal is read a million times a second, and the page counts exactly this far.
    /// </summary>
    private readonly long _firstFrameNumber = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    private readonly TerminalQuestions _questions;
    private Action<string>? _answer;

    /// <summary>
    /// Writes the daemon's own answer to a question of the program that no window will reply to (<see cref="TerminalQuestions"/>).
    /// Called under the lock: it must not block. Without it nothing is answered. Set before output flows. Screen mode only.
    /// </summary>
    internal Action<string>? Answer
    {
        get => _answer;
        set
        {
            _answer = value;
            // Of live output alone: what a screen is seeded with asked its questions long ago.
            _screen.AnswerObserver = value is null ? null : reply => { if (_live) _questions.Asked(_ring.NewestSeq, reply, _screen.Cols, _screen.Rows); };
        }
    }

    private bool _live; // guarded by _lock

    /// <summary>Under the lock: whether a window is there to be given the next chunk as it is, so that it replies.</summary>
    private bool WindowHearsLocked => _client is { IsLiveHolder: true } && _forwarding && !_paintPending;

    /// <summary>Under the lock: no window replies any more to what was asked up to this chunk.</summary>
    private void AnswerThroughLocked(long seq)
    {
        if (_answer is not { } write) return;
        foreach (var reply in _questions.Settle(seq)) write(reply);
    }

    private ITimer? _overdue; // guarded by _lock, as is _overdueSet
    private bool _overdueSet;

    /// <summary>Under the lock: a window has been given a question. It is looked at again when the window's time is over.</summary>
    private void WatchQuestionsLocked()
    {
        if (_overdueSet || _answer is null || _questions.UntilOverdue() is not { } left) return;
        _overdueSet = true;
        _overdue ??= StallClock.CreateTimer(CallbackGuard.ForTimer("terminal questions", m => ServerLog.Log(m), AnswerOverdue), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _overdue.Change(left, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// The window holds the terminal and does not reply (<see cref="TerminalQuestions.WindowReplies"/>). Every open question is
    /// answered, also a newer one: a frame can hold both, and a reply names its question by the frame alone.
    /// </summary>
    private void AnswerOverdue()
    {
        lock (_lock)
        {
            _overdueSet = false;
            if (_questions.UntilOverdue() == TimeSpan.Zero) AnswerThroughLocked(_ring.NewestSeq);
            else WatchQuestionsLocked();
        }
    }

    /// <summary>
    /// A window's automatic reply is about to be written: what the program is told (<see cref="TerminalQuestions.Replied"/>).
    /// Null: its question is settled, and the reply would be typed.
    /// </summary>
    internal string? ReplyTo(AnswerName name)
    {
        // Numbered by an earlier pump of this terminal: not a question of this one.
        if (_answer is null || name.Seq < _firstFrameNumber) return name.Text;
        lock (_lock) return _questions.Replied(name.Seq - _firstFrameNumber, name.Text, (name.Cols, name.Rows), (_screen.Cols, _screen.Rows));
    }

    /// <summary>Input that names no question is about to be written (<see cref="TerminalQuestions.Typed"/>).</summary>
    internal void NoteTyped(ReadOnlySpan<byte> input)
    {
        if (_answer is null || !input.Contains((byte)0x1b)) return;
        lock (_lock) if (_questions.AnyOpen) _questions.Typed(System.Text.Encoding.Latin1.GetString(input));
    }

    /// <summary><see cref="StallClock"/>, which a test sets after the pump is built.</summary>
    private sealed class ClockOf(PtyOutputPump pump) : TimeProvider
    {
        public override long GetTimestamp() => pump.StallClock.GetTimestamp();
        public override long TimestampFrequency => pump.StallClock.TimestampFrequency;
    }

    /// <summary>See <see cref="PtyScreen.OscObserver"/>. Screen mode only: a pipe has no terminal to write OSC to.</summary>
    public Action<string>? OscObserver
    {
        get => _screen.OscObserver;
        set => _screen.OscObserver = value;
    }

    /// <summary>See <see cref="PtyScreen.BellObserver"/>. Screen mode only.</summary>
    public Action? BellObserver
    {
        get => _screen.BellObserver;
        set => _screen.BellObserver = value;
    }

    /// <summary>
    /// See <see cref="PtyScreen.ScreenOwners"/>. Screen mode only. Set under the lock: the feed reads it there.
    /// </summary>
    public XTerm.IScreenOwnerSource? ScreenOwners
    {
        get { lock (_lock) return _screen.ScreenOwners; }
        set { lock (_lock) _screen.ScreenOwners = value; }
    }

    /// <summary>See <see cref="PtyScreen.ResetObserver"/>. Screen mode only.</summary>
    public Action? ResetObserver
    {
        get => _screen.ResetObserver;
        set => _screen.ResetObserver = value;
    }

    /// <summary>Id of the attached client, or null.</summary>
    public string? AttachedClientId { get { lock (_lock) return _client?.Id; } }

    public bool HasClient => _client is not null;

    /// <summary>How long a terminal handed over waits for the window that held it.</summary>
    internal static readonly TimeSpan WindowReturnLimit = TimeSpan.FromMinutes(1);

    private long? _keptForWindowSince; // guarded by _lock

    /// <summary>
    /// The user's window held this terminal in the daemon it was handed over from, and cannot have attached here yet: until a
    /// client attaches, or for <see cref="WindowReturnLimit"/>, it is guarded as that window's (<see cref="GuardedBy"/>).
    /// </summary>
    internal void KeepForWindow()
    {
        lock (_lock) if (_client is null) _keptForWindowSince = StallClock.GetTimestamp();
    }

    private bool KeptForWindowLocked =>
        _client is null && _keptForWindowSince is { } since && StallClock.GetElapsedTime(since) < WindowReturnLimit;

    /// <summary>
    /// Whom <see cref="OwnershipGuard"/> asks about: the attached client, else <see cref="OwnershipGuard.ReturningWindow"/>
    /// while the terminal is kept for the window (<see cref="KeepForWindow"/>), else null.
    /// </summary>
    internal string? GuardedBy
    {
        get { lock (_lock) return _client?.Id ?? (KeptForWindowLocked ? OwnershipGuard.ReturningWindow : null); }
    }

    /// <summary>The same with a client whose connection has ended read as nobody.</summary>
    internal string? LiveGuardedBy
    {
        get
        {
            lock (_lock)
                return _client is { } holder ? holder.IsLiveHolder ? holder.Id : null
                    : KeptForWindowLocked ? OwnershipGuard.ReturningWindow : null;
        }
    }

    /// <summary>Whether the user's window holds it, or it is kept for one: what a successor is told.</summary>
    internal bool IsWindowHeld
    {
        get { lock (_lock) return _client is { } holder ? holder.IsLiveHolder && (holder.IsWindow || holder.IsReturningWindow) : KeptForWindowLocked; }
    }

    /// <summary>The attached client, or null. Read without the lock (the field is volatile): a holder for a side notification.</summary>
    internal ServerClient? Client => _client;

    public long BufferedBytes { get { lock (_lock) return _ring.BufferedBytes; } }

    public int BufferedChunkCount { get { lock (_lock) return _ring.Count; } }

    public long DroppedBytes { get { lock (_lock) return _ring.DroppedBytes; } }

    /// <summary>Storage the ring holds (pages + slots), as opposed to what it buffers. Diagnostics and tests.</summary>
    internal long RingRetainedBytes { get { lock (_lock) return _ring.RetainedBytes; } }

    /// <summary>Exposed for the dispose-does-not-strand-a-waiter test only.</summary>
    internal SemaphoreSlim DeliverGateForTest => _deliverGate;

    /// <summary>
    /// Binds the first holder of a brand-new PTY, with nothing to paint and nothing held. Null
    /// starts with nobody attached (output buffers until someone claims it). It is listed, and may have been
    /// answered for, before its output is read: a window that has attached to it by then keeps it.
    /// <paramref name="holdsSeed"/>: the holder already shows everything the ring holds so far (a chat
    /// started again under its own id), so delivery begins after it.
    /// </summary>
    public void BindInitial(ServerClient? client, bool holdsSeed = false)
    {
        lock (_lock)
        {
            _client ??= client;
            if (client is not null && ReferenceEquals(_client, client) && holdsSeed) _deliveredThroughSeq = _ring.NewestSeq;
        }
    }

    /// <summary>Makes <paramref name="client"/> the holder of a PTY that is not read yet, unless someone has taken it.</summary>
    public void HoldIfFree(ServerClient client)
    {
        lock (_lock)
        {
            _client ??= client;
            _keptForWindowSince = null;
        }
    }

    /// <summary>
    /// Makes <paramref name="client"/> the holder. Refused when a live, healthy client other than
    /// it holds the PTY and <paramref name="takeover"/> does not NAME that holder (see
    /// <see cref="AttachTakeover"/>); a null holder, or one that is no longer a live holder
    /// (<see cref="ServerClient.IsLiveHolder"/> — its read loop has ended), is taken over, and the client that
    /// already holds it may always re-claim.
    /// </summary>
    /// <param name="holdForPaint">
    /// Hold all delivery until <see cref="ResumeAsync"/> (reply-gated replay — see the class
    /// remarks). False only when nothing is to be painted or replayed (a brand-new PTY).
    /// </param>
    /// <param name="admit">
    /// The owner's own condition and bookkeeping, run under the pump's lock after the holder check
    /// and before anything changes; returning false refuses the claim. A process's state
    /// transition goes here, so a refused transition leaves the holder untouched.
    /// </param>
    /// <param name="onNewestPage">
    /// A chat's window that asks for older pages itself: the replay is the newest one, and this is told the cursor for what is in
    /// front of it. Null: everything that is held.
    /// </param>
    /// <param name="displaced">The live holder the takeover displaced, for the caller to notify.</param>
    public bool TryClaim(ServerClient client, string? takeover, bool holdForPaint, Func<bool>? admit,
        out ServerClient? displaced, Action<string?>? onNewestPage = null)
    {
        displaced = null;
        lock (_lock)
        {
            var holder = _client;
            if (holder is not null && holder.IsLiveHolder && !ReferenceEquals(holder, client))
            {
                if (takeover is null || !string.Equals(takeover, holder.Id, StringComparison.Ordinal))
                    return false; // someone live holds it, and the caller did not name them
                displaced = holder;
            }
            // Kept for the user's window: no terminal's program takes it first.
            if (KeptForWindowLocked && client.IsProcessCaller) return false;

            if (admit is not null && !admit())
            {
                displaced = null;
                return false;
            }

            // A pipes claim replays the transcript from the top — for EVERY claim, including the
            // client that already holds it. The ServerClient is the GUI backend's bridge, a
            // multiplexer whose identity survives a page reload, so "same client" cannot mean
            // "same reader". Duplication is prevented by who claims (only a fresh, empty panel
            // sends process.attach for a pipe), not by identity.
            if (!_hasScreen)
            {
                _ring.DropPassing(); // they were for the reader before this one
                _deliveredThroughSeq = -1;
                if (onNewestPage is not null)
                {
                    (_deliveredThroughSeq, var before) = _ring.NewestPage(ChatPage.Chars);
                    onNewestPage(before);
                }
                _claimEpoch++; // a send already in flight belongs to the previous claim
            }

            if (KeptForWindowLocked) client.TakeForReturningWindow(StallClock);
            _client = client;
            _keptForWindowSince = null;
            _forwarding = true;
            _paintPending = holdForPaint;
            if (holdForPaint)
            {
                _resumesOwed++;
                AnswerThroughLocked(_ring.NewestSeq); // its terminal starts from the paint, which holds no question
            }
            _repaintLacksLines = false; // that was the last holder's; this one has yet to be painted
            ClearOutputAcksLocked(); // a new holder has a new terminal and no backlog yet
        }
        return true;
    }

    /// <summary>Releases whoever holds it (detach).</summary>
    public void Release()
    {
        lock (_lock)
        {
            _client = null;
            _forwarding = false;
            _paintPending = false; // a hold with no holder is a stall waiting to confuse someone
            ClearOutputAcksLocked();
            AnswerThroughLocked(_ring.NewestSeq);
        }
    }

    /// <summary>
    /// Releases <paramref name="client"/>'s hold iff it is still the holder. Disconnect cleanup
    /// runs after the socket dies and a reconnecting client can claim in between; an unconditional
    /// release would then tear down the FRESH attachment.
    /// </summary>
    public bool ReleaseIf(ServerClient client) => ReleaseIf(holder => ReferenceEquals(holder, client));

    /// <inheritdoc cref="ReleaseIf(ServerClient)"/>
    public bool ReleaseIf(string clientId) => ReleaseIf(holder => holder.Id == clientId);

    private bool ReleaseIf(Func<ServerClient, bool> isHolder)
    {
        lock (_lock)
        {
            if (_client is not { } holder || !isHolder(holder)) return false;
            _client = null;
            _forwarding = false;
            _paintPending = false;
            ClearOutputAcksLocked();
            AnswerThroughLocked(_ring.NewestSeq);
            return true;
        }
    }

    /// <summary>Stops delivering (background): output buffers, the holder is kept.</summary>
    public void PauseForwarding()
    {
        lock (_lock)
        {
            _forwarding = false;
            _paintPending = false;
            ClearOutputAcksLocked(); // nothing is delivered to fall behind on
            AnswerThroughLocked(_ring.NewestSeq);
        }
    }

    /// <summary>
    /// The holder has consumed <paramref name="bytes"/> more of what was sent to it. The first ack
    /// of a claim turns the credit window on (and counts from then: what was in flight before it
    /// is not owed). From anyone but the holder it changes nothing.
    /// </summary>
    public bool AckOutput(ServerClient client, long bytes)
    {
        TaskCompletionSource? signal;
        lock (_lock)
        {
            if (!ReferenceEquals(_client, client)) return false;
            if (!_acksEnabled)
            {
                _acksEnabled = true;
                _unackedBytes = 0;
            }
            else
            {
                // Clamped: an ack for bytes sent before the window opened is not credit to bank.
                _unackedBytes = Math.Max(0, _unackedBytes - Math.Max(0, bytes));
                _passedOver = Math.Max(0, _passedOver - Math.Max(0, bytes));
            }
            signal = _ackSignal;
            _ackSignal = null;
        }
        signal?.TrySetResult(); // the reader re-checks the window
        return true;
    }

    /// <summary>The holder will ack no more (its terminal is gone): read freely again.</summary>
    public bool StopOutputAcks(ServerClient client)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_client, client) || !_acksEnabled) return false;
            ClearOutputAcksLocked();
            return true;
        }
    }

    private bool HeldLocked => _acksEnabled && _unackedBytes > OutputAckWindow && _passedOver == 0;

    /// <summary>
    /// The reader goes on without waiting for the holder until the holder has read what it was sent so far. For Ctrl+C: whoever
    /// presses it wants out of the output, and the program only gets the key (Windows), or its last line is only reached, once
    /// the rest has been read. What the holder's buffer then cannot keep is said in the terminal, with its current screen.
    /// It counts too when the reader is not held at that instant: with a slow window it is held again a moment later, by the same
    /// backlog.
    /// </summary>
    /// <returns>Whether the reader was held until now.</returns>
    public bool StopWaitingForBacklog()
    {
        TaskCompletionSource? signal;
        lock (_lock)
        {
            if (!_acksEnabled) return false;
            var held = HeldLocked;
            _passedOver = _unackedBytes;
            if (!held) return false;
            signal = _ackSignal;
            _ackSignal = null;
        }
        signal?.TrySetResult();
        return true;
    }

    /// <summary>
    /// Completes at once unless more than <see cref="OutputAckWindow"/> is unacknowledged; then
    /// when acks bring it back under, flow control is turned off, or no ack arrives for
    /// <see cref="OutputAckStallLimit"/>. The read loop calls this before every read.
    /// </summary>
    public Task WaitForOutputWindowAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!HeldLocked) return Task.CompletedTask;
        }
        return WaitForCreditAsync(cancellationToken);
    }

    private async Task WaitForCreditAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TaskCompletionSource signal;
            Task waiting;
            lock (_lock)
            {
                if (!HeldLocked) return;
                signal = _ackSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Armed under the lock, so a reader seen waiting (ReaderAwaitingAck) has its timer running.
                waiting = signal.Task.WaitAsync(OutputAckStallLimit, StallClock, cancellationToken);
            }
            try
            {
                // Each ack completes the signal, so the stall clock restarts with every ack.
                await waiting;
            }
            catch (TimeoutException)
            {
                long unacked;
                lock (_lock)
                {
                    if (!_acksEnabled || !ReferenceEquals(_ackSignal, signal)) continue;
                    unacked = _unackedBytes;
                    ClearOutputAcksLocked();
                }
                ServerLog.Log($"{_label}: no output ack in {OutputAckStallLimit.TotalSeconds:0}s with {unacked} bytes unacknowledged; flow control off for this claim");
                return;
            }
        }
    }

    /// <summary>Under the lock, after a confirmed send to the claim it was taken for.</summary>
    private void CountSentLocked(ServerClient? client, long claimEpoch, long rawBytes)
    {
        if (_acksEnabled && claimEpoch == _claimEpoch && ReferenceEquals(client, _client))
            _unackedBytes += rawBytes;
    }

    private void ClearOutputAcksLocked()
    {
        _acksEnabled = false;
        _unackedBytes = 0;
        _passedOver = 0;
        var signal = _ackSignal;
        _ackSignal = null;
        signal?.TrySetResult(); // continuations run asynchronously, never under _lock
    }

    /// <summary>
    /// Resumes delivering to the holder (foreground) and brings it up to date the way an attach
    /// does. Forwarding is resumed BEFORE the resume runs: it is the serialization point, so a
    /// chunk appended meanwhile is picked up by the same pass instead of being stranded.
    /// </summary>
    public Task ResumeForwardingAsync()
    {
        lock (_lock)
        {
            _forwarding = true;
            _paintPending = _hasScreen && _client is not null;
            _resumesOwed++;
        }
        return ResumeAsync();
    }

    /// <summary>
    /// Holds delivery for a notice that must reach the holder ahead of whatever is delivered from here on. Every call is
    /// answered by one <see cref="NoticeSent"/>, whatever became of the notice, or the output stalls.
    /// </summary>
    internal void HoldForNotice()
    {
        lock (_lock) _noticesOwed++;
    }

    /// <summary>The notice was written, or never will be: what waited behind the last one goes out.</summary>
    internal void NoticeSent()
    {
        lock (_lock)
        {
            if (--_noticesOwed > 0) return;
            _noticesSettled?.TrySetResult();
            _noticesSettled = null;
        }
        // Not awaited: a program that keeps printing would keep the next notice waiting behind its output.
        _ = DeliverAsync();
    }

    /// <summary>
    /// Brings the holder up to date and releases the claim's hold. Screen mode paints the current
    /// screen and drops the ring through what the snapshot covers; then (both modes) the ring is
    /// drained — for a pipe, from the claim's watermark, i.e. from the top. If no snapshot can be
    /// produced or sent, nothing is dropped and the drain is the fallback, so a serializer fault
    /// degrades to a replay rather than an empty terminal.
    /// </summary>
    public async Task ResumeAsync()
    {
        // Under the SAME gate the drain uses: a paint not ordered against the drain can land
        // behind live output it was meant to precede — a duplicate and a reordering at once.
        await _deliverGate.WaitAsync();
        bool settles;
        lock (_lock)
        {
            _resumesOwed = Math.Max(0, _resumesOwed - 1);
            settles = _resumesOwed == 0;
            if (settles) _resumesSettled?.TrySetResult(); // before the paint: the end takes the gate after it
        }
        if (!settles)
        {
            // A later claim is still owed its own resume, after its own reply: this one is stale.
            // It must neither paint that holder nor release its hold.
            _deliverGate.Release();
            return;
        }
        try
        {
            ServerClient? client = null;
            byte[]? paint = null;
            int paintedBytes = 0;
            long watermark = -1;
            long epoch = 0;
            if (_hasScreen)
            {
                lock (_lock)
                {
                    client = _client;
                    epoch = _claimEpoch;
                    // A reset, then the screen — the same frame a gap's repaint sends. The snapshot
                    // assumes a fresh terminal, and the holder's is not one when the claim was a
                    // resync: whatever this pump delivered before the claim was still on its way
                    // when the holder reset, so it lands on the cleared terminal and the snapshot,
                    // which already holds it, was painted after it a second time (a shell's prompt
                    // twice on one line, the cursor after the second, in a terminal restarted
                    // while a reattach or an unpainted-block resync was in flight). The reset
                    // makes the paint replace whatever is there rather than add to it.
                    if (client is not null && TryRepaintLocked(out var repaint, out var repaintLength))
                    {
                        paint = repaint;
                        paintedBytes = repaintLength;
                    }
                    // Captured with the snapshot, under the lock that also guards Append and the
                    // screen feed: it names exactly the chunks this snapshot reflects.
                    watermark = _ring.NewestSeq;
                }
            }

            if (paint is not null)
            {
                if (await TrySendAsync(client!, paint, paintedBytes, number: null))
                {
                    // Only what the snapshot covers: chunks appended DURING the send are on neither
                    // the painted screen nor anywhere else if the whole ring is cleared.
                    lock (_lock)
                    {
                        _ring.DropThrough(watermark);
                        CountSentLocked(client, epoch, paintedBytes);
                        NoteRepaintedLocked(gap: false);
                        if (_repaintOwedThroughSeq <= watermark) _repaintOwedThroughSeq = -1;
                    }
                }
            }
        }
        finally
        {
            // Cleared whether or not the paint landed: on failure the ring still holds everything
            // and the drain below delivers it; a hold left set would stall the PTY for good.
            lock (_lock) _paintPending = false;
            _deliverGate.Release();
        }

        // Outside the gate (the drain takes it itself), unconditionally: whatever arrived during
        // the paint, or everything if the paint failed, goes out after it.
        await DeliverAsync();
    }

    /// <summary>
    /// The program has ended; its last output may still be on its way. A window repainted from here on is told, after
    /// that output, when the screen no longer held every line (<see cref="EndAsync"/>).
    /// </summary>
    public void ProgramEnded()
    {
        lock (_lock) _programEnded = true;
    }

    /// <summary>How long the end waits for an attach that has claimed the terminal and not been painted yet.</summary>
    internal TimeSpan EndClaimLimit { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Nothing more will be delivered: the end may be reported. A claim is refused from here on.</summary>
    internal bool Ended { get { lock (_lock) return _ended; } }

    /// <summary>
    /// The read loop has ended with the program: gives the holder everything that is left, also one in the background or
    /// one that claimed the terminal a moment ago, so that the exit is the last thing it hears. Call before the exit is
    /// reported. A holder that has gone keeps nothing waiting.
    /// </summary>
    public async Task EndAsync()
    {
        ReleaseHeld(deliver: false);
        lock (_lock) EndOwnLinesLocked();
        while (true)
        {
            Task settled;
            bool notice;
            lock (_lock)
            {
                _programEnded = true;
                if (_resumesOwed == 0 && _noticesOwed == 0)
                {
                    _ended = true;
                    if (_client is not null) _forwarding = true;
                    break;
                }
                notice = _noticesOwed > 0;
                settled = notice
                    ? (_noticesSettled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                    : (_resumesSettled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            if (notice)
            {
                // No limit here: like the output's own, a notice's write is bounded by the client's send timeout.
                await settled.ConfigureAwait(false);
                continue;
            }
            try { await settled.WaitAsync(EndClaimLimit, StallClock).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                // Its reply is still being written. The resume that follows delivers what is left by itself.
                ServerLog.Log($"{_label}: an attach was not answered {EndClaimLimit.TotalSeconds:0}s after the end");
                lock (_lock) { _ended = true; }
                return;
            }
            lock (_lock) _resumesSettled = null;
        }
        await DeliverAsync().ConfigureAwait(false);
        await SayWhatIsMissingAsync().ConfigureAwait(false);
    }

    /// <summary>Under the output, dim, once: the lines that were dropped cannot be shown any more, and silence would hide that.</summary>
    internal static byte[] MissingLine(int kept) => System.Text.Encoding.UTF8.GetBytes(
        $"\r\n\u001b[0;2m{Missing($"only the last {kept} lines were kept for this window")}\u001b[0m\r\n");

    /// <summary>The one wording for output that is gone, wherever it was lost.</summary>
    private static string Missing(string why) => $"[earlier output is missing: {why}]";

    private static string NotKept(long bytes) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{(bytes < 1024 ? $"{bytes} bytes" : $"{bytes / 1024:N0} KB")} could not be kept");

    /// <summary>The same for <paramref name="bytes"/> the PTY host could not keep, as output of this process at this place.</summary>
    private byte[] NotKeptLocked(long bytes)
    {
        var text = Missing(NotKept(bytes));
        // A line protocol: a line of its own, which its readers skip, and which ends the one that was cut off.
        if (!_hasScreen) return System.Text.Encoding.UTF8.GetBytes($"\n{text}\n");
        // First CAN, SI and the ASCII set: the output may have stopped inside an escape sequence, which would swallow the
        // text, or in the line-drawing set, which would draw it as boxes.
        const string plain = "\u0018\u000f\u001b(B";
        if (!_screen.IsAlternateScreen) return System.Text.Encoding.UTF8.GetBytes($"{plain}\r\n\u001b[0;2m{text}\u001b[0m\r\n");
        // Over the last row of a full-screen program, whose next redraw takes its place. It must fit in the row: the rest
        // would go on in the next one, and move the whole picture up.
        if (text.Length > _screen.Cols) text = "[earlier output is missing]";
        if (text.Length > _screen.Cols) text = text[.._screen.Cols];
        return System.Text.Encoding.UTF8.GetBytes(plain + _screen.OverLastRow(text));
    }

    /// <summary>
    /// Output that never reached this server: said where it is missing, to the window, the screen and the record alike.
    /// Called by the read loop before it appends what came after.
    /// </summary>
    /// <param name="through">Where the stream goes on, when that is known already.</param>
    public void OutputMissing(long bytes, long? through = null)
    {
        lock (_lock)
        {
            // What was held back as the possible start of a secret cannot be continued by what comes next.
            if (_redactor.HasHeld && _redactor.Flush(Secrets.SecretLeaseCache.Process.Redaction) is { Length: > 0 } held) TakeLocked(held, null);
            if (_passingLines.Release() is { Length: > 0 } cut) AppendLocked(cut);
            AppendLocked(NotKeptLocked(bytes), through);
            _passingLines.ContinuesLine();
            StampOutputLocked();
        }
    }

    /// <summary>Whether the screen no longer holds every line the program printed. A full-screen program's picture is whole.</summary>
    private bool ScreenLacksLinesLocked() => _screen.LinesTrimmed && !_screen.IsAlternateScreen;

    /// <summary>
    /// Under the lock, after a repaint was sent: more output may still follow it, so what it lacks is said at the end.
    /// Before the program's end only a repaint that healed a <paramref name="gap"/> counts: a window that attaches is
    /// given the last lines by design.
    /// </summary>
    private void NoteRepaintedLocked(bool gap)
    {
        if ((gap || _programEnded) && _repaintLeftUnsaid) _repaintLacksLines = true;
    }

    private async Task SayWhatIsMissingAsync()
    {
        await _deliverGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ServerClient client;
            byte[] line;
            lock (_lock)
            {
                if (!_repaintLacksLines || _client is not { } holder || _paintPending) return;
                _repaintLacksLines = false;
                client = holder;
                line = MissingLine(_screen.Scrollback);
            }
            await TrySendAsync(client, Rented(line), line.Length, number: null).ConfigureAwait(false);
        }
        finally { _deliverGate.Release(); }
    }

    /// <summary>
    /// The last screen of an ended program as one repaint, for a window that attaches after the end. Null for a pipe, or
    /// when the screen cannot be produced.
    /// </summary>
    internal byte[]? EndFrame()
    {
        if (!_hasScreen) return null;
        lock (_lock)
        {
            if (!TryRepaintLocked(out var repaint, out var length)) return null;
            try { return _frame.ToArray(repaint.AsSpan(0, length)); }
            finally { ArrayPool<byte>.Shared.Return(repaint); }
        }
    }

    /// <summary>
    /// Takes one chunk read from the PTY into the ring (and the screen, in screen mode) under one
    /// lock, so the two can never disagree about what has been seen. The ring copies the bytes;
    /// the caller may reuse <paramref name="buffer"/> at once. Call <see cref="DeliverAsync"/> after it.
    /// Returns the ring sequence the chunk was stored under (B11: a /claude completion names the
    /// sequence of the chunk that held its result line).
    /// </summary>
    /// <param name="streamEnd">Where the chunk ends in the PTY host's stream (<see cref="CheckpointScreen"/>); 0 when it has none.</param>
    public long Append(byte[] buffer, int count, long streamEnd = 0)
    {
        long seq;
        lock (_lock)
        {
            _streamEnd = streamEnd;
            // Secrets this daemon holds, and live process tokens, are replaced before the ring, the
            // screen and any transcript see the bytes (docs/design/secrets/SPEC.md §7.1,
            // ProcessTokens.Redaction.cs). With neither this is two reads and the chunk passes through
            // untouched; with only tokens live, a chunk without one is returned as it came, unallocated.
            ReadOnlySpan<byte> bytes = buffer.AsSpan(0, count);
            var redaction = Secrets.SecretLeaseCache.Process.Redaction;
            if (!redaction.IsEmpty || _redactor.HasHeld || ProcessTokens.AnyLive)
            {
                bytes = _redactor.Process(redaction, bytes);
                if (_redactor.HasHeld) ScheduleRedactorFlushLocked();
                if (bytes.Length == 0) return _ring.NewestSeq;
            }
            TakeLocked(bytes, ThroughLocked());
            seq = _ring.NewestSeq;
            StampOutputLocked();
        }
        return seq;
    }

    /// <summary>Lines of the daemon's own that wait for the end of the program's line (<see cref="AppendOwnLine"/>).</summary>
    private readonly List<(byte[] Line, TaskCompletionSource Saved)> _ownLines = [];

    /// <summary>
    /// A whole line of the daemon's own in a pipes process's record: a replay and the transcript have it where it was put, between
    /// two lines of the program's. It is no output of the program's: it moves neither its place in the stream nor when it last wrote.
    /// </summary>
    /// <returns>Completes when the line is where <see cref="Stored"/> keeps it, and faults when it could not be written.</returns>
    internal Task AppendOwnLine(byte[] line)
    {
        if (_hasScreen) throw new InvalidOperationException("Only a pipes process has a line-protocol transcript");
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _ownLines.Add((line, saved));
            AppendOwnLinesLocked();
        }
        return saved.Task;
    }

    private void AppendOwnLinesLocked()
    {
        if (_ownLines.Count == 0 || _passingLines.InsideLine || _redactor.HasHeld) return;
        var redaction = Secrets.SecretLeaseCache.Process.Redaction;
        foreach (var (line, saved) in _ownLines)
        {
            byte[] shown = [.. _redactor.Process(redaction, line)];
            if (_redactor.HasHeld) shown = [.. shown, .. _redactor.Flush(redaction)];
            AppendLocked(shown, saved: saved);
        }
        _ownLines.Clear();
    }

    /// <summary>
    /// The program will not end the line it was in: what waits for that goes behind it, on a line of its own.
    /// </summary>
    private void EndOwnLinesLocked()
    {
        if (_ownLines.Count == 0) return;
        if (_passingLines.InsideLine) TakeLocked("\n"u8, null);
        AppendOwnLinesLocked();
    }

    /// <summary>
    /// Set for a chat: what its program writes is stamped as it is taken in (<see cref="ChatStamp"/>). Not what a new process is
    /// seeded with.
    /// </summary>
    internal TimeProvider? StampedBy { get; set; }

    /// <summary>
    /// When output arrived, AFTER the feed and under the same lock. The activity classifier caches its screen read against this
    /// value: a stamp that led the feed let a poll in between pair the new time with the old screen and keep that wrong verdict until
    /// the next chunk. One that came after the lock was released let a reader see the first screen of a program that had, by this
    /// value, written nothing yet, for as long as this thread was not scheduled.
    /// </summary>
    private void StampOutputLocked() => Interlocked.Exchange(ref _lastOutputTicks, OutputClock.GetUtcNow().UtcDateTime.Ticks);

    /// <summary>What <see cref="LastOutputAt"/> is stamped by.</summary>
    internal TimeProvider OutputClock { get; set; } = TimeProvider.System;

    /// <summary>Receives each chunk exactly as the ring stored it. Called under <see cref="_lock"/>; must not block.</summary>
    internal delegate void StoredChunkSink(ReadOnlySpan<byte> bytes);

    /// <summary>
    /// The same, with the place in the PTY host's stream all that was stored now reaches (<see cref="PtyHost.PipeStreamMark"/>):
    /// null when it has none, or the redactor still holds bytes from before it back. No bytes: only the place moved.
    /// </summary>
    /// <remarks><c>saved</c>: told when the bytes are on file, or that they could not be written.</remarks>
    internal delegate void StoredThroughSink(ReadOnlySpan<byte> bytes, long? through, TaskCompletionSource? saved);

    /// <summary>
    /// Where a stored chunk is mirrored (a pipes process's transcript), or null. Every byte the
    /// ring keeps for a replay reaches it in order, post-redaction (docs/design/secrets/SPEC.md §7.1).
    /// </summary>
    internal StoredThroughSink? Stored { get; set; }

    /// <summary>
    /// A reader of every stored chunk, screen or pipe alike — a check run's parser (Checks/CheckTracker).
    /// Same contract as <see cref="Stored"/>: post-redaction, in order, under the lock, must not block.
    /// </summary>
    internal StoredChunkSink? Observed { get; set; }

    private readonly Secrets.SecretRedactor _redactor = new();
    private Timer? _redactorFlush;

    // Pipes only: the lines that are for the reader of the moment and not for the record.
    private readonly PassingLines _passingLines = new();
    private readonly PassingText _passingText = new();
    private readonly List<PassingLines.Piece> _pieces = [];

    /// <summary>The last place in the stream that what is stored was said to reach.</summary>
    private long _markedThrough = -1;

    /// <summary>
    /// Bytes past the redaction, under <see cref="_lock"/>: a screen's as they are, a pipe's without its passing lines,
    /// which only a reader that is there now is given. <paramref name="through"/> goes with the last lasting piece, and
    /// with none while a line is held back: a place in the stream is stored only with all that reaches it.
    /// </summary>
    private void TakeLocked(ReadOnlySpan<byte> bytes, long? through)
    {
        if (_hasScreen) { AppendLocked(bytes, through); return; }
        var goesOn = _passingLines.InLastingLine;
        var data = _passingLines.Split(bytes, _pieces);
        if (_passingLines.HasHeld) through = null;
        var last = _pieces.FindLastIndex(p => !p.Passing);
        for (var i = 0; i < _pieces.Count; i++)
        {
            var piece = data.Slice(_pieces[i].Offset, _pieces[i].Length);
            if (!_pieces[i].Passing)
            {
                // Ahead of its lines and without a place: after a crash both are read again, or neither.
                if (StampedBy is { } clock && !(goesOn && i == 0)) AppendLocked(ChatStamp.New(clock).Line());
                AppendLocked(piece, i == last ? through : null);
            }
            else if (_client is not null
                && _passingText.Redact(Secrets.SecretLeaseCache.Process.Redaction, piece) is { Length: > 0 } shown)
                _ring.AppendPassing(shown, _deliveredThroughSeq);
        }
        AppendOwnLinesLocked();
    }

    /// <summary>Everything held back goes on: nothing more is read here (the end, a handover).</summary>
    private void ReleaseHeld(bool deliver = true)
    {
        FlushRedactor(deliver: false);
        lock (_lock)
        {
            if (_passingLines.Release() is { Length: > 0 } cut) AppendLocked(cut, ThroughLocked());
        }
        if (deliver) _ = DeliverAsync();
    }

    private long? ThroughLocked() => _streamEnd == 0 || _redactor.HasHeld ? null : _streamEnd;

    /// <summary>
    /// A held tail (the possible start of a secret) is released if no next chunk arrives soon: an echo
    /// that happens to begin like a value must not sit unseen. Under <see cref="_lock"/>.
    /// </summary>
    private void ScheduleRedactorFlushLocked()
    {
        _redactorFlush ??= new Timer(CallbackGuard.ForTimer("redactor flush", m => ServerLog.Log(m), () => FlushRedactor()), null, Timeout.Infinite, Timeout.Infinite);
        _redactorFlush.Change(150, Timeout.Infinite);
    }

    private void FlushRedactor(bool deliver = true)
    {
        lock (_lock)
        {
            if (!_redactor.HasHeld) return;
            var bytes = _redactor.Flush(Secrets.SecretLeaseCache.Process.Redaction);
            if (bytes.Length > 0) TakeLocked(bytes, ThroughLocked());
            StampOutputLocked();
        }
        if (deliver) _ = DeliverAsync();
    }

    /// <summary>One chunk into the ring and (in screen mode) the emulator. Under <see cref="_lock"/>.</summary>
    private void AppendLocked(ReadOnlySpan<byte> bytes, long? through = null, TaskCompletionSource? saved = null)
    {
        {
            _ring.Append(bytes);
            // The persisted mirror takes exactly what the ring took — after redaction, and
            // including a held tail FlushRedactor releases later. It used to be fed by the read
            // loop from its own raw buffer, which wrote every leased secret to disk in plaintext
            // (and process.transcript handed it back after a restart) while the ring showed the
            // placeholder. The sink only enqueues (TranscriptStore never blocks an append).
            if (Stored is { } stored) stored(bytes, through, saved);
            else saved?.TrySetResult(); // nothing is kept of this process
            if (through is { } at) _markedThrough = at;
            if (Observed is { } observed)
            {
                try { observed(bytes); }
                catch (Exception ex) { Observed = null; ServerLog.Log($"output observer failed and was removed: {ex.GetType().Name}"); }
            }
            // A pipe has no screen to keep: running JSONL through a terminal emulator builds a
            // wrapped, unusable "screen" that a resume would refuse to serve anyway.
            //
            // The feed stays here, under the lock and on the read loop, on purpose. A resume's
            // snapshot must reflect exactly the chunks through the watermark it drops, and feeding
            // in step with the ring is what makes that true by construction; moving emulation off
            // the read loop would need a feed-before-snapshot drain and the same for resize. It was
            // made fast instead (PtyScreenThroughputProbe, Release, 120x40: 4-12 MB/s before the
            // emulator's bulk ASCII path, ~40-90 MB/s after). If live throughput is ever capped here
            // again, measure the delivery path beside it before decoupling — the snapshot contract
            // is the cost of doing so.
            if (_hasScreen)
            {
                var restores = _screen.AltScreenRestores;
                _questions.Printed(_ring.NewestSeq);
                _live = true;
                try { _screen.Feed(bytes); }
                finally { _live = false; }
                if (_questions.AnyOpen)
                {
                    if (WindowHearsLocked) WatchQuestionsLocked();
                    else AnswerThroughLocked(_ring.NewestSeq);
                }
                // A nested alternate screen's exit brought the outer one back here, while the
                // holder's xterm (which cannot stack) drops to its main screen: the holder is owed
                // a repaint of this screen, sent in place of the chunks through this one.
                if (_screen.AltScreenRestores != restores)
                    _repaintOwedThroughSeq = _ring.NewestSeq;
                ScreenChangedLocked();
            }
        }
    }

    // Bumped (under _lock) whenever the screen may have changed: a feed or a resize. Watchers
    // (ScreenWatchHub) compare it to the frame they last read; nothing on the read path reads it.
    private long _screenRevision;

    /// <summary>How many times the screen may have changed: each feed and each resize. Screen mode only.</summary>
    internal long ScreenRevision => Interlocked.Read(ref _screenRevision);

    /// <summary>
    /// Told that the screen may have changed (<see cref="ScreenRevision"/> moved). Runs on the read loop
    /// under the lock, so it must only signal — <see cref="ScreenWatchHub"/> sets a flag and arms a timer.
    /// It is not a second reader of the bytes: a watcher reads the SCREEN, later, on its own thread.
    /// </summary>
    internal Action? ScreenChanged { get; set; }

    private void ScreenChangedLocked()
    {
        Interlocked.Increment(ref _screenRevision);
        if (ScreenChanged is { } changed)
        {
            try { changed(); }
            catch (Exception ex) { ScreenChanged = null; ServerLog.Log($"{_label} screen watcher signal failed and was removed: {ex.GetType().Name}"); }
        }
    }

    /// <summary>
    /// The screen as a watcher sees it, with the revision it reflects, read under the feed's lock so
    /// the two agree. Null for a pipe or when it cannot be produced.
    /// </summary>
    internal (WatchFrame Frame, long Revision)? TryWatchFrame(bool styles)
    {
        if (!_hasScreen) return null;
        lock (_lock)
            return _screen.TryWatchFrame(styles) is { } frame ? (frame, Interlocked.Read(ref _screenRevision)) : null;
    }

    /// <summary>
    /// The end of what the screen shows as plain text, or null for a pipe (which has no screen) or
    /// when it cannot be produced. Takes the lock the feed holds, so it never sees a half-applied chunk.
    /// </summary>
    public string? TryScreenTail(int maxLines, int maxChars, bool joinWrapped = false)
    {
        if (!_hasScreen) return null;
        lock (_lock) return _screen.TryTailText(maxLines, maxChars, joinWrapped);
    }

    /// <summary>
    /// The screen tail and the cursor's row, read under one hold of the lock so both describe the same
    /// frame. Either is null for a pipe or when it cannot be produced; the row is null on the alternate
    /// screen (see <see cref="PtyScreen.TryCursorLine"/>).
    /// </summary>
    public (string? Tail, string? CursorLine) TryScreenTailAndCursor(int maxLines, int maxChars)
    {
        if (!_hasScreen) return (null, null);
        lock (_lock) return (_screen.TryTailText(maxLines, maxChars), _screen.TryCursorLine());
    }

    /// <summary>The line of input the cursor is in (<see cref="PtyScreen.TryInputLine"/>); null for a pipe, and while the redactor holds output back from the screen.</summary>
    public (string? Line, bool TextAfter) TryInputLine()
    {
        if (!_hasScreen) return (null, false);
        lock (_lock) return _redactor.HasHeld ? (null, false) : _screen.TryInputLine();
    }

    /// <summary>Where typing shows (<see cref="PtyScreen.TryAgentBox"/>, <see cref="PtyScreen.TryCommandLine"/>); null as for <see cref="TryInputLine"/>.</summary>
    /// <param name="agent">The agent whose box it is; null for the shell's command line.</param>
    public TypingField? TryTypingField(string? agent)
    {
        if (!_hasScreen) return null;
        lock (_lock) return _redactor.HasHeld ? null : agent is not null ? _screen.TryAgentBox(agent) : _screen.TryCommandLine();
    }

    /// <summary>The program has taken the whole screen (the alternate buffer). False for a pipe.</summary>
    internal bool IsFullScreen
    {
        get
        {
            if (!_hasScreen) return false;
            lock (_lock) return _screen.IsAlternateScreen;
        }
    }

    /// <summary>The visible screen with its geometry, or null for a pipe / when it cannot be produced.</summary>
    internal ScreenViewport? TryScreenViewport()
    {
        if (!_hasScreen) return null;
        lock (_lock) return _screen.TryViewport();
    }

    /// <summary>Keeps the screen at the PTY's geometry, or a snapshot is laid out for the wrong width.</summary>
    /// <summary>
    /// A pipes process's ring for a live upgrade (<see cref="DetachOutputRing.ExportForHandover"/>), with when it
    /// last read output. Taken frozen, so it is exactly the stream through the last byte read.
    /// </summary>
    internal (RingHandover Ring, DateTime? LastOutputAt) RingForHandover()
    {
        ReleaseHeld();
        lock (_lock)
        {
            // They stay here as well: the upgrade may be called off.
            var own = _ownLines.Count == 0 ? null : _ownLines.Select(o => Convert.ToBase64String(Secrets.SecretRedactor.Redact(o.Line))).ToList();
            return (_ring.ExportForHandover() with { OwnLines = own }, LastOutputAt);
        }
    }

    /// <summary>
    /// The adopter's half, before the first read and before any sink is bound: the chunks go into the ring only —
    /// never to <see cref="Stored"/> (the transcript on disk has them already) nor to a screen.
    /// </summary>
    internal void RestoreRingFromHandover(RingHandover ring, DateTime? lastOutputAt)
    {
        lock (_lock)
        {
            _ring.RestoreFromHandover(ring);
            if (!_ring.EndsLine) _passingLines.ContinuesLine();
            // Nobody waits here for them to be on file: who said them was answered by the server before this one.
            foreach (var line in ring.OwnLines ?? [])
                _ownLines.Add((Convert.FromBase64String(line), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        }
        RestoreLastOutputAt(lastOutputAt);
    }

    /// <summary>When the donor last read output: silence is measured across the handover, not from it.</summary>
    /// <summary>Test seam: output arrived at <paramref name="at"/>.</summary>
    internal void NoteOutputAtForTest(DateTime at) =>
        Interlocked.Exchange(ref _lastOutputTicks, DateTime.SpecifyKind(at, DateTimeKind.Utc).Ticks);

    internal void RestoreLastOutputAt(DateTime? lastOutputAt)
    {
        if (lastOutputAt is { } at) Interlocked.CompareExchange(ref _lastOutputTicks, DateTime.SpecifyKind(at, DateTimeKind.Utc).Ticks, 0);
    }

    /// <summary>
    /// The screen and scrollback as an attach paints them, for a live upgrade's manifest
    /// (docs/design/live-upgrade.md §4). A tail the secret redactor is still holding is released into
    /// the screen first, so the snapshot is everything read so far. Null for a pipe (no screen).
    /// </summary>
    /// <remarks>Base64 of the replayable escape sequences; <see cref="SeedScreenFromHandover"/> decodes it.</remarks>
    internal string? SnapshotForHandover()
    {
        if (!_hasScreen) return null;
        FlushRedactor();
        lock (_lock) return _screen.TrySerialize();
    }

    /// <summary>The end, in the PTY host's stream, of the last chunk taken in. Guarded by <see cref="_lock"/>.</summary>
    private long _streamEnd;

    /// <summary>An adopted terminal: its seeded screen stands for the stream up to <paramref name="offset"/>.</summary>
    internal void StreamResumesAt(long offset) { lock (_lock) _streamEnd = offset; }

    /// <summary>
    /// The screen of a RUNNING terminal with the offset in the PTY host's stream it is exact for, for a crash note
    /// (<see cref="PtyHost.CrashNote"/>): feeding the screen the stream from there continues it. Null while the
    /// redactor holds a possible start of a secret back: those bytes are behind the offset and not on the screen.
    /// </summary>
    internal (string? Screen, long Offset)? CheckpointScreen()
    {
        if (!_hasScreen) return null;
        lock (_lock)
        {
            if (_redactor.HasHeld) return null;
            return (_streamEnd == 0 ? null : _screen.TrySerialize(), _streamEnd);
        }
    }

    /// <summary>
    /// Where a RUNNING pipes process's stream stands, for a crash note: the offset its ring and transcript reach and the
    /// ring's counts. Null while the redactor holds a possible start of a secret back, as for a screen. A place that only
    /// passing lines led to is told to <see cref="Stored"/> first: without it the next server would not find the note's
    /// place in the transcript, and would look for all of them again in a host that keeps only the newest.
    /// </summary>
    internal (RingHandover Counts, DateTime? LastOutputAt, long Offset)? CheckpointPipe()
    {
        if (_hasScreen) return null;
        lock (_lock)
        {
            if (_redactor.HasHeld || _passingLines.HasHeld) return null;
            if (_streamEnd > 0 && _streamEnd != _markedThrough && Stored is { } stored)
            {
                stored([], _streamEnd, null);
                _markedThrough = _streamEnd;
            }
            return (_ring.CountsForNote(), LastOutputAt, _streamEnd);
        }
    }

    /// <summary>
    /// Output that follows the seeded screen and was already delivered once, by a server that crashed: onto the screen,
    /// redacted as live output is, with nobody told (no OSC notification or bell is raised a second time) and nothing
    /// put in the ring (an attach paints the screen). Where <paramref name="lost"/> bytes are missing in front of it, the
    /// screen says so as it does for live output (<see cref="OutputMissing"/>).
    /// </summary>
    internal void SeedReplay(ReadOnlySpan<byte> output, long lost = 0)
    {
        if (!_hasScreen || (output.IsEmpty && lost == 0)) return;
        lock (_lock)
        {
            var (osc, reset, bell) = (_screen.OscObserver, _screen.ResetObserver, _screen.BellObserver);
            (_screen.OscObserver, _screen.ResetObserver, _screen.BellObserver) = (null, null, null);
            try
            {
                var redaction = Secrets.SecretLeaseCache.Process.Redaction;
                if (lost > 0) _screen.Feed(NotKeptLocked(lost));
                _screen.Feed(_redactor.Process(redaction, output));
                if (_redactor.HasHeld) _screen.Feed(_redactor.Flush(redaction));
                ScreenChangedLocked();
            }
            finally { (_screen.OscObserver, _screen.ResetObserver, _screen.BellObserver) = (osc, reset, bell); }
        }
    }

    /// <summary>
    /// The adopter's half: a fresh screen is fed the donor's snapshot before the first live byte, so
    /// the next attach paints what the donor would have. Only the screen: the ring is live delivery,
    /// and replaying the snapshot through it would paint it twice.
    /// </summary>
    internal void SeedScreenFromHandover(string snapshot)
    {
        if (!_hasScreen || string.IsNullOrEmpty(snapshot)) return;
        // The manifest carries the snapshot as SnapshotForHandover made it: base64 (PtyScreen.TrySerialize).
        // Feeding the base64 text itself painted a screen of base64 and never the donor's.
        byte[] bytes;
        try { bytes = Convert.FromBase64String(snapshot); }
        catch (FormatException)
        {
            ServerLog.Log("live-upgrade: a handed-over screen snapshot was not base64; the screen starts empty");
            return;
        }
        lock (_lock)
        {
            _screen.Feed(bytes);
            ScreenChangedLocked();
        }
    }

    /// <summary>
    /// The normal screen's last lines as text and colours, with the revision they reflect; null for a pipe, when they cannot be
    /// read, and while the redactor holds a possible start of a secret back. The lock is held for the reading only.
    /// </summary>
    internal (string Rows, long Revision)? TryPastRows(int maxRows)
    {
        if (!_hasScreen) return null;
        lock (_lock)
            return !_redactor.HasHeld && _screen.TryPastRows(maxRows) is { } rows ? (rows, Interlocked.Read(ref _screenRevision)) : null;
    }

    /// <summary>
    /// Lines of an earlier terminal in front of everything this one prints, before its first read: onto the screen and into the
    /// ring, for the window that opened it is sent the ring. Not output of this program: no observer, record, notification or
    /// activity time hears of it, and nothing goes to the program.
    /// </summary>
    internal bool SeedPast(ReadOnlySpan<byte> lines)
    {
        if (!_hasScreen || lines.IsEmpty) return false;
        lock (_lock)
        {
            var (osc, reset, bell) = (_screen.OscObserver, _screen.ResetObserver, _screen.BellObserver);
            (_screen.OscObserver, _screen.ResetObserver, _screen.BellObserver) = (null, null, null);
            try
            {
                for (var rest = lines; !rest.IsEmpty;)
                {
                    var piece = rest[..Math.Min(rest.Length, MaxCoalescedBytes)];
                    _ring.Append(piece);
                    _screen.Feed(piece);
                    rest = rest[piece.Length..];
                }
                ScreenChangedLocked();
            }
            finally { (_screen.OscObserver, _screen.ResetObserver, _screen.BellObserver) = (osc, reset, bell); }
        }
        return true;
    }

    public void ResizeScreen(int cols, int rows, CellPixelSize? cell = null)
    {
        lock (_lock)
        {
            if (cell is { } size) _screen.SetCellSize(size);
            _screen.Resize(cols, rows);
            if (_hasScreen) ScreenChangedLocked();
        }
    }

    /// <summary>
    /// Drains the ring to the holder. A no-op while nobody holds it, while forwarding is paused,
    /// while a claim's hold is pending, and while a notice goes first. A chunk counts as delivered only once its send is
    /// confirmed, so a send into a dead transport keeps the tail for the next attach.
    ///
    /// <para>
    /// A backlog drains as runs of adjacent chunks (up to <see cref="MaxCoalescedBytes"/> each),
    /// one notification per run: every consumer appends a notification's bytes to one stream
    /// (xterm's writer, the <c>/claude</c> line splitter with its streaming decoder), so fewer,
    /// larger notifications carry exactly the same bytes in the same order. The live case — the
    /// client keeps up — is one chunk per notification, as before.
    /// </para>
    /// </summary>
    public async Task DeliverAsync()
    {
        await _deliverGate.WaitAsync();
        try
        {
            while (true)
            {
                var next = TakeNext();
                if (next.UnannouncedPipeBytes > 0)
                {
                    ServerLog.Log($"{_label}: pipes ring evicted {next.UnannouncedPipeBytes} bytes; " +
                        "no marker is written into a protocol stream");
                }
                if (next.Output is null) return; // fully drained, or nobody to deliver to

                if (!await TrySendAsync(next.Client!, next.Output, next.OutputLength, next.Number))
                    return; // not committed: the marker or the chunks stay, replayed on the next attach

                lock (_lock)
                {
                    CountSentLocked(next.Client, next.ClaimEpoch, next.OutputLength);
                    if (next.Repaint)
                    {
                        NoteRepaintedLocked(gap: next.MarkerBytes > 0);
                        // The screen it painted covers everything through its watermark, and
                        // DropThrough settles the gap it healed (and any restored alternate screen).
                        _ring.DropThrough(next.Seq);
                        if (_repaintOwedThroughSeq <= next.Seq) _repaintOwedThroughSeq = -1;
                        AnswerThroughLocked(next.Seq); // painted, never sent as they were asked
                    }
                    else if (next.MarkerBytes > 0)
                        _ring.CommitDropMarker(next.MarkerBytes); // the marker does not consume a chunk
                    else if (_hasScreen)
                        _ring.RemoveThrough(next.Seq);
                    else if (next.ClaimEpoch == _claimEpoch && next.Seq > _deliveredThroughSeq)
                        _deliveredThroughSeq = next.Seq;
                }
            }
        }
        finally
        {
            _deliverGate.Release();
        }
    }

    /// <summary>
    /// What one pass of the drain sends: output in a pooled buffer, the number its notification names, and what a confirmed
    /// send of it settles.
    /// </summary>
    private readonly record struct PendingSend(
        ServerClient? Client, byte[]? Output, int OutputLength, long Seq, long MarkerBytes,
        long ClaimEpoch, long UnannouncedPipeBytes, long? Number = null, bool Repaint = false);

    private static byte[] Rented(ReadOnlySpan<byte> bytes)
    {
        var copy = ArrayPool<byte>.Shared.Rent(bytes.Length);
        bytes.CopyTo(copy);
        return copy;
    }

    /// <summary>RIS, so a repaint lands on a clean terminal: the snapshot assumes a fresh one.</summary>
    private static readonly byte[] RepaintReset = "\u001bc"u8.ToArray();

    /// <summary>
    /// The size a repaint is drawn for, right after its reset: <c>OSC 7748 ; COLS ; ROWS ST</c> (repaint-size.ts reads it; any
    /// other terminal ignores it). The snapshot ends by placing the cursor on a row of the screen, and a window whose pane is
    /// still moving has more rows than it attached with by the time the repaint comes: lines that are scrolled off here are on
    /// its screen, the cursor lands that many rows too high, and what the program prints next goes over the lines below it.
    /// </summary>
    private static byte[] RepaintSize(int cols, int rows) =>
        System.Text.Encoding.ASCII.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\u001b]7748;{cols};{rows}\u001b\\"));

    /// <summary>
    /// Under the lock: a reset, the size and the current screen, in a pooled buffer, for a holder
    /// whose stream has a gap. False when the screen cannot be serialized.
    /// </summary>
    private bool TryRepaintLocked(out byte[] repaint, out int length)
    {
        repaint = [];
        length = 0;
        var snapshot = _screen.TrySerializeUtf8(out var snapshotLength);
        if (snapshot is null) return false;
        // After the end nothing follows a repaint that could say it later.
        var lacksLines = ScreenLacksLinesLocked();
        var missing = _ended && lacksLines ? MissingLine(_screen.Scrollback) : [];
        _repaintLeftUnsaid = lacksLines && !_ended;
        byte[] head = [.. RepaintReset, .. RepaintSize(_screen.Cols, _screen.Rows)];
        length = head.Length + snapshotLength + missing.Length;
        repaint = ArrayPool<byte>.Shared.Rent(length);
        head.CopyTo(repaint, 0);
        snapshot.AsSpan(0, snapshotLength).CopyTo(repaint.AsSpan(head.Length));
        missing.CopyTo(repaint, head.Length + snapshotLength);
        ArrayPool<byte>.Shared.Return(snapshot);
        return true;
    }

    /// <summary>
    /// Under the lock: decides what goes next and copies it. It is copied HERE, not
    /// after the lock is released, because the ring's span is only valid until the next append —
    /// an eviction can hand its page back to the pool.
    /// </summary>
    private PendingSend TakeNext()
    {
        lock (_lock)
        {
            if (!_forwarding || _client is not { } client)
                return default; // detached, backgrounded or never attached: the ring keeps it
            if (_paintPending)
                return default; // claimed but not yet resumed: the paint / reply must land first
            if (_noticesOwed > 0)
                return default; // NoticeSent drains

            // A truncation marker goes first, where the gap occurred. Only PEEKED here and
            // committed after a confirmed send, so a failed send does not swallow it.
            var droppedBytes = _ring.PendingDropBytes;
            long unannouncedPipeBytes = 0;
            // Screen mode only: a pipe's bytes are its line protocol, and a human-readable
            // marker spliced into them is a corrupt line in someone's JSONL. Settle the
            // counter so it does not accumulate, and say so in the daemon log instead.
            if (!_hasScreen && droppedBytes > 0)
            {
                _ring.CommitDropMarker(droppedBytes);
                unannouncedPipeBytes = droppedBytes;
                droppedBytes = 0;
            }

            // Screen mode: the gap is healed, not described. The holder's terminal has missed
            // bytes it can never get back, and a full-screen program that drew once (a menu, a
            // picker, a sign-in prompt) would show the hole for good — so the holder is sent the
            // current screen, after a reset, and the ring is dropped through what that covers.
            // The marker remains the fallback when no snapshot can be produced.
            if (droppedBytes > 0 && _hasScreen && TryRepaintLocked(out var repaint, out var repaintLength))
            {
                return new PendingSend(client, repaint, repaintLength, _ring.NewestSeq, droppedBytes, _claimEpoch, 0,
                    Repaint: true);
            }

            // A nested alternate screen came back (Terminal.AltScreenStack.cs): the holder's xterm
            // went to its main screen instead, and the outer program may never redraw. Same remedy
            // as a gap — the current screen after a reset — with the chunks it covers dropped
            // rather than sent, so the exit that would undo it never reaches the holder. One more
            // trigger on the one repair path, never a second path.
            if (_repaintOwedThroughSeq >= 0 && _hasScreen)
            {
                if (TryRepaintLocked(out var restored, out var restoredLength))
                {
                    return new PendingSend(client, restored, restoredLength, _ring.NewestSeq, 0, _claimEpoch, 0,
                        Repaint: true);
                }
                // No snapshot (logged by the screen): the raw bytes go out as they always did.
                _repaintOwedThroughSeq = -1;
            }

            if (droppedBytes > 0)
            {
                var markerText = DetachOutputRing.BuildDropMarker(droppedBytes);
                return new PendingSend(client, Rented(markerText), markerText.Length, -1, droppedBytes, _claimEpoch, 0);
            }

            // What a reply can no longer be for goes in a frame of its own: a frame is named by its last chunk.
            // Screen mode consumes the ring (everything in it is undelivered, so read from the
            // head); pipes mode reads past a watermark and keeps it.
            if (!_ring.TryPeekRun(_hasScreen ? -1 : _deliveredThroughSeq, MaxCoalescedBytes,
                    out var run, out var seq, apartAt: Math.Max(_questions.SettledThrough, _questions.TooLateThrough)))
                return new PendingSend(null, null, 0, -1, 0, 0, unannouncedPipeBytes);

            // The frame names the sequence of its last chunk: B11's output watermark on a pipe, and on a screen what a
            // window's reply to a question in it is told by (AnsweredQuestions). A repaint asks nothing and names none.
            return new PendingSend(client, Rented(run), run.Length, seq, 0, _claimEpoch, unannouncedPipeBytes,
                Number: _hasScreen ? _firstFrameNumber + seq : seq);
        }
    }

    /// <summary>Cancelled when the terminal's reader is to end (a live upgrade, a close): what it has read is then written without waiting for a turn.</summary>
    internal CancellationToken ReaderStops { get; set; }

    /// <summary>
    /// Sends output as one notification and returns its buffer to the pool. A dead
    /// transport (the VPN blip this buffer exists for) releases the client so the unsent chunk is
    /// retained and replayed on reattach, rather than consumed and lost. False when the send failed.
    /// </summary>
    private async Task<bool> TrySendAsync(ServerClient client, byte[] output, int length, long? number)
    {
        try
        {
            await client.WriteOutputAsync(_frame, output.AsMemory(0, length), number, ReaderStops);
        }
        catch (Exception ex)
        {
            // Defensive: the write swallows transport errors today, but don't rely on it.
            ServerLog.Log($"{_label} output delivery threw: {ex.Message}");
        }
        finally
        {
            // The write has completed (or failed): nothing reads the buffer any more.
            ArrayPool<byte>.Shared.Return(output);
        }

        // The write marks the client faulted (and returns) on a dead transport.
        if (client.IsFaulted)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_client, client))
                {
                    _client = null;
                    _forwarding = false;
                    ClearOutputAcksLocked(); // nobody left to resume it
                    AnswerThroughLocked(_ring.NewestSeq);
                }
            }
            ServerLog.Log($"{_label} output delivery failed (client faulted), retained for replay on reattach");
            return false;
        }

        return true;
    }
}

/// <summary>Output a recovered terminal's screen is brought up to date with, and how many bytes are missing in front of it.</summary>
internal readonly record struct ReplayPiece(long Lost, byte[] Output);
