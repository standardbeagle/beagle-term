namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// A server that is about to stop, and what a service continues with after it. The model is
/// tests/Statewalk/models/checked/service-shutdown.kdl: a service is asked to leave while there is still time for it, is not
/// started again meanwhile, and runs again when the server goes on after all.
/// </summary>
internal sealed partial class AddonSupervisor
{
    /// <summary>What one asked to leave has before it is ended: more than the 10 s tman gives the program it runs.</summary>
    internal static readonly TimeSpan LeaveGrace = TimeSpan.FromSeconds(12);

    /// <summary>Its programs were asked to leave because the server is about to stop: none is started.</summary>
    private volatile bool _leaving;
    /// <summary>Counts the asks and what took them back: one that was taken back while it waited asks nobody.</summary>
    private int _leaveTurn;
    /// <summary>Processes asked to leave, each until its end is seen: that is no crash, also when it is seen after <see cref="Stay"/>.</summary>
    private readonly Dictionary<string, Task> _left = new(StringComparer.Ordinal);
    /// <summary>Guards the three above. Nothing is awaited under it.</summary>
    private readonly object _leaveLock = new();
    /// <summary>What the last words of the services may take: a start can hold the gate for longer than all of them have to leave.</summary>
    private static readonly TimeSpan NoteWait = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether this process is one that a stop asks to leave and that comes back after it. One whose rule is <c>never</c> has one
    /// run, and one that something else restarts is not this server's: a stop treats both as any other terminal.
    /// </summary>
    public bool ComesBack(string processId)
    {
        lock (_addons) return _addons.Values.Any(rt => rt.ProcessId == processId && ComesBack(rt.Entry));
    }

    private static bool ComesBack(AddonEntry entry) => !entry.Outside && entry.Restart != RestartRules.Never;

    /// <summary>
    /// The server is about to stop: every service that comes back is asked to leave, and the task ends when they have, those
    /// asked before included. The declarations stand, so the next server starts them, or this one after <see cref="Stay"/>.
    /// </summary>
    public Task LeaveAsync()
    {
        int turn;
        bool pending;
        lock (_leaveLock)
        {
            (turn, _leaving) = (++_leaveTurn, true);
            pending = _left.Count > 0;
        }
        // With nobody to ask the stop goes on at once. While the gate is taken, a start may be on its way.
        return pending || _gate.CurrentCount == 0
            || Leavers().Any(rt => rt.StartUnderWay || _host.Tagged(_kind.Tag(rt.Entry.Name)).Count > 0) ? LeaveAsync(turn) : Task.CompletedTask;
    }

    private async Task LeaveAsync(int turn)
    {
        await Task.Yield(); // the caller may hold a lock, and this writes to the disk
        var noted = await _gate.WaitAsync(NoteWait, _cts.Token).ConfigureAwait(false);
        try
        {
            if (noted && !TakenBack(turn))
            {
                foreach (var rt in Leavers()) NoteResume(rt, leaving: true);
                Save();
            }
            AskToLeave(turn);
        }
        finally { if (noted) _gate.Release(); }
        if (!noted)
        {
            // A start was under way, and may have come to a process since.
            await _gate.WaitAsync(_cts.Token).ConfigureAwait(false);
            try { AskToLeave(turn); }
            finally { _gate.Release(); }
        }
        Task[] all;
        lock (_leaveLock) all = [.. _left.Values];
        await Task.WhenAll(all).ConfigureAwait(false);
    }

    private bool TakenBack(int turn)
    {
        lock (_leaveLock) return turn != _leaveTurn;
    }

    private List<Runtime> Leavers()
    {
        lock (_addons) return _addons.Values.Where(rt => ComesBack(rt.Entry)).ToList();
    }

    private void AskToLeave(int turn)
    {
        var running = Leavers().SelectMany(rt => _host.Tagged(_kind.Tag(rt.Entry.Name))).Select(p => p.ProcessId).ToList();
        var asked = 0;
        lock (_leaveLock)
        {
            if (turn != _leaveTurn) return;
            foreach (var id in running.Where(id => !_left.ContainsKey(id)))
            {
                _left[id] = LeaveOneAsync(id);
                asked++;
            }
        }
        if (asked > 0) ServerLog.Log($"{_kind.Log}: the server is about to stop; {asked} asked to leave");
    }

    private async Task LeaveOneAsync(string processId)
    {
        await Task.Yield();
        try { await _host.LeaveAsync(processId, LeaveGrace).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"{_kind.Log}: asking {processId} to leave failed: {ex.GetType().Name}"); }
    }

    /// <summary>The server goes on after all: what left is started again, and an ask that still waits asks nobody.</summary>
    public void Stay()
    {
        lock (_leaveLock)
        {
            if (!_leaving) return;
            _leaveTurn++;
            _leaving = false;
        }
        _wake.Release();
    }

    /// <summary>Its end was seen. Whether it had been asked to leave.</summary>
    private bool HadToLeave(string processId)
    {
        lock (_leaveLock) return _left.Remove(processId);
    }

    /// <summary>The time one that was asked to leave still has.</summary>
    private Task LeavingOf(string processId)
    {
        lock (_leaveLock) return _left.GetValueOrDefault(processId) ?? Task.CompletedTask;
    }

    /// <summary>
    /// Keeps what the running program says it is continued with; it may take that back at any time. One that was itself continued
    /// is believed once it has run for a while, or when it is asked to leave: else a command that fails would be tried for ever.
    /// </summary>
    private void NoteResume(Runtime rt, bool leaving = false)
    {
        if (!_kind.HasRules || rt.State != AddonStates.Running || rt.ProcessId is not { } id) return;
        if (!_host.Tagged(_kind.Tag(rt.Entry.Name)).Any(p => p.ProcessId == id)) return; // it ended: its last word stands
        if (rt.Record.StartedFor is not { } ran
            || _host.ResumeOf(id) is not { Kind: ResumeKinds.Argv, Synthesized: false, IsValid: true } resume) { ForgetResume(rt); return; }
        if (!leaving && rt.Record.Continued && !(_time.GetUtcNow() - rt.StartedAt >= AddonRules.StableRun)) return;
        rt.Record.ResumeArgv = [.. resume.Argv];
        rt.Record.ResumeCwd = resume.Cwd;
        rt.Record.ResumeFor = ran;
    }

    private static void ForgetResume(Runtime rt) => rt.Record.ResumeArgv = null;

    /// <summary>
    /// The reported command as a start, once: a program that cannot be continued fails, and is then started as declared. Null when
    /// there is none for this configuration, or its program is not on this host. It is kept until a start was made.
    /// </summary>
    private (string Program, string[] Args, string? Cwd)? ResumeStart(Runtime rt)
    {
        if (rt.Record.ResumeArgv is not { Length: > 0 } argv) return null;
        if (rt.Record.ResumeFor != rt.Entry.Fingerprint || _host.Resolve(argv[0]) is not { } program)
        {
            ForgetResume(rt);
            return null;
        }
        ServerLog.Log($"{_kind.Log}: {rt.Entry.Name}: started with the command its program reported to be continued with");
        return (program, argv[1..], rt.Record.ResumeCwd);
    }
}
