using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Addons;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Tests.Addons;

/// <summary>What the supervisor asks of the daemon, in memory: its programs, their ends, and what the user was told.</summary>
internal sealed class FakeAddonHost(FakeTimeProvider time) : IAddonHost
{
    public readonly List<(string Name, string Command, string[] Args, string Tag, AddonBooking? Booking, string ProcessId)> Spawns = [];
    public readonly List<string?> Folders = [];
    public readonly List<string> Stopped = [];
    public readonly List<(string Name, string? Title, string Body)> Notices = [];
    public readonly List<(string Name, string? Title, string Body)> Leaks = [];
    public void LeakNotice(string name, string? title, string body) => Leaks.Add((name, title, body));
    public readonly List<string> ForgottenCuts = [];
    public readonly HashSet<string> Installed = ["ai-usage", "watcher"];
    private readonly Dictionary<string, (string Tag, DateTime StartedAt)> _live = [];
    private readonly Dictionary<string, TaskCompletionSource<AddonExit>> _exits = [];
    /// <summary>Exits whose word is held back, by process: null until the process ended.</summary>
    private readonly Dictionary<string, AddonExit?> _heldExits = [];
    private int _next;

    public bool Defer;
    /// <summary>The server drains for a plan: only what comes back by its rule is started.</summary>
    public bool Draining;
    /// <summary>Nobody can tell whether a start came to anything.</summary>
    public bool Unsure;
    public int Asked;
    /// <summary>A stop that waited its full time with the process still alive.</summary>
    public bool Linger;
    public bool Stopping { get; set; }
    public string MachineName => "this-box";
    public string Home => "/home/u";

    /// <summary>The tman of this host; null: none that restarts services.</summary>
    public FakeServiceRunner? Tman;
    public IServiceRunner? Runner => Tman;

    /// <summary>What the programs say of themselves, by process.</summary>
    public readonly Dictionary<string, ProgramStatusRecord> Words = [];
    public ProgramStatusRecord? WordOf(string processId) => Words.GetValueOrDefault(processId);
    public void ForgetWords(string processId, DateTimeOffset until)
    {
        if (Words.TryGetValue(processId, out var word) && word.UpdatedAt <= until.UtcDateTime) Words.Remove(processId);
    }
    public IReadOnlySet<string>? OutsideKept;
    public void KeepOutside(IReadOnlySet<string> tags) => OutsideKept = tags;

    /// <summary>What the programs report to be continued with, by process.</summary>
    public readonly Dictionary<string, ResumeCommand> Resumes = [];
    public ResumeCommand? ResumeOf(string processId) => Resumes.GetValueOrDefault(processId);

    public readonly List<(string ProcessId, TimeSpan Grace)> AskedToLeave = [];
    /// <summary>One asked to leave goes on until the test ends it.</summary>
    public bool LeavesLate;
    public async Task LeaveAsync(string processId, TimeSpan grace)
    {
        lock (AskedToLeave) AskedToLeave.Add((processId, grace));
        if (!LeavesLate) Exit(processId, null, null);
        await WaitForExitAsync(processId, CancellationToken.None);
    }

    public string Live(string tag)
    {
        var id = "p" + ++_next;
        lock (_live) _live[id] = (tag, time.GetUtcNow().UtcDateTime);
        lock (_exits) _exits[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return id;
    }

    public void Exit(string processId, int? code, string? tail)
    {
        lock (_live) _live.Remove(processId);
        var exit = new AddonExit(code, tail);
        TaskCompletionSource<AddonExit>? tcs;
        lock (_exits)
        {
            if (_heldExits.TryGetValue(processId, out var held))
            {
                _heldExits[processId] = held ?? exit;
                return;
            }
            _exits.TryGetValue(processId, out tcs);
        }
        tcs?.TrySetResult(exit);
    }

    /// <summary>The process may end, and nobody hears of it until <see cref="ReleaseExit"/>.</summary>
    public void HoldExit(string processId)
    {
        lock (_exits) _heldExits.Add(processId, null);
    }

    /// <summary>The word of an end held back arrives now, or with the end when that is still to come.</summary>
    public void ReleaseExit(string processId)
    {
        lock (_exits)
            if (_heldExits.Remove(processId, out var exit) && exit is not null) _exits[processId].TrySetResult(exit);
    }

    /// <summary>A second tag on a process.</summary>
    public (string ProcessId, string Tag)? AlsoTagged;

    public IReadOnlyList<AddonProcess> Tagged(string tag)
    {
        lock (_live)
            return _live.Where(kv => kv.Value.Tag == tag || AlsoTagged == (kv.Key, tag)).OrderBy(kv => kv.Value.StartedAt)
                .Select(kv => new AddonProcess(kv.Key, kv.Value.StartedAt)).ToList();
    }

    /// <summary>As the daemon's: a terminal an outside supervisor runs a service in is not among the supervisor's own.</summary>
    public IReadOnlyList<(string ProcessId, string Tag)> AllTagged()
    {
        lock (_live) return _live.Where(kv => !kv.Value.Tag.StartsWith("service-outside:", StringComparison.Ordinal))
                .Select(kv => (kv.Key, kv.Value.Tag)).ToList();
    }

    public string? Resolve(string command) => Installed.Contains(command) ? "/bin/" + command : null;
    public readonly Dictionary<string, (string? Text, string? Title, string? Tone)> Marks = [];
    public readonly List<string> Outside = [];
    public readonly HashSet<string> HeldSecrets = [];
    public IReadOnlyList<string> SpawnedSecrets = [];
    public IReadOnlyList<string> MissingSecrets(IReadOnlyList<string> names) => names.Where(n => !HeldSecrets.Contains(n)).ToList();
    public void Mark(string name, string? text, string? title, string? tone) => Marks[name] = (text, title, tone);
    public void AddedOutside(string name, string? commandLine) => Outside.Add(name);

    public Task<string> SpawnAsync(string name, string program, string[] args, string? cwd, string tag, AddonBooking? booking,
        IReadOnlyList<string> secrets, CancellationToken ct, bool once = false, bool comesBack = false)
    {
        if (Draining && !comesBack) throw new AddonStartDeferred("draining");
        Folders.Add(cwd);
        if (Slow is { } slow)
        {
            // As AddonStarts: the start goes on, and is the answer once it has one and its process runs, or it may run only once.
            if (slow.Length == 0) throw new AddonStartDeferred("no answer", underWay: true);
            Slow = null;
            if (once || Tagged(tag).Any(p => p.ProcessId == slow)) return Task.FromResult(slow);
        }
        if (SpawnGate is { } gate) return gate.Task.ContinueWith(_ => Spawn(name, program, args, tag, booking, secrets), TaskScheduler.Default);
        return Task.FromResult(Spawn(name, program, args, tag, booking, secrets));
    }

    /// <summary>A start nobody waited for: empty while it goes on, then the process it came to.</summary>
    public string? Slow;

    /// <summary>Holds a start open until it is set.</summary>
    public TaskCompletionSource? SpawnGate;

    private string Spawn(string name, string program, string[] args, string tag, AddonBooking? booking, IReadOnlyList<string> secrets)
    {
        if (Defer) throw new AddonStartDeferred("draining");
        Asked++;
        if (Unsure) throw new BeagleTerm.SessionServer.Shutdown.StartUnsureException("It may be running.");
        var id = Live(tag);
        SpawnedSecrets = secrets;
        Spawns.Add((name, program, args, tag, booking, id));
        if (booking?.Restart is not null) Tman?.Started(name, id);
        return id;
    }

    public bool IsRun(string processId) => Tman is { Here: true } && Spawns.Any(s => s.ProcessId == processId && s.Booking is not null);

    public Task<AddonExit> WaitForExitAsync(string processId, CancellationToken ct)
    {
        lock (_exits) return _exits[processId].Task.WaitAsync(ct);
    }

    public Task<bool> StopAsync(string processId)
    {
        lock (Stopped) Stopped.Add(processId);
        if (!Linger) Exit(processId, null, null);
        return Task.FromResult(!Linger);
    }

    public readonly List<string> Amended = [];
    public void Notice(string name, string? title, string body, bool amend = false)
    {
        if (amend && title is not null) Amended.Add(body);
        else Notices.Add((name, title, body));
    }
    public void ForgetCut(string processId) => ForgottenCuts.Add(processId);
}
