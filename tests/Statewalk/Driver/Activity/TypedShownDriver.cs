using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/typed-shown.kdl against <see cref="TypedEchoWatch"/>, the watch that says when typed letters are shown, over a
/// <see cref="PtyScreen"/> the driver draws on. It reads and draws as Claude Code does, each when the model says; its clock stands
/// still. The window is what it was told and what output it got, in that order of arrival. Observed: where the user sees each letter.
/// </summary>
sealed class TypedShownDriver() : TypedBoxDriver(enter: false)
{
    public const string Fixture = "claude-reads-late";
}

/// <summary>models/typed-proof.kdl: the same box, which has shown an x when an Enter is typed. Observed: whether letters typed behind it may show.</summary>
sealed class TypedEnterDriver() : TypedBoxDriver(enter: true)
{
    public const string Fixture = "claude-behind-an-enter";
}

/// <summary>models/typed-asks.kdl: starts as <see cref="TypedEnterDriver"/> does; then the program puts a box that asks for a key in the place of its message box, and hangs.</summary>
sealed class TypedAsksDriver() : TypedBoxDriver(enter: true)
{
    public const string Fixture = "claude-asks-for-a-secret";
}

/// <summary>What the three above share: Claude Code's box on a screen, and the watch over it.</summary>
abstract class TypedBoxDriver : IScenarioDriver, ITypedTerminal
{
    private const int Cols = 40;
    private readonly PtyScreen _screen = new("sw-typed-shown", Cols, 12);
    private readonly TypedEchoWatch _watch;
    private string _typed = "", _unread = "", _read = "", _drawn = "", _onWindow = "";
    private long _through;
    private int _frame;
    private readonly bool _enter;
    private bool _asks, _cut;

    protected TypedBoxDriver(bool enter)
    {
        _watch = new TypedEchoWatch("sw-typed-shown", this, new StandingClock());
        _enter = enter;
        Paint();
    }

    public async Task<Reply?> StartAsync()
    {
        if (!_enter) return null;
        foreach (var step in (Func<Task<Reply>>[])[() => TypeAsync('x'), () => ReadAsync(1), DrawReadAsync])
            if (await step() is { Result: not "done" } fault) return fault;
        return null;
    }

    public void Dispose() => _watch.End();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "typeA": return await TypeAsync('a');
            case "typeB": return await TypeAsync('b');
            case "readA" or "readB": return await ReadAsync(_unread.Length);
            case "readOnlyA": return await ReadAsync(1);
            case "drawA" or "drawB": return await DrawReadAsync();
            case "typeEnter": return await TypeAsync('\r');
            case "readEnter": return await ReadAsync(1);
            case "answers": return await DrawReadAsync();
            case "typeLetter": return await TypeAsync('b');
            case "asks":
                (_asks, _drawn) = (true, "");
                return await DrawAsync();
            case "turn" or "rest": return await DrawAsync();
            case "cut": return await DrawFirstPartAsync();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private async Task<Reply> TypeAsync(char key)
    {
        _typed += key;
        var name = new TypedName("page", 1, _typed.Length, false);
        _watch.Typed(name, Encoding.UTF8.GetBytes([key]));
        // The watch may look before the key is written.
        if (await LookAsync(drew: false) is { Result: not "done" } early) return early;
        _unread += key;
        _watch.Settled(name);
        return await LookAsync(drew: false);
    }

    private Task<Reply> DrawReadAsync()
    {
        _drawn = _read[(_read.LastIndexOf('\r') + 1)..];
        return DrawAsync();
    }

    private async Task<Reply> ReadAsync(int keys)
    {
        (_read, _unread) = (_read + _unread[..keys], _unread[keys..]);
        return await LookAsync(drew: false);
    }

    /// <summary>As the read loop does it: on the session server's screen, then the watch, then the output to the window.</summary>
    private Task<Reply> DrawAsync()
    {
        Paint();
        _cut = false;
        return ArrivedAsync(_drawn);
    }

    /// <summary>The read loop got only the beginning of a picture: the window's box is as it was until the rest comes.</summary>
    private Task<Reply> DrawFirstPartAsync()
    {
        _screen.Feed("\x1b[?25l\x1b[H\x1b[2J* Working"u8);
        _cut = true;
        return ArrivedAsync(_onWindow);
    }

    private async Task<Reply> ArrivedAsync(string box)
    {
        if (_through < _typed.Length) await _watch.OutputAsync();
        var told = _through;
        _onWindow = box;
        // Told after the output is told too late.
        var late = await LookAsync(drew: false);
        return _through == told ? late : Reply.Fault("the window was told after it got the output");
    }

    private async Task<Reply> LookAsync(bool drew)
    {
        await _watch.LookAsync(drew);
        // A window that missed the word asks for it, and gets the same.
        return _typed.Length == 0 || _watch.ShownTo("page") is { } s && s.Through == _through ? Reply.Done()
            : Reply.Fault($"told {_through}, but answers {_watch.ShownTo("page")?.Through}");
    }

    private void Paint()
    {
        var rule = new string('─', Cols - 1);
        _screen.Feed(Encoding.UTF8.GetBytes("\x1b[?25l\x1b[H\x1b[2J" + string.Join("\r\n",
            $"{(_asks ? "Paste your API key" : "✻ Working…")} {++_frame}s", rule, $"❯ {_drawn}\x1b[7m \x1b[0m", rule, "  ? for shortcuts")));
    }

    public TypingField? Field() => _screen.TryAgentBox("claude");
    public int? Unread() => _unread.Length;
    public bool EchoesItself() => false;
    public string Shows() => "box";
    public string? Place(string? typist) => "100.runs";

    public Task TellAsync(string notification)
    {
        using var said = JsonDocument.Parse(notification);
        _through = said.RootElement.GetProperty("params").GetProperty("through").GetInt64();
        return Task.CompletedTask;
    }

    private Reply Seen(int seq)
    {
        if (_typed.Length < seq) return Reply.Ok("NotTyped");
        var (told, inBox) = (_through >= seq, _onWindow.Length >= seq);
        return Reply.Ok((told, inBox) switch
        {
            (true, true) => "Shown",
            (true, false) => "Gone",
            (false, true) => "Twice",
            _ => _read.Length >= seq ? "Read" : "Taken",
        });
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "First" => Seen(1),
        "Second" => Seen(2),
        "Spinner" => Reply.Ok(_cut ? "Cut" : "Turning"),
        "Enter" => Reply.Ok(!_typed.EndsWith('\r') ? "NotTyped" : _unread != "" ? "Unread" : _drawn != "" ? "Read" : "Answered"),
        "Box" => Reply.Ok(_asks ? "Asks" : "Message"),
        "Key" => Reply.Ok(_typed.Length > 1 ? "Unread" : "NotTyped"),
        "Letters" => Reply.Ok(_watch.BoxShows(Field()) ? "MayShow" : "Counted"),
        _ => Reply.Unsupported($"no machine {machine}"),
    });

    /// <summary>Nothing happens by time alone: the watch looks when the driver says so.</summary>
    private sealed class StandingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Never();

        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
