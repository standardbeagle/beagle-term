using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.SessionServer.PsRemote;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// A WinRM host as <see cref="PsRemoteDialer"/> sees one: a session it opens is a runspace of this process, and a session it
/// is asked for again is gone, unless <see cref="StillRuns"/> is set. What was asked, and how a dial ends, is the test's to read and set.
/// </summary>
internal sealed class FakeRemoteHost
{
    private readonly object _gate = new();
    private readonly List<Guid> _opened = [];
    private readonly List<Guid> _askedFor = [];
    private int _dials;

    /// <summary>What a dial fails with; null lets it through.</summary>
    public volatile PsRemoteException? Failure;

    /// <summary>What still runs in the session it is asked for, which it then has; null: that session is gone.</summary>
    public volatile System.Management.Automation.PowerShell? StillRuns;

    /// <summary>Called when something is run in the session that <see cref="StillRuns"/> is in.</summary>
    public volatile Action? Asked;

    /// <summary>Every dial waits for this first.</summary>
    public volatile Task Answers = Task.CompletedTask;

    /// <summary>A session that has just opened is handed over after this. Nothing cuts it short, as with the SDK's own connect.</summary>
    public volatile Task HandsOver = Task.CompletedTask;

    /// <summary>
    /// The folder its sessions are in, as a host has its own. A runspace opens in this process's current folder, and tests that run
    /// beside this one move that: a session found again was then in another folder than the one that was lost.
    /// </summary>
    private static readonly string s_folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    private static Runspace OpenRunspace()
    {
        var runspace = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault2());
        runspace.Open();
        runspace.SessionStateProxy.Path.SetLocation(s_folder);
        return runspace;
    }

    public Guid[] Opened { get { lock (_gate) return [.. _opened]; } }
    public Guid[] AskedFor { get { lock (_gate) return [.. _askedFor]; } }
    public int Dials => Volatile.Read(ref _dials);

    public PsRemoteDialer Dialer => new(
        async (_, _, ct) =>
        {
            await DialAsync(ct);
            var runspace = OpenRunspace();
            lock (_gate) _opened.Add(runspace.InstanceId);
            await HandsOver;
            return runspace;
        },
        async (_, _, id, ct) =>
        {
            lock (_gate) _askedFor.Add(id);
            await DialAsync(ct);
            if (StillRuns is { } running)
            {
                var kept = OpenRunspace();
                kept.AvailabilityChanged += (_, e) => { if (e.RunspaceAvailability == RunspaceAvailability.Busy) Asked?.Invoke(); };
                return (kept, running);
            }
            throw new PsRemoteException(PsRemoteFailure.SessionNotFound, "That session is no longer on the host");
        });

    private async Task DialAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _dials);
        await Answers.WaitAsync(ct);
        if (Failure is { } failure) throw failure;
    }

    /// <summary>The link goes: the runspace is unusable, and the channel hears of it as it does from the SDK.</summary>
    public static void Drop(PsRemoteChannel channel)
    {
        channel.Host.GetRunspace().Close();
        channel.ReportDropped(RunspaceState.Broken);
    }
}
