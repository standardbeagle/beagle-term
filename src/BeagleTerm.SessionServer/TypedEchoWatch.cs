using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>What the watch asks its terminal.</summary>
internal interface ITypedTerminal
{
    TypingField? Field();
    /// <summary>Bytes typed that the program has not read; null when this host can't say.</summary>
    int? Unread();
    /// <summary>The terminal shows typing by itself, or hides it on purpose.</summary>
    bool EchoesItself();
    string Shows();
    /// <summary>The place it types into (<see cref="ManagedProcess.TypingPlace"/>); with <paramref name="typist"/>, as that block is told it.</summary>
    string? Place(string? typist = null);
    /// <summary>To the window that holds the terminal.</summary>
    Task TellAsync(string notification);
}

/// <summary>Where a window may draw letters the program has not shown (<see cref="TypingField"/>), as it is sent.</summary>
internal sealed record TypingPoint(int Row, int Col, int Left, int Cols, int Rows, string Before, bool Box)
{
    public static TypingPoint? Of(string shows, TypingField? field) => shows is "shown" or "box" && field is { Inside: false } f
        ? new(f.Row, f.Col, f.Left, f.Cols, f.Rows, f.Before, f.Box) : null;
}

/// <summary>
/// Tells the window when keys it typed have been shown (<c>process.typed</c>, <see cref="TypedEcho"/>). It looks after every
/// output, before the window gets that output, so the window has taken its own copy of a letter away when the program's arrives.
/// While keys are pending it also looks every <see cref="Every"/>, since a program can read a key and draw nothing.
/// <para>
/// A window that was last told that letters may be shown is told that they may not any more before it gets the output that
/// says why, a password prompt for one, whoever typed what led to it.
/// </para>
/// </summary>
internal sealed class TypedEchoWatch(string processId, ITypedTerminal terminal, TimeProvider clock)
{
    internal const string Method = "process.typed";
    internal static readonly TimeSpan Every = TimeSpan.FromMilliseconds(100);

    private readonly TypedEcho _echo = new();
    private readonly SemaphoreSlim _turn = new(1, 1);
    private object? _told;
    private string? _place;
    private bool _watching, _drew;
    /// <summary>
    /// Keys numbered so far, the newest of them, and how many were numbered when the newest had its write behind it. Between its
    /// number and its write a key is not in the terminal: a count of nothing unread says nothing about it.
    /// </summary>
    private long _numbered, _settled;
    private TypedName _newest;
    /// <summary>What was unread when the newest key got its number. More than that later: it is in the terminal, though its write may not have returned.</summary>
    private int? _unreadBefore;
    private volatile string? _toldShows;
    private string? _toldPlace;
    /// <summary>Output came while nothing was pending: the shell may be back at its prompt, or another program in front.</summary>
    private volatile bool _moved;
    private volatile bool _pending, _ended, _followed;
    /// <summary>The last word to the window, here or in an answer to it, was that letters may be shown.</summary>
    private volatile bool _open;
    /// <summary>Something without a number was typed that does more than write, and the program has not answered it.</summary>
    private volatile bool _anotherActs;
    /// <summary>For how long nobody has read what the program draws, and since when that is so now.</summary>
    private TimeSpan _deaf;
    private DateTime? _deafSince;

    /// <summary>
    /// The time in which the program could be heard. A key is given up when no echo came for a while, and behind a link that takes nothing
    /// the read loop waits with its last output, so an echo may be there and unread.
    /// </summary>
    private DateTime HeardUntil()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        lock (_echo) return now - _deaf - (_deafSince is { } since ? now - since : TimeSpan.Zero);
    }

    /// <summary>Read loop: it waits for output, or it has some and is busy with it.</summary>
    public void Listens(bool listens)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        lock (_echo)
        {
            if (listens && _deafSince is { } since) _deaf += now - since;
            _deafSince = listens ? null : _deafSince ?? now;
        }
    }

    /// <summary>It does more than write a letter or take one back, and the terminal did not say it by itself.</summary>
    internal static bool Acts(ReadOnlySpan<byte> bytes) => bytes.IndexOfAnyInRange((byte)0, (byte)0x1f) >= 0 && !TypedEcho.IsReport(bytes);

    private static bool Opens(string shows) => shows is "shown" or "box";

    /// <summary>Keys the program has not shown.</summary>
    public bool Pending => _pending;

    /// <inheritdoc cref="TypedEcho.ActsPending"/>
    public bool ActsPending { get { lock (_echo) return _anotherActs || _echo.ActsPending; } }

    /// <summary>An agent's known message box that has shown a typed letter, and holds what the keys so far should have left in it.</summary>
    public bool BoxShows(TypingField? field)
    {
        var place = terminal.Place();
        lock (_echo) return place == _place && field is { Box: true, Message: true, Inside: false } f && _echo.Echoes(f) && !_anotherActs && !_echo.ActsPending && (!_echo.Pending || _echo.Follows);
    }

    /// <inheritdoc cref="TypedEcho.BoxDiffers"/>
    public bool BoxDiffers { get { lock (_echo) return _echo.BoxDiffers; } }

    /// <inheritdoc cref="TypedEcho.LineHides"/>
    public bool LineHides { get { lock (_echo) return _echo.LineHides; } }

    /// <summary>A numbered key is about to be written: the program's answer may be here before the write returns.</summary>
    public void Typed(TypedName name, ReadOnlySpan<byte> bytes)
    {
        var (before, place, unread) = (terminal.Field(), terminal.Place(), terminal.Unread());
        lock (_echo)
        {
            if (_ended) return;
            if (place != _place) _echo.BoxUnknown();
            _place = place;
            _numbered++;
            _newest = name;
            _unreadBefore = unread;
            _echo.Typed(name, bytes, before, HeardUntil());
            _pending = _followed = true;
        }
        Watch();
    }

    private void Watch()
    {
        lock (_echo)
        {
            if (_watching || _ended) return;
            _watching = true;
        }
        _ = Task.Run(WatchAsync);
    }

    /// <summary>Its write is over, whatever came of it: from now on the count of unread bytes speaks of it too.</summary>
    public void Settled(TypedName name)
    {
        lock (_echo)
        {
            // A key of another block may have come since, and that one's write is still to come.
            if (name != _newest || _settled == _numbered) return;
            _settled = _numbered;
            if (!_drew || _ended) return;
        }
        // The program drew before this was known, perhaps in answer to the key.
        _ = Task.Run(LookAgainAsync);
    }

    private async Task LookAgainAsync()
    {
        try { await LookAsync(drew: false).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"Process {processId}: no look after a typed key: {ex.GetType().Name}"); }
    }

    /// <summary>It was refused, so the terminal does not have it.</summary>
    public void NotWritten(TypedName name) { lock (_echo) _echo.NotWritten(name); }

    /// <inheritdoc cref="TypedEcho.Spent"/>
    public void Spent(TypedName name) { lock (_echo) _echo.Spent(name); }

    /// <summary>Something without a number was typed. <paramref name="acts"/>: more than letters.</summary>
    public void TypedByAnother(bool acts)
    {
        if (acts) _anotherActs = true;
        if (!_pending) return;
        lock (_echo)
        {
            // What is unread from now on may be that.
            _unreadBefore = null;
            _echo.TypedByAnother();
        }
    }

    /// <summary>The last key shown to <paramref name="typist"/>, for a window that comes back and missed what it was told.</summary>
    public (long Run, long Through)? ShownTo(string typist)
    {
        lock (_echo) return _echo.Shown is { } s && s.Typist == typist ? (s.Run, s.Through) : null;
    }

    /// <summary>A window shows this terminal: from now on it is told what typing shows, with no key typed too.</summary>
    public void Follow() => _followed = true;

    /// <summary>An answer to the window is about to say <paramref name="shows"/>.</summary>
    public void Answering(string shows) => _open |= Opens(shows);

    /// <summary>
    /// It has the answer. If that is no longer so, the word that said so may have come before it. Also where that word was that letters
    /// may be shown: the window believes what came last, and would wait for an echo.
    /// </summary>
    public Task AnsweredAsync(string shows)
    {
        if (!Opens(shows)) return _toldShows is { } told && Opens(told) ? LookAsync(drew: false, again: true) : Task.CompletedTask;
        _open = true;
        return Opens(terminal.Shows()) ? Task.CompletedTask : LookAsync(drew: false);
    }

    /// <summary>Read loop: output is on the screen here and has not been sent to the window.</summary>
    public Task OutputAsync()
    {
        if (_anotherActs && terminal.Unread() is null or 0) _anotherActs = false;
        PlaceMayHaveMoved();
        return _pending || _open ? LookAsync(drew: true) : Task.CompletedTask;
    }

    /// <summary>
    /// A window whose link goes away must know by then what typing shows and goes to, so it is told of a change with no key typed. It
    /// looks a moment later, on another thread, and once for all that comes until then.
    /// </summary>
    public void PlaceMayHaveMoved()
    {
        if (!_followed || _pending || _moved) return;
        _moved = true;
        Watch();
    }

    public void End() => _ended = true;

    private async Task WatchAsync()
    {
        try
        {
            while (!_ended)
            {
                await Task.Delay(Every, clock).ConfigureAwait(false);
                _moved = false;
                await LookAsync(drew: false).ConfigureAwait(false);
                lock (_echo)
                    if (!_echo.Pending && !_moved)
                    {
                        _watching = false;
                        return;
                    }
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Process {processId}: typed keys are not followed any more: {ex.GetType().Name}");
            lock (_echo) _watching = _moved = false;
        }
    }

    /// <param name="again">That letters may be shown is said once more, if it is still so.</param>
    internal async Task LookAsync(bool drew, bool again = false)
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            long settled, numbered;
            int? unreadBefore;
            lock (_echo) (settled, numbered, unreadBefore) = (_settled, _numbered, _unreadBefore);
            // What was read is asked first: a draw that comes after it is then never missed.
            var unread = terminal.Unread();
            var echoed = terminal.EchoesItself();
            var field = terminal.Field();
            (string Typist, long Run, long Through) shown = ("", 0, 0);
            bool follows, waited;
            lock (_echo)
            {
                waited = _pending || _echo.Pending;
                // Another's input may have come while they were counted: then the baseline is gone, and only the end of the write tells.
                if (unread > unreadBefore && _unreadBefore is not null && _settled < numbered) _settled = numbered;
                // A key was not written yet when they were counted: it is unread, though the terminal has nothing.
                var unwritten = unread == 0 && settled != _numbered;
                if (unwritten) unread = 1;
                _drew |= drew;
                var before = _echo.Shown;
                _echo.Look(field, unread, echoed, _drew, HeardUntil());
                // Its write may be over all the same, and this the program's answer: the draw counts in the next look too, unless
                // it was the answer to a key before.
                _drew &= unwritten && _echo.Pending && _echo.Shown == before;
                _pending = _echo.Pending;
                // Nobody has typed a numbered key here yet: what typing shows is news all the same.
                if (_echo.Shown is { } s) shown = s;
                follows = _echo.Follows;
            }
            var place = terminal.Place();
            // Another program is in front, though the old one's box may still be on the screen.
            lock (_echo)
                if (place != _place)
                {
                    _echo.BoxUnknown();
                    _place = place;
                }
            var shows = terminal.Shows();
            if (shows == "hidden") lock (_echo) _echo.BoxUnknown();
            // With nothing pending the window looks for the place itself; only what typing shows and goes to is news.
            var closes = _open && !Opens(shows);
            again &= Opens(shows);
            place = terminal.Place(shown.Typist);
            if (!closes && !waited && !again && shows == _toldShows && place == _toldPlace) return;
            (_toldShows, _toldPlace) = (shows, place);
            var at = follows ? TypingPoint.Of(shows, field) : null;
            var tell = new { processId, typist = shown.Typist, run = shown.Run, through = shown.Through, shows, place, at };
            if (!closes && !again && tell.Equals(_told)) return;
            _told = tell;
            _open = Opens(shows);
            await terminal.TellAsync(JsonRpcProtocol.SerializeNotification(Method, tell)).ConfigureAwait(false);
        }
        finally { _turn.Release(); }
    }
}
