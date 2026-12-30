namespace BeagleTerm.SessionServer;

/// <summary>
/// Whether the USER has an unfinished line in one terminal, so a typed send from an agent waits for
/// it instead of being spliced into it (docs/features/process-messaging.md, "Draft wait").
///
/// <para>
/// Fed with the bytes the user's window writes (<see cref="ObserveUser"/>) and with everything
/// anyone else writes (<see cref="ObserveOther"/>). A draft is open while the user has typed
/// printable text since their last Enter, Ctrl-C or Ctrl-U, and their last key was within the
/// draft window (<see cref="WaitAsync"/>). The rules, after herdr-core's input gate:
/// </para>
/// <list type="bullet">
/// <item>Printable ASCII and each UTF-8 character count one; Backspace / DEL take one back.</item>
/// <item>CR, LF, Ctrl-C and Ctrl-U end the draft — as do their kitty (<c>CSI 13 u</c>,
/// <c>CSI 99;5 u</c>) and win32-input-mode forms.</item>
/// <item>Bracketed paste counts its text; an Enter inside a paste does not submit.</item>
/// <item>Escape sequences type nothing: cursor and function keys, mouse reports, focus in/out,
/// and every terminal REPLY — <c>CSI … R</c> (cursor position), <c>CSI ? … c</c> (device
/// attributes), <c>OSC 10/11 ; … BEL|ST</c> (colours), DCS / APC strings. A legacy Alt+] sends the
/// same two bytes as an OSC opener, so what follows an opener counts provisionally and is taken
/// back only when a terminator proves it was a reply.</item>
/// <item>A lone Esc does NOT clear: shells read it as a Meta prefix, editors as "leave insert
/// mode". Holding on an ambiguous key only delays a message; clearing on one would splice it.</item>
/// </list>
/// <para>
/// Agent input never opens a draft, but an agent's Enter / Ctrl-C / Ctrl-U ends it: the line it
/// was protecting has gone, submitted or cleared by that key.
/// </para>
/// </summary>
internal sealed class UserDraft
{
    /// <summary>Seconds a typed send waits on an open draft since the user's last key; 0 is off.</summary>
    internal const string EnvVar = "BEAGLE_DRAFT_WAIT_SECONDS";

    internal static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(60);

    /// <summary>The longest window a setting may ask for: past it a held send reads as a hang.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    /// <summary>The draft window from <see cref="EnvVar"/>'s value: unset or unparsable is the default, 0 is off.</summary>
    internal static TimeSpan WaitFromSetting(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DefaultWait;
        if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            || double.IsNaN(seconds) || seconds < 0)
            return DefaultWait;
        return seconds * TimeSpan.TicksPerSecond >= MaxWait.Ticks ? MaxWait : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Whether bytes an agent writes would press Enter (and so submit whatever line is there).</summary>
    internal static bool Submits(ReadOnlySpan<byte> bytes) => bytes.IndexOfAny((byte)'\r', (byte)'\n') >= 0;

    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private TaskCompletionSource _changed = NewSignal();

    // ---- the draft ----
    private int _count;
    private DateTimeOffset? _lastKey;

    // ---- the parser (user stream only; state carries across chunks) ----
    private enum Mode { Ground, Esc, Csi, Ss3, X10Mouse, Paste }
    private Mode _mode;
    private readonly System.Text.StringBuilder _csi = new();
    private int _x10Left;
    private int _pasteMatch;
    /// <summary>The Esc that opened <see cref="Mode.Esc"/> was the last byte of an earlier chunk.</summary>
    private bool _escEndedChunk;

    // A string sequence (OSC / DCS / APC / PM / SOS) that may be a terminal's reply.
    private enum ReplyPhase { OscStart, OscCode, Body }
    private bool _replyOpen;
    private ReplyPhase _replyPhase;
    private bool _replyIsOsc;
    private bool _replyAfterEsc;
    private int _replyCount;
    private DateTimeOffset? _replyLastKey;
    private long _replyKeySeq;
    private long _replyAnswerSeq;

    // ---- input sequence numbers (auto-continue's "has anyone typed since") ----
    private long _keySeq;
    private long _otherSeq;
    private long _answerSeq;
    private long _interruptSeq;
    private long _sentSeq;
    /// <summary>Reads the keys in what others write (an agent's send may hold an arrow too); null in that reader itself.</summary>
    private readonly UserDraft? _others;

    private static readonly System.Buffers.SearchValues<byte> EndsDraft =
        System.Buffers.SearchValues.Create([(byte)'\r', (byte)'\n', 0x03, 0x15]);

    private static readonly byte[] PasteEnd = "\u001b[201~"u8.ToArray();

    public UserDraft(TimeProvider? time = null) : this(time ?? TimeProvider.System, new UserDraft(TimeProvider.System, null)) { }

    private UserDraft(TimeProvider time, UserDraft? others) => (_time, _others) = (time, others);

    /// <summary>How many characters the user's unfinished line holds (0: none). Test seam.</summary>
    internal int Length { get { lock (_lock) return _count; } }

    /// <summary>
    /// Bumped on every key of the user's that types or edits (each <see cref="Touch"/>); a terminal's reply
    /// (cursor position, device attributes, colours), a mouse report or a focus event does not bump it.
    /// What auto-continue reads to know the user acted in the terminal since it armed.
    /// A key that a stopped program did not get counts too (<see cref="ObserveThrownAway"/>).
    /// </summary>
    internal long UserInputSeq { get { lock (_lock) return _keySeq; } }

    /// <summary>Bumped on every write anyone but the user's window makes (<see cref="ObserveOther"/>), Enter or not.</summary>
    internal long OtherInputSeq { get { lock (_lock) return _otherSeq; } }

    /// <summary>Bumped on every Enter, by anyone, that sends the line.</summary>
    internal long SentSeq { get { lock (_lock) return _sentSeq + (_others?.SentSeq ?? 0); } }

    /// <summary>
    /// Bumped on every key, by anyone, that can answer or dismiss a question on the screen: Enter, a character (the
    /// "y" or the "2" of a choice), Esc, Ctrl-C. Moving about it is not answering it: arrows, Tab, Space (it ticks a
    /// box), Backspace, a paste not yet submitted, the mouse, focus events and a terminal's replies do not bump it.
    /// What ends a needs-input report (<see cref="ManagedProcess"/>).
    /// </summary>
    internal long AnswerSeq
    {
        // While a string sequence may still turn out to be a terminal's reply, its text is not keys yet.
        get { lock (_lock) return (_replyOpen ? _replyAnswerSeq : _answerSeq) + (_others?.AnswerSeq ?? 0); }
    }

    /// <summary>Bumped on every Ctrl+C, by anyone, in each form a terminal is sent it; the same byte inside a paste is text.</summary>
    internal long InterruptSeq { get { lock (_lock) return _interruptSeq + (_others?.InterruptSeq ?? 0); } }

    /// <summary>
    /// Counts every key a person typed here, whatever it is: a key that draws text at the prompt without leaving a draft
    /// this can read (an arrow that recalls a command) still means the line is not the empty one it was.
    /// </summary>
    internal long LineSeq
    {
        get { lock (_lock) return (_replyOpen ? _replyKeySeq + _replyAnswerSeq : _keySeq + _answerSeq) + (_others?.LineSeq ?? 0); }
    }

    /// <summary>The open line as a live upgrade carries it (never its text); null when there is none.</summary>
    internal LiveUpgrade.HandedDraft? ForHandover()
    {
        lock (_lock) return _count > 0 && _lastKey is { } at ? new LiveUpgrade.HandedDraft(_count, at) : null;
    }

    /// <summary>The adopter's half, before anybody writes to the terminal.</summary>
    internal void Restore(LiveUpgrade.HandedDraft? draft)
    {
        if (draft is not { Count: > 0 }) return;
        lock (_lock)
        {
            _count = draft.Count;
            _lastKey = draft.LastKey;
        }
    }

    /// <summary>Completes at the next change to the draft (a key of the user's, or an Enter / Ctrl-C / Ctrl-U from anyone).</summary>
    internal Task NextChange() { lock (_lock) return _changed.Task; }

    /// <summary>Whether a draft is open now, within <paramref name="window"/> of the user's last key.</summary>
    public bool IsOpen(TimeSpan window)
    {
        lock (_lock)
            return window > TimeSpan.Zero && _count > 0 && _lastKey is { } at && _time.GetUtcNow() - at < window;
    }

    /// <summary>Bytes the user's window wrote to the terminal.</summary>
    public void ObserveUser(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        TaskCompletionSource signal;
        lock (_lock)
        {
            var escAtStart = _mode == Mode.Esc;
            for (var i = 0; i < bytes.Length; i++)
            {
                _escEndedChunk = escAtStart && i == 0;
                Step(bytes[i]);
            }
            _escEndedChunk = false;
            // An Esc written by itself is the Esc key; one that ends a longer write may open a sequence.
            if (bytes.Length == 1 && _mode == Mode.Esc) _answerSeq++;
            signal = Swap();
        }
        signal.TrySetResult();
    }

    /// <summary>Bytes anyone else wrote (an agent's send, send-keys, a typed message).</summary>
    public void ObserveOther(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        _others?.ObserveUser(bytes);
        if (bytes.IndexOfAny(EndsDraft) < 0)
        {
            lock (_lock) _otherSeq++;
            return;
        }
        TaskCompletionSource signal;
        lock (_lock)
        {
            _otherSeq++;
            _count = 0;
            _replyOpen = false;
            signal = Swap();
        }
        signal.TrySetResult();
    }

    /// <summary>
    /// A key that was pressed but not written to the program (<see cref="JobControlParent.WithoutSignalKeys"/>). It answers
    /// nothing and leaves the line as it is, yet somebody acted: auto-continue, which goes by that, stands down.
    /// </summary>
    public void ObserveThrownAway(bool fromUser)
    {
        TaskCompletionSource signal;
        lock (_lock)
        {
            if (fromUser)
            {
                Touch();
                _replyKeySeq++; // it is no part of a reply that is still coming in, so the reply's end keeps it
            }
            else _otherSeq++;
            signal = Swap();
        }
        signal.TrySetResult();
    }

    /// <summary>
    /// Waits while a draft is open: until the user submits or clears it, or <paramref name="window"/>
    /// has passed since their last key (each key restarts it). Zero window: returns at once.
    /// </summary>
    public async Task<DraftWaitResult> WaitAsync(TimeSpan window, CancellationToken ct)
    {
        if (window <= TimeSpan.Zero) return default;
        var start = _time.GetTimestamp();
        var waited = false;
        while (true)
        {
            Task changed;
            TimeSpan left;
            lock (_lock)
            {
                if (_count == 0 || _lastKey is not { } at)
                    return new(waited ? _time.GetElapsedTime(start) : TimeSpan.Zero, Expired: false, Held: waited);
                left = at + window - _time.GetUtcNow();
                if (left <= TimeSpan.Zero)
                    return new(waited ? _time.GetElapsedTime(start) : TimeSpan.Zero, Expired: waited, Held: waited);
                changed = _changed.Task;
            }
            waited = true;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(left, _time, stop.Token);
            await Task.WhenAny(changed, delay).ConfigureAwait(false);
            stop.Cancel();
            ct.ThrowIfCancellationRequested();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource Swap()
    {
        var old = _changed;
        _changed = NewSignal();
        return old;
    }

    // ---- classification -----------------------------------------------------------------------

    private void Step(byte b)
    {
        if (_replyOpen && WatchReply(b)) return;
        switch (_mode)
        {
            case Mode.Paste: PasteByte(b); return;
            case Mode.Esc: EscByte(b); return;
            case Mode.Csi: CsiByte(b); return;
            case Mode.Ss3:
                _mode = Mode.Ground;
                Touch(); // SS3 cursor / function key
                return;
            case Mode.X10Mouse:
                if (--_x10Left <= 0) _mode = Mode.Ground;
                return;
        }
        if (b == 0x1b) { _mode = Mode.Esc; return; }
        if (b < 0x80) Key(b, 0);
        else if ((b & 0xC0) != 0x80) { _count++; _answerSeq++; Touch(); }
    }

    /// <summary>Watches a possible reply string. True when <paramref name="b"/> was its terminator (consumed).</summary>
    private bool WatchReply(byte b)
    {
        if (_replyAfterEsc)
        {
            _replyAfterEsc = false;
            if (b == (byte)'\\') return CompleteReply();
            _replyOpen = false; // another sequence: it was a key, not a reply
            return false;
        }
        if (b == 0x1b) { _replyAfterEsc = true; return false; }
        if (_replyIsOsc && _replyPhase != ReplyPhase.Body)
        {
            if (b is >= (byte)'0' and <= (byte)'9') { _replyPhase = ReplyPhase.OscCode; return false; }
            if (b == (byte)';' && _replyPhase == ReplyPhase.OscCode) { _replyPhase = ReplyPhase.Body; return false; }
            _replyOpen = false; // "Alt+]" then typing: what follows stays counted
            return false;
        }
        if (b == 0x07 && _replyIsOsc) return CompleteReply();
        if (b < 0x20 || b == 0x7f) _replyOpen = false; // a control key, not reply text
        return false;
    }

    private bool CompleteReply()
    {
        _count = _replyCount;
        _lastKey = _replyLastKey;
        _keySeq = _replyKeySeq;
        _answerSeq = _replyAnswerSeq;
        _replyOpen = false;
        _mode = Mode.Ground;
        _csi.Clear();
        return true;
    }

    private void EscByte(byte b)
    {
        _mode = Mode.Ground;
        switch (b)
        {
            case (byte)'[': _mode = Mode.Csi; _csi.Clear(); return;
            case (byte)'O': _mode = Mode.Ss3; return;
            case (byte)']' or (byte)'P' or (byte)'_' or (byte)'^' or (byte)'X':
                // Typed provisionally (Alt+] is these same bytes); a terminator takes it back.
                _replyOpen = true;
                _replyIsOsc = b == (byte)']';
                _replyPhase = ReplyPhase.OscStart;
                _replyAfterEsc = false;
                _replyCount = _count;
                _replyLastKey = _lastKey;
                _replyKeySeq = _keySeq;
                _replyAnswerSeq = _answerSeq;
                Touch();
                return;
            case 0x1b:
                // Esc pressed alone (no effect on the draft), and this one may start a sequence.
                Touch();
                _mode = Mode.Esc;
                return;
        }
        if (b < 0x20 || b == 0x7f)
        {
            // An Esc that ended the previous write, then a control key: two keys (Esc, then that).
            // In one write it is Alt+key: legacy Shift+Enter is ESC CR and does not submit.
            if (_escEndedChunk) Key(b, 0);
            else Touch();
            return;
        }
        Touch(); // Alt+char: a shortcut, not text
    }

    private void CsiByte(byte b)
    {
        if (_csi.Length == 0 && b == (byte)'M')
        {
            _mode = Mode.X10Mouse; // ESC [ M + three coordinate bytes
            _x10Left = 3;
            return;
        }
        if (b is >= 0x40 and <= 0x7e)
        {
            _mode = Mode.Ground;
            Csi(_csi.ToString(), (char)b);
            _csi.Clear();
            return;
        }
        if (b < 0x20 || _csi.Length >= 64)
        {
            // Not a CSI after all (or a runaway one): drop it, and read a control byte as itself.
            _mode = Mode.Ground;
            _csi.Clear();
            if (b == 0x1b) _mode = Mode.Esc;
            else if (b < 0x20) Key(b, 0);
            return;
        }
        _csi.Append((char)b);
    }

    private void Csi(string body, char final)
    {
        switch (final)
        {
            case '~' when body == "200": _mode = Mode.Paste; _pasteMatch = 0; Touch(); return;
            case '~' when body == "201": return;
            case 'u': KittyKey(body); return;
            case '_': Win32Key(body); return;
            case 'A' or 'B' or 'C' or 'D' or 'H' or 'F' or 'P' or 'Q' or 'S' or 'Z' or '~':
                if (!body.StartsWith('<') && !body.StartsWith('?')) Touch(); // editing / function keys
                return;
            // R (cursor position report), c (device attributes), n, t, y, I/O (focus), M/m (mouse):
            // the terminal speaking, or the mouse — never the user's line.
        }
    }

    private void PasteByte(byte b)
    {
        if (b == PasteEnd[_pasteMatch])
        {
            if (++_pasteMatch == PasteEnd.Length) { _mode = Mode.Ground; _pasteMatch = 0; }
            return;
        }
        // A partial end marker that was text after all: count what it held (ASCII, one each).
        if (_pasteMatch > 0) { _count += _pasteMatch; _pasteMatch = 0; }
        if (b == 0x1b) { _pasteMatch = 1; Touch(); return; }
        if ((b & 0xC0) != 0x80) _count++;
        Touch();
    }

    /// <summary>
    /// One key by code point, with its modifier bits (kitty's encoding minus one: 1 Shift, 2 Alt,
    /// 4 Ctrl). Enter / Ctrl-C / Ctrl-U clear only unmodified — Shift+Enter is a newline in the
    /// line, not a submit; text counts unmodified or shifted.
    /// </summary>
    private void Key(int code, int bits)
    {
        Touch();
        if ((bits == 0 && code is 13 or 10 or 3 or 21) || (bits == 4 && code is 99 or 117))
        {
            _count = 0;
            if (code is not (21 or 117)) _answerSeq++; // Ctrl-U only empties the line
            if (code is 3 or 99) _interruptSeq++;
            if (code is 13 or 10) _sentSeq++;
            return;
        }
        if (bits == 0 && code == 27) { _answerSeq++; return; } // Esc, as kitty and win32 input mode send it
        if (bits == 0 && code is 8 or 127) { if (_count > 0) _count--; return; }
        if (bits is 0 or 1 && code >= 32 && code <= 0x10FFFF && !(code is >= 0x7f and < 0xa0)
            && !(code is >= 57344 and <= 63743))
        {
            _count++;
            if (code != ' ') _answerSeq++;
        }
    }

    /// <summary>The kitty keyboard protocol: <c>CSI code[:alt…] ; mods[:event] u</c>.</summary>
    private void KittyKey(string body)
    {
        var parts = body.Split(';');
        if (!int.TryParse(parts[0].Split(':')[0], out var code)) return;
        var mods = 1;
        var evt = "1";
        if (parts.Length > 1)
        {
            var m = parts[1].Split(':');
            if (m[0].Length > 0 && !int.TryParse(m[0], out mods)) return;
            if (m.Length > 1) evt = m[1];
        }
        if (evt == "3") return; // a release types nothing
        Key(code, (mods - 1) & ~0xC0); // caps / num lock are not modifiers
    }

    /// <summary>Win32 input mode: <c>CSI Vk;Sc;Uc;Kd;Cs;Rc _</c>.</summary>
    private void Win32Key(string body)
    {
        int[] p = [0, 0, 0, 0, 0, 1];
        var fields = body.Split(';');
        if (fields.Length > p.Length) return;
        for (var i = 0; i < fields.Length; i++)
            if (fields[i].Length > 0 && !int.TryParse(fields[i], out p[i])) return;
        int code = p[2], down = p[3], control = p[4], repeat = p[5];
        if (down == 0 || repeat <= 0 || code is >= 0xdc00 and <= 0xdfff) return;
        if (code is >= 0xd800 and <= 0xdbff) code = 0xfffd; // a surrogate pair's lead: one character
        // AltGr arrives as Ctrl+Alt with the character it typed; Ctrl+C / Ctrl+U arrive as their
        // control characters with Ctrl held, which already says "Ctrl".
        var ctrlHeld = (control & 12) != 0;
        var altHeld = (control & 3) != 0;
        var bits = ctrlHeld && altHeld && code >= 32
            ? 0
            : ((control & 16) != 0 ? 1 : 0) + (altHeld ? 2 : 0) + (ctrlHeld && code is not (3 or 21) ? 4 : 0);
        var before = _count;
        Key(code, bits);
        if (_count > before) _count += repeat - 1;
        else if (_count < before && _count > 0) _count = Math.Max(0, _count - (repeat - 1));
    }

    private void Touch()
    {
        _lastKey = _time.GetUtcNow();
        _keySeq++;
    }
}

/// <summary>
/// What <see cref="UserDraft.WaitAsync"/> did: whether it held at all (<paramref name="Held"/>), for how
/// long, and whether the window ran out with the draft still open.
/// </summary>
internal readonly record struct DraftWaitResult(TimeSpan Waited, bool Expired, bool Held);
