namespace BeagleTerm.Mosh;

/// <summary>
/// The client's end of one Mosh session, without a socket or a clock of its own: give it what arrived and the time, and send
/// what it says is due. Follows "Mosh: An Interactive Remote Shell for Mobile Clients" (Winstein and Balakrishnan, USENIX ATC
/// 2012), sections 2 and 3. Not thread-safe; times are milliseconds of one steady clock.
///
/// <para>Two things are kept in step. <b>What was typed</b> is a list that only grows, and state n is its first so many
/// entries. Every message carries all the host has not confirmed, from the last state it confirmed, so a lost one costs
/// nothing but time and nothing is typed twice. <b>The host's screen</b> comes as changes from one of its states to another.
/// A change is only good on the screen it was made from. The one state held is the newest, so a change from an older one is
/// left, the host is told again what is held here, and it then makes one that fits. That costs at most a round trip, and only
/// after a loss. A host that has forgotten the state held here (it keeps only so many while nothing of ours reaches it) would go
/// on like that for ever, so after <see cref="LostStepAfter"/> it is asked for a whole screen, by way of another size.</para>
/// </summary>
internal sealed class MoshSession : IDisposable
{
    // Sections 2.2 and 2.3 of the paper: never more than fifty frames a second, a tenth of a second for an answer that has
    // nothing else to say, a sign of life every three seconds, and a lost message is sent again within a second.
    internal const int FastestFrame = 20, SlowestFrame = 250, AnswerWithin = 100, Heartbeat = 3000;
    internal const int ShortestRetry = 50, LongestRetry = 1000;

    /// <summary>After this long without a word, what is unconfirmed goes out with the heartbeat only.</summary>
    internal const int QuietAfter = 10_000;

    /// <summary>The most typed bytes on their way at once; the rest waits here. Keeps one message within a few datagrams.</summary>
    internal const int Window = 8 * 1024;

    /// <summary>The most states on their way at once: the host keeps each of them until it hears that it need not.</summary>
    internal const int MaxStates = 32;

    /// <summary>Changes that all miss the state held, for this long: they will go on missing it.</summary>
    internal const int LostStepAfter = 2000;

    /// <summary>
    /// The most unpacked in a second; what comes beyond it is left as if lost. Fifty full screens a second are far below it, but a
    /// few bytes can stand for megabytes, and a host is not to have this computer unpack them without end.
    /// </summary>
    internal const int MaxUnpackedPerSecond = 16 << 20;

    private const int KeysPerEntry = 1024;

    private readonly MoshSealer _sealer;
    private readonly MoshAssembler _assembler = new();

    /// <summary>What was typed and is not confirmed. Entry i of it is entry <see cref="_confirmed"/>'s count + i of all.</summary>
    private readonly List<MoshInput> _typed = [];
    private readonly record struct State(ulong Number, long Count, long SentAt);
    private State _confirmed; // state 0: nothing typed
    private readonly List<State> _onTheirWay = [];
    private long _pendingBytes;

    private ulong _held;
    private long? _missingSince;
    private bool _wantsWhole;
    private (int Cols, int Rows) _size;
    private ulong _message;
    private long? _answerBy;
    private long _lastSent = long.MinValue / 2;
    private long _lastState = long.MinValue / 2;
    private ushort? _peerClock;
    private long _peerClockAt;
    private double _roundTrip = 1000, _variation = 500;
    private bool _measured;
    private long _unpackingSince = long.MinValue / 2;
    private long _unpacked;
    private bool _closing;
    private int _closingSent;

    public MoshSession(ReadOnlySpan<byte> key, int cols, int rows)
    {
        _sealer = new MoshSealer(key);
        Resize(cols, rows);
    }

    /// <summary>When the host was last heard from, on the caller's clock; null before the first time.</summary>
    public long? LastHeard { get; private set; }

    /// <summary>The program there has ended (or the server was told to stop); its last output has been given.</summary>
    public bool EndedByHost { get; private set; }

    /// <summary>The host has confirmed that we are leaving.</summary>
    public bool CloseConfirmed { get; private set; }

    /// <summary>Bytes typed that the host has not confirmed.</summary>
    public long Unconfirmed => _pendingBytes;

    /// <summary>The smoothed round trip in milliseconds; null before the first measurement.</summary>
    public int? RoundTrip => _measured ? (int)Math.Ceiling(_roundTrip) : null;

    /// <summary>Datagrams with a good seal that broke the protocol. A sound host sends none.</summary>
    public int Malformed { get; private set; }

    internal ulong Held => _held;

    internal int Retry => (int)Math.Clamp(Math.Ceiling(_roundTrip + 4 * _variation), ShortestRetry, LongestRetry);
    internal int Frame => (int)Math.Clamp(Math.Ceiling(_roundTrip / 2), FastestFrame, SlowestFrame);

    public void Type(ReadOnlySpan<byte> keys)
    {
        if (_closing || EndedByHost) return;
        for (var at = 0; at < keys.Length; at += KeysPerEntry)
            _typed.Add(new MoshInput(keys.Slice(at, Math.Min(KeysPerEntry, keys.Length - at)).ToArray()));
        _pendingBytes += keys.Length;
    }

    public void Resize(int cols, int rows)
    {
        if (_closing || EndedByHost) return;
        _size = (Math.Clamp(cols, 1, 1000), Math.Clamp(rows, 1, 1000));
        AddSize(_size.Cols, _size.Rows);
    }

    private void AddSize(int cols, int rows)
    {
        var size = new MoshInput(null, cols, rows);
        // Only the last of several sizes in a row counts, as long as none of them has been sent.
        if (_typed.Count > 0 && _typed[^1].Keys is null && NewestSent.Count < _confirmed.Count + _typed.Count) _typed[^1] = size;
        else _typed.Add(size);
    }

    /// <summary>Tells the host to end the session. Goes on until <see cref="CloseConfirmed"/> or the caller has waited enough.</summary>
    public void Close() => _closing = true;

    private State NewestSent => _onTheirWay.Count > 0 ? _onTheirWay[^1] : _confirmed;

    // ── from the host ──

    /// <summary>Takes a datagram; null when it brought nothing to show, whatever the reason. Anything from the network is safe to give.</summary>
    public MoshHostChange? Take(ReadOnlySpan<byte> datagram, long now)
    {
        if (_sealer.Open(datagram, out var newest) is not { } text) return null;
        try
        {
            var part = MoshPart.Read(text);
            if (newest)
            {
                LastHeard = now;
                (_peerClock, _peerClockAt) = (part.Clock, now);
                if (part.ClockBack != MoshPart.NoClock) Measure((ushort)((ushort)now - part.ClockBack));
            }
            return _assembler.Add(part) is { } whole && Unpack(whole, now) is { } message ? Take(message, now) : null;
        }
        catch (MoshFormatException)
        {
            Malformed++;
            return null;
        }
    }

    private MoshInstruction? Unpack(byte[] whole, long now)
    {
        if (now - _unpackingSince >= 1000) (_unpackingSince, _unpacked) = (now, 0);
        if (_unpacked >= MaxUnpackedPerSecond) return null;
        var size = MoshInstruction.MaxUnpacked; // one that can't be unpacked may have cost that much
        try { return MoshInstruction.Unpack(whole, out size); }
        finally { _unpacked += size; }
    }

    private MoshHostChange? Take(MoshInstruction message, long now)
    {
        Confirm(message.Ack);
        if (EndedByHost)
        {
            AnswerSoon(now, 0);
            return null;
        }
        // Read before it counts as held: a change that can't be read must not be confirmed. Only one that may fit is read at all.
        var change = message.To != _held && (message.From == _held || _wantsWhole && message.To > _held) ? MoshHostChange.Read(message.Diff) : null;
        if (change is null || message.From != _held && !change.Resized)
        {
            // Had already, or made from a screen we no longer hold (or never got): say what is held.
            if (message.Diff.Length > 0 || message.To == MoshInstruction.Shutdown) AnswerSoon(now, 0);
            if (message.To > _held) MissedAStep(now);
            return null;
        }
        _missingSince = null;
        if (_wantsWhole)
        {
            _wantsWhole = false;
            AddSize(_size.Cols, _size.Rows);
        }
        _held = message.To;
        EndedByHost = message.To == MoshInstruction.Shutdown;
        if (EndedByHost) AnswerSoon(now, 0);
        else if (message.Diff.Length > 0) AnswerSoon(now, AnswerWithin);
        return change;
    }

    private void MissedAStep(long now)
    {
        _missingSince ??= now;
        if (_wantsWhole || now - _missingSince < LostStepAfter) return;
        _wantsWhole = true;
        AddSize(_size.Cols, _size.Rows > 1 ? _size.Rows - 1 : 2);
    }

    private void AnswerSoon(long now, int within) => _answerBy = Math.Min(_answerBy ?? long.MaxValue, now + within);

    private void Confirm(ulong number)
    {
        if (number == MoshInstruction.Shutdown)
        {
            if (_closingSent > 0) CloseConfirmed = true;
            return;
        }
        var at = _onTheirWay.FindIndex(s => s.Number == number);
        if (at < 0) return; // confirmed before, or never sent
        var state = _onTheirWay[at];
        var entries = (int)(state.Count - _confirmed.Count);
        for (var i = 0; i < entries; i++) _pendingBytes -= _typed[i].Keys?.Length ?? 0;
        _typed.RemoveRange(0, entries);
        _onTheirWay.RemoveRange(0, at + 1);
        _confirmed = state;
    }

    /// <summary>RFC 6298's estimate, with the paper's shorter bounds (<see cref="Retry"/>).</summary>
    private void Measure(ushort took)
    {
        if (took > 5000) return; // held up by a sleep, or an old number
        if (!_measured) (_roundTrip, _variation, _measured) = (took, took / 2.0, true);
        else
        {
            _variation = 0.75 * _variation + 0.25 * Math.Abs(_roundTrip - took);
            _roundTrip = 0.875 * _roundTrip + 0.125 * took;
        }
    }

    // ── to the host ──

    /// <summary>When <see cref="Due"/> is next worth asking, if nothing arrives or is typed before.</summary>
    public long NextDue(long now)
    {
        var next = _lastSent + (!Leaving ? Heartbeat : _closingSent == 0 ? FastestFrame : Retry);
        // However many answers a host asks for, they go out as frames do.
        if (_answerBy is { } answer) next = Math.Min(next, Math.Max(answer, _lastSent + FastestFrame));
        if (!Leaving)
        {
            if (HasNew) next = Math.Min(next, _lastState + Frame);
            if (_onTheirWay.Count > 0 && !Quiet(now)) next = Math.Min(next, _lastSent + Retry);
        }
        return Math.Max(next, now);
    }

    private bool Leaving => _closing && !EndedByHost;

    private bool Quiet(long now) => now - (LastHeard ?? now) > QuietAfter;

    /// <summary>Something typed is in no state yet, and the window has room for another one.</summary>
    private bool HasNew => _onTheirWay.Count < MaxStates && NewestSent.Count < CountWithinWindow();

    private long CountWithinWindow()
    {
        var bytes = 0;
        for (var i = 0; i < _typed.Count; i++)
            if ((bytes += _typed[i].Keys?.Length ?? 0) > Window) return _confirmed.Count + i;
        return _confirmed.Count + _typed.Count;
    }

    /// <summary>The datagrams to send now; none when nothing is due.</summary>
    public IReadOnlyList<byte[]> Due(long now)
    {
        if (NextDue(now) > now) return [];
        if (Leaving)
        {
            _closingSent++;
            return Send(new MoshInstruction(_confirmed.Number, MoshInstruction.Shutdown, _held, _confirmed.Number, []), now);
        }
        if (HasNew && !EndedByHost)
        {
            _onTheirWay.Add(new State(NewestSent.Number + 1, CountWithinWindow(), now));
            _lastState = now;
        }
        var newest = NewestSent;
        var diff = MoshInput.Write(_typed.Take((int)(newest.Count - _confirmed.Count)));
        return Send(new MoshInstruction(_confirmed.Number, newest.Number, _held, _confirmed.Number, diff), now);
    }

    private List<byte[]> Send(MoshInstruction message, long now)
    {
        _lastSent = now;
        _answerBy = null;
        // The host's clock goes back once, moved on by as long as it lay here, so that only the way counts.
        var back = _peerClock is { } clock && now - _peerClockAt < 1000 ? (ushort)(clock + (now - _peerClockAt)) : MoshPart.NoClock;
        _peerClock = null;
        return MoshPart.Split(message.Pack(), ++_message, (ushort)now, back).Select(part => _sealer.Seal(part.Write())).ToList();
    }

    public void Dispose() => _sealer.Dispose();
}
