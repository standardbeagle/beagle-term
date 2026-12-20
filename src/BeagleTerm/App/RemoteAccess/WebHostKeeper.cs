namespace BeagleTerm.App.RemoteAccess;

/// <summary>What Settings → Remote access says about a host that ended by itself: a sentence, and since when.</summary>
internal sealed record WebHostNote(string Text, DateTimeOffset At);

/// <summary>
/// Keeps the web host the user started running while a desktop window is open. One that ended without being stopped
/// (<see cref="WebHostControl.Died"/>) is started again with exactly the arguments it ran with, so it is never
/// published more widely than the user chose; one the user stopped has no web.json and stays stopped.
/// <para>
/// Bounded: at most <see cref="MaxStarts"/> starts within <see cref="StartWindow"/>. Past that it stops trying until
/// someone starts the host (Settings, <c>bctl web start</c>) or the next window opens, and <see cref="Note"/> says so
/// and why.
/// </para>
/// </summary>
internal sealed class WebHostKeeper
{
    internal const int MaxStarts = 3;
    internal static readonly TimeSpan StartWindow = TimeSpan.FromHours(1);
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>A death is acted on only when it still stands after this: a stop by hand removes web.json just after its kill.</summary>
    internal static readonly TimeSpan ConfirmAfter = TimeSpan.FromSeconds(5);

    private readonly WebHostControl _host;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<(WebHostInfo? Host, string? Error)>> _start;
    private readonly TimeProvider _time;
    private readonly Action<string> _log;
    private readonly List<DateTimeOffset> _starts = [];
    private IReadOnlyList<string>? _recorded;
    private bool _gaveUp;
    private volatile WebHostNote? _note;

    /// <param name="recorded">The arguments of a host an app update stopped, to start now; null when there is none.</param>
    public WebHostKeeper(WebHostControl host, IReadOnlyList<string>? recorded, Action<string> log, TimeProvider? time = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<(WebHostInfo? Host, string? Error)>>? start = null)
    {
        _host = host;
        _recorded = recorded;
        _log = log;
        _time = time ?? TimeProvider.System;
        _start = start ?? host.StartWithArgsAsync;
    }

    /// <summary>This process's keeper, once the desktop window has started it.</summary>
    public static WebHostKeeper? ForWindow { get; private set; }

    /// <summary>The last thing it did about a host that ended, or null.</summary>
    public WebHostNote? Note => _note;

    public static void KeepForWindow(WebHostControl host, IReadOnlyList<string>? recorded, Action<string> log)
    {
        var keeper = new WebHostKeeper(host, recorded, log);
        ForWindow = keeper;
        _ = Task.Run(() => keeper.RunAsync(CancellationToken.None));
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try { await CheckAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    _log($"[WebHostKeeper] check failed: {ex.GetType().Name}");
                }
                await Task.Delay(CheckEvery, _time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One look at the host: starts it again when it ended by itself and there are starts left.</summary>
    internal async Task CheckAsync(CancellationToken ct)
    {
        if (_host.Running() is not null)
        {
            _recorded = null;
            if (_gaveUp) (_gaveUp, _note) = (false, null);   // someone started it
            return;
        }

        IReadOnlyList<string> args;
        string why;
        if (_recorded is { } updated)
        {
            (args, why) = (updated, "The app update stopped the web host");
        }
        else
        {
            if (_host.Died() is not { } dead)
            {
                (_gaveUp, _note) = (false, null);   // stopped, or never started: nothing to say
                return;
            }
            if (_gaveUp) return;
            await Task.Delay(ConfirmAfter, _time, ct).ConfigureAwait(false);
            if (_host.Died() is not { } still || still.Pid != dead.Pid) return;
            (args, why) = (still.Args, still.Ended is { } ended
                ? $"The web host ended: {ended}"
                : "The web host ended without saying why (it was ended from outside, or the computer went down)");
        }

        var now = _time.GetUtcNow();
        _starts.RemoveAll(t => now - t >= StartWindow);
        if (_starts.Count >= MaxStarts)
        {
            _gaveUp = true;
            _recorded = null;
            var last = _note?.Text;
            Say($"{why}. It was started {MaxStarts} times within an hour, so it is not started again until you do."
                + (last is not null && last.Contains(NotStarted, StringComparison.Ordinal) ? " " + last[last.IndexOf(NotStarted, StringComparison.Ordinal)..] : ""));
            return;
        }

        _starts.Add(now);
        var (host, error) = await _start(args, ct).ConfigureAwait(false);
        if (host is not null)
        {
            _recorded = null;
            Say($"{why}. It was started again.");
        }
        else
        {
            Say($"{why}. {NotStarted} {error}");
        }
    }

    private const string NotStarted = "Starting it again did not work:";

    private void Say(string text)
    {
        if (_note?.Text != text) _note = new WebHostNote(text, _time.GetUtcNow());
        _log($"[WebHostKeeper] {text}");
    }
}
