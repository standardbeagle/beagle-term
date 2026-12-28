using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// A claude terminal whose program is played here (<see cref="FeedPty.OnTyped"/>): it draws a menu, moves its highlight on an
/// arrow, and on Enter notes what it was asked and what it heard. No agent program runs.
/// </summary>
sealed class PlayedPrompt : IDisposable
{
    public static readonly string[] Choices = ["Yes", "No, and tell Claude what to do differently (esc)"];

    private ProcessRpcHandler _processes;
    private readonly FeedPty _pty = new() { SupportsCancellableRead = true };
    private readonly Lock _lock = new();
    private readonly List<(string File, string Choice)> _heard = [];
    private string? _file;
    private int _highlighted;
    private readonly List<string> _unread = [];
    private bool _busy;

    public PlayedPrompt(ProcessRpcHandler processes, Peer window)
    {
        _processes = processes;
        Terminal = NewTerminal("sw-prompt-" + Guid.NewGuid().ToString("N")[..8]);
        _pty.OnTyped = Hears;
        Terminal.AttachAndStartReading(window.Client);
        processes.SeedProcessForTest(Terminal);
        processes.SeedOwnerForTest(Terminal.Model.Id, window.Client.Id);
    }

    private ManagedProcess NewTerminal(string id) => new(new ProcessModel
    {
        Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty,
        Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
    }, _pty, onExited: null, hasScreen: true) { ProcessTable = () => [] };

    /// <summary>
    /// A live upgrade: <paramref name="next"/> takes the terminal over from what the manifest says. Its screen starts empty and
    /// the program draws at once, before any time passes. False when the old daemon did not stop reading.
    /// </summary>
    public async Task<bool> MoveToAsync(ProcessRpcHandler next, Peer window, TimeProvider clock)
    {
        if (!await Terminal.FreezeAsync(Waits.Bound)) return false;
        var handed = JsonSerializer.Deserialize<HandedProcess>(JsonSerializer.Serialize(
            _processes.DescribeForHandover(Terminal, 0, -1, screen: null), HandoverManifest.Json), HandoverManifest.Json)!;
        var (donor, was) = (_processes, Terminal);
        var taken = NewTerminal(was.Model.Id);
        taken.StatusClock = clock;
        taken.RestoreActivity(handed.Activity, clock.GetUtcNow().UtcDateTime);
        next.AdoptHandedOver(taken, handed);
        next.SeedOwnerForTest(taken.Model.Id, window.Client.Id);
        donor.ForgetHandedOver(was);
        (_processes, Terminal) = (next, taken);
        lock (_lock) Draw();
        return await Waits.UntilAsync(() => DrawnIsRead);
    }

    public ManagedProcess Terminal { get; private set; }
    /// <summary>The program leaves its question up after Enter, until it is told to go on.</summary>
    public bool StaysUp { get; init; }
    public bool Ended => _pty.Ended;
    /// <summary>What it drew last is on the daemon's screen.</summary>
    public bool DrawnIsRead => _pty.IsRead;
    /// <summary>The file it asks about now; null while it shows no question.</summary>
    public string? Asking { get { lock (_lock) return _file; } }
    public IReadOnlyList<(string File, string Choice)> Heard { get { lock (_lock) return [.. _heard]; } }
    /// <summary>The question as a window is shown it: null when it gets no answer buttons.</summary>
    public PromptView? Shown => _processes.ProjectTerminalOf(Terminal).Prompt;
    /// <summary>What the daemon would read from the screen now, whatever it remembers.</summary>
    public bool OnScreen => Terminal.WatchFrame(styles: false) is { } screen && PromptReader.Read("claude", screen.Frame) is not null;

    public void Ask(string file) { lock (_lock) { (_file, _highlighted) = (file, 0); Draw(); } }
    /// <summary>From now on it leaves its keys unread.</summary>
    public void Stall() { lock (_lock) _busy = true; }
    /// <summary>It reads the keys that waited for it, in their order.</summary>
    public void ReadsItsKeys()
    {
        string[] keys;
        lock (_lock) { _busy = false; keys = [.. _unread]; _unread.Clear(); }
        foreach (var key in keys) Hears(key);
    }
    /// <summary>It throws away the keys that waited for it and goes on without its question.</summary>
    public void DropsItsKeys() { lock (_lock) { _busy = false; _unread.Clear(); } Work(); }
    public void Work() { lock (_lock) { _file = null; Draw(); } }
    public void End() => _pty.Kill();

    public void Dispose()
    {
        try { Terminal.Dispose(); } catch (Exception) { }
    }

    private void Draw() => _pty.Feed(_file is null
        ? "\u001b[2J\u001b[H* Working\r\n"
        : "\u001b[2J\u001b[H" + new string('─', 60) + "\r\n Create file\r\n " + _file + "\r\n\r\n"
          + $" Do you want to create {_file}?\r\n"
          + string.Concat(Choices.Select((c, i) => $" {(i == _highlighted ? '❯' : ' ')} {i + 1}. {c}\r\n"))
          + "\r\n Esc to cancel · Tab to amend\r\n");

    private void Hears(string keys)
    {
        lock (_lock)
        {
            if (_busy) { _unread.Add(keys); return; }
            if (_file is null) return;
            switch (keys)
            {
                case "\u001b[A": _highlighted = Math.Max(0, _highlighted - 1); break;
                case "\u001b[B": _highlighted = Math.Min(Choices.Length - 1, _highlighted + 1); break;
                case "\r":
                    _heard.Add((_file, Choices[_highlighted]));
                    if (!StaysUp) _file = null;
                    break;
                default: _heard.Add((_file, "keys nobody pressed")); break;
            }
            Draw();
        }
    }
}
