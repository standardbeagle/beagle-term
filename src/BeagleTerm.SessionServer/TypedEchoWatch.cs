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
    string? Place();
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
    private string? _toldShows, _toldPlace;
    /// <summary>Output came while nothing was pending: the shell may be back at its prompt, or another program in front.</summary>
    private volatile bool _moved;
    private volatile bool _pending, _ended, _followed;

    /// <summary>Keys the program has not shown.</summary>
    public bool Pending => _pending;

    /// <inheritdoc cref="TypedEcho.ActsPending"/>
    public bool ActsPending { get { lock (_echo) return _echo.ActsPending; } }

    /// <summary>A box that has shown a typed letter, and holds what the keys so far should have left in it.</summary>
    public bool BoxShows(TypingField? field)
    {
        lock (_echo) return field is { Box: true, Inside: false } && _echo.BoxEchoes && !_echo.ActsPending && (!_echo.Pending || _echo.Follows);
    }

    /// <inheritdoc cref="TypedEcho.LineHides"/>
    public bool LineHides { get { lock (_echo) return _echo.LineHides; } }

    /// <summary>A numbered key is about to be written: the program's answer may be here before the write returns.</summary>
    public void Typed(TypedName name, ReadOnlySpan<byte> bytes)
    {
        var (before, place) = (terminal.Field(), terminal.Place());
        lock (_echo)
        {
            if (_ended) return;
            if (place != _place) _echo.AnotherProgram();
            _place = place;
            _echo.Typed(name, bytes, before, clock.GetUtcNow().UtcDateTime);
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

    /// <summary>It was refused, so the terminal does not have it.</summary>
    public void NotWritten(TypedName name) { lock (_echo) _echo.NotWritten(name); }

    /// <inheritdoc cref="TypedEcho.Spent"/>
    public void Spent(TypedName name) { lock (_echo) _echo.Spent(name); }

    /// <summary>Something without a number was typed.</summary>
    public void TypedByAnother()
    {
        if (!_pending) return;
        lock (_echo) _echo.TypedByAnother();
    }

    /// <summary>The last key shown to <paramref name="typist"/>, for a window that comes back and missed what it was told.</summary>
    public (long Run, long Through)? ShownTo(string typist)
    {
        lock (_echo) return _echo.Shown is { } s && s.Typist == typist ? (s.Run, s.Through) : null;
    }

    /// <summary>Read loop: output is on the screen here and has not been sent to the window.</summary>
    public Task OutputAsync()
    {
        if (_pending) return LookAsync(drew: true);
        // A window whose link goes away must know by then what typing shows, so it is told of a change with no key typed. Not at every output.
        if (_followed && !_moved)
        {
            _moved = true;
            Watch();
        }
        return Task.CompletedTask;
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

    internal async Task LookAsync(bool drew)
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            // What was read is asked first: a draw that comes after it is then never missed.
            var unread = terminal.Unread();
            var echoed = terminal.EchoesItself();
            var field = terminal.Field();
            (string Typist, long Run, long Through) shown;
            bool follows, waited;
            lock (_echo)
            {
                waited = _pending || _echo.Pending;
                _drew |= drew;
                _echo.Look(field, unread, echoed, _drew, clock.GetUtcNow().UtcDateTime);
                _drew = false;
                _pending = _echo.Pending;
                if (_echo.Shown is not { } s) return;
                (shown, follows) = (s, _echo.Follows);
            }
            var shows = terminal.Shows();
            var place = terminal.Place();
            // With nothing pending the window looks for the place itself; only what typing shows and goes to is news.
            if (!waited && shows == _toldShows && place == _toldPlace) return;
            (_toldShows, _toldPlace) = (shows, place);
            var at = follows ? TypingPoint.Of(shows, field) : null;
            var tell = new { processId, typist = shown.Typist, run = shown.Run, through = shown.Through, shows, place, at };
            if (tell.Equals(_told)) return;
            _told = tell;
            await terminal.TellAsync(JsonRpcProtocol.SerializeNotification(Method, tell)).ConfigureAwait(false);
        }
        finally { _turn.Release(); }
    }
}
