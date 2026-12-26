using System.Collections.Concurrent;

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
    /// <summary>Processes asked to leave: their end is no crash, also when it is seen after <see cref="Stay"/>.</summary>
    private readonly ConcurrentDictionary<string, byte> _left = new(StringComparer.Ordinal);

    /// <summary>
    /// The server is about to stop: every program of this list is asked to leave, and the task ends when they have. The
    /// declarations stand, so the next server starts them, or this one after <see cref="Stay"/>.
    /// </summary>
    public async Task LeaveAsync()
    {
        List<string> asked = [];
        await _gate.WaitAsync(_cts.Token).ConfigureAwait(false);
        try
        {
            _leaving = true;
            List<Runtime> all;
            lock (_addons) all = _addons.Values.ToList();
            foreach (var rt in all.Where(rt => !rt.Entry.Outside))
            {
                NoteResume(rt);
                asked.AddRange(_host.Tagged(_kind.Tag(rt.Entry.Name)).Select(p => p.ProcessId).Where(id => _left.TryAdd(id, 0)));
            }
            if (asked.Count > 0) Save();
        }
        finally { _gate.Release(); }
        if (asked.Count == 0) return;
        ServerLog.Log($"{_kind.Log}: the server is about to stop; {asked.Count} asked to leave");
        await Task.WhenAll(asked.Select(async id =>
        {
            try { await _host.LeaveAsync(id, LeaveGrace).ConfigureAwait(false); }
            catch (Exception ex) { ServerLog.Log($"{_kind.Log}: asking {id} to leave failed: {ex.GetType().Name}"); }
        })).ConfigureAwait(false);
    }

    /// <summary>The server goes on after all: what left is started again.</summary>
    public void Stay()
    {
        if (!_leaving) return;
        _leaving = false;
        _wake.Release();
    }

    /// <summary>Keeps what the running program says it is continued with; it may take that back at any time.</summary>
    private void NoteResume(Runtime rt)
    {
        if (!_kind.HasRules || rt.State != AddonStates.Running || rt.ProcessId is not { } id) return;
        if (!_host.Tagged(_kind.Tag(rt.Entry.Name)).Any(p => p.ProcessId == id)) return; // it ended: its last word stands
        if (_host.ResumeOf(id) is not { Kind: ResumeKinds.Argv, Synthesized: false, IsValid: true } resume) { ForgetResume(rt); return; }
        rt.Record.ResumeArgv = [.. resume.Argv];
        rt.Record.ResumeCwd = resume.Cwd;
        rt.Record.ResumeFor = rt.Entry.Fingerprint;
    }

    private static void ForgetResume(Runtime rt) => rt.Record.ResumeArgv = null;

    /// <summary>
    /// The reported command as a start, once: a program that cannot be continued fails, and is then started as declared. Null when
    /// there is none for this configuration, or its program is not on this host.
    /// </summary>
    private (string Program, string[] Args, string? Cwd)? TakeResume(Runtime rt)
    {
        var argv = rt.Record.ResumeArgv;
        ForgetResume(rt);
        if (argv is not { Length: > 0 } || rt.Record.ResumeFor != rt.Entry.Fingerprint || _host.Resolve(argv[0]) is not { } program) return null;
        ServerLog.Log($"{_kind.Log}: {rt.Entry.Name}: started with the command its program reported to be continued with");
        return (program, argv[1..], rt.Record.ResumeCwd);
    }
}
