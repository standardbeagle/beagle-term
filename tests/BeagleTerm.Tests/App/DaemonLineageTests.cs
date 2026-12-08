using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A live upgrade gives the host a new daemon <c>InstanceId</c> while every terminal keeps running in it, and the
/// GUI read every new id as "the daemon that owned these is gone": the first manager to reconnect retired every
/// other manager on the host (<c>sm:retired</c> → each pane tombstoned "lost · daemon restarted", its stream never
/// reattached), and the reconnect raised the "Session daemon restarted" warning. The daemon now reports its
/// lineage (<c>predecessorInstanceIds</c>), and an id in it is the same terminals under a new process.
/// </summary>
public sealed class DaemonLineageTests
{
    private static string Id() => Guid.NewGuid().ToString("N");

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonRpcResponse Ok(string json) => new(1L, Json(json), null);

    private static LocalTransportConfig Local => new();

    // ── DaemonLineage ──────────────────────────────────────────────────────────

    [Fact]
    public void ASuccessorDescendsFromItsDonor_NeverTheOtherWayRound()
    {
        var lineage = new DaemonLineage();
        string a = Id(), b = Id();
        lineage.Note(b, [a]);

        Assert.True(lineage.Descends(b, a));
        Assert.False(lineage.Descends(a, b));
        Assert.False(lineage.Descends(b, b));
        Assert.False(lineage.Descends(b, Id()));
    }

    /// <summary>The window was away across two upgrades: C names only B, and B named A when it was seen.</summary>
    [Fact]
    public void AChainIsFollowed_ThroughWhatEachDaemonReported()
    {
        var lineage = new DaemonLineage();
        string a = Id(), b = Id(), c = Id();
        lineage.Note(b, [a]);
        lineage.Note(c, [b]);

        Assert.True(lineage.Descends(c, a));
    }

    /// <summary>And when B was never seen, C's own list (newest first, the daemon carries it on) names A.</summary>
    [Fact]
    public void AChainIsKnownFromTheNewestDaemonAlone()
    {
        var lineage = new DaemonLineage();
        string a = Id(), b = Id(), c = Id();
        lineage.NoteFrom(Json($$"""{ "instanceId": "{{c}}", "predecessorInstanceIds": ["{{b}}", "{{a}}"] }"""));

        Assert.True(lineage.Descends(c, b));
        Assert.True(lineage.Descends(c, a));
    }

    [Fact]
    public void NoteFrom_ReadsAListsDaemonId_AndAnOlderSuccessorsSinglePredecessor()
    {
        var lineage = new DaemonLineage();
        string a = Id(), b = Id(), c = Id(), d = Id();
        lineage.NoteFrom(Json($$"""{ "daemonInstanceId": "{{b}}", "predecessorInstanceIds": ["{{a}}"], "processes": [] }"""));
        lineage.NoteFrom(Json($$"""{ "instanceId": "{{d}}", "predecessorInstanceId": "{{c}}" }"""));

        Assert.True(lineage.Descends(b, a));
        Assert.True(lineage.Descends(d, c));
    }

    [Fact]
    public void ADaemonThatWasStarted_HasNoLineage()
    {
        var lineage = new DaemonLineage();
        string a = Id(), b = Id();
        lineage.NoteFrom(Json($$"""{ "instanceId": "{{b}}", "predecessorInstanceIds": [] }"""));
        lineage.NoteFrom(Json($$"""{ "instanceId": "{{b}}", "predecessorInstanceId": null }"""));

        Assert.False(lineage.Descends(b, a));
    }

    [Fact]
    public void TheTableIsBounded_AndAForgottenPredecessorReadsAsARestart()
    {
        var lineage = new DaemonLineage();
        string first = Id(), firstDonor = Id();
        lineage.Note(first, [firstDonor]);
        for (var i = 0; i < DaemonLineage.MaxDaemons; i++) lineage.Note(Id(), [Id()]);

        Assert.False(lineage.Descends(first, firstDonor));
    }

    [Fact]
    public void ChangeSince_SaysSameUpgradedRestartedOrUnknown()
    {
        var lineage = new DaemonLineage();
        string a = Id(), b = Id(), other = Id();
        lineage.Note(b, [a]);

        Assert.Equal(DaemonChange.Same, SessionReconciler.ChangeSince(a, a, lineage));
        Assert.Equal(DaemonChange.Upgraded, SessionReconciler.ChangeSince(a, b, lineage));
        Assert.Equal(DaemonChange.Restarted, SessionReconciler.ChangeSince(a, other, lineage));
        Assert.Equal(DaemonChange.Restarted, SessionReconciler.ChangeSince(a, b, lineage: null));
        Assert.Equal(DaemonChange.Unknown, SessionReconciler.ChangeSince(null, b, lineage));
        Assert.Equal(DaemonChange.Unknown, SessionReconciler.ChangeSince(a, "", lineage));
    }

    // ── The verdict under a successor ──────────────────────────────────────────

    /// <summary>
    /// The successor lists every terminal it was handed, so those are alive; one it does NOT list was not handed
    /// (a /claude pipes process, an agent) and was cut off as by a restart. It must stay a restart casualty, whose
    /// record is kept and which the daemon's ledger restarts — reading the lineage as "the same daemon" would say
    /// <c>exited</c> and forget it.
    /// </summary>
    [Fact]
    public void ForRecords_UnderASuccessor_ListedIsAlive_UnlistedStaysACasualty()
    {
        string a = Id(), b = Id();
        DaemonLineage.Shared.Note(b, [a]);

        var verdicts = SessionReconciler.ForRecords(
            [new RecordedSession("moved", a), new RecordedSession("not-moved", a)],
            new Dictionary<string, ListedState> { ["moved"] = new(Running: true, ExitCode: null) },
            b);

        Assert.IsType<ReconcileVerdict.Alive>(verdicts["moved"]);
        Assert.Equal(b, Assert.IsType<ReconcileVerdict.DaemonRestarted>(verdicts["not-moved"]).DaemonInstanceId);
    }

    [Fact]
    public void FromProcessList_LearnsTheLineageTheListCarries()
    {
        string a = Id(), b = Id();
        var result = Json($$"""
            { "processes": [ { "id": "p1", "state": "running" } ],
              "daemonInstanceId": "{{b}}", "predecessorInstanceIds": ["{{a}}"] }
            """);

        var verdicts = SessionReconciler.FromProcessList(result, [new RecordedSession("p1", a)], null);

        Assert.IsType<ReconcileVerdict.Alive>(verdicts["p1"]);
        Assert.True(DaemonLineage.Shared.Descends(b, a));
    }

    // ── Supersession: what the first reconnect after an upgrade retires ────────

    /// <summary>
    /// The bug as it was seen: two panes on the local daemon, each its own manager. After the upgrade the first to
    /// reconnect registered under the successor's id and the other, still stamped with the donor's, was retired
    /// as "gone with its daemon" — its terminals tombstoned while they ran on.
    /// </summary>
    [Fact]
    public void Supersession_AManagerOfTheDonor_IsNotRetiredByTheSuccessor_OnlyAskedAbout()
    {
        var lineage = new DaemonLineage();
        string donor = Id(), successor = Id();
        lineage.Note(successor, [donor]);
        var registry = new SessionTransportRegistry { Lineage = lineage };
        registry.Register("sm-counter", Local, "counter-tile", donor);
        registry.Register("sm-shell", Local, "shell-tab", donor);

        registry.Register("sm-shell", Local, "shell-tab", successor);
        var (retired, suspects) = registry.Supersession("sm-shell");

        Assert.Empty(retired);
        Assert.Equal(["sm-counter"], suspects);
    }

    [Fact]
    public void Supersession_ADaemonThatIsNotTheSuccessor_StillRetires()
    {
        var lineage = new DaemonLineage();
        string donor = Id(), successor = Id(), restarted = Id();
        lineage.Note(successor, [donor]);
        var registry = new SessionTransportRegistry { Lineage = lineage };
        registry.Register("sm-counter", Local, "counter-tile", donor);
        registry.Register("sm-shell", Local, "shell-tab", restarted);

        var (retired, _) = registry.Supersession("sm-shell");

        Assert.Equal(["sm-counter"], retired);
    }

    /// <summary>
    /// The probe the suspect gets: the successor holds the manager (rebuilt under its old id), so it is kept and
    /// re-stamped with the successor — after which it is simply a manager of the current daemon.
    /// </summary>
    [Fact]
    public async Task ASuspectTheSuccessorHolds_IsKept_AndRestamped()
    {
        var lineage = new DaemonLineage();
        string donor = Id(), successor = Id(), restarted = Id();
        lineage.Note(successor, [donor]);
        var registry = new SessionTransportRegistry { Lineage = lineage };
        registry.Register("sm-counter", Local, "counter-tile", donor);
        registry.Register("sm-shell", Local, "shell-tab", successor);
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok($$"""{ "known": true, "daemonInstanceId": "{{successor}}", "alive": [], "exited": [] }"""));

        Assert.False(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-counter").WaitAsync(TestTimeouts.Hang));

        Assert.True(registry.TryGet("sm-counter", out _));
        // Re-stamped: a manager of the successor, not of the donor. Against the successor it is now neither
        // retired nor a suspect (another key); against a daemon that is NOT the successor's descendant it retires.
        var (retired, suspects) = registry.Supersession("sm-shell");
        Assert.Empty(retired);
        Assert.Empty(suspects);
        registry.Register("sm-later", Local, "later", restarted);
        Assert.Contains("sm-counter", registry.Supersession("sm-later").Retired);
    }

    /// <summary>A manager that owned no terminal (a PowerShell tab's runspace) did not move: the successor says so, and it goes.</summary>
    [Fact]
    public async Task ASuspectTheSuccessorDoesNotHold_IsRetired()
    {
        var lineage = new DaemonLineage();
        string donor = Id(), successor = Id();
        lineage.Note(successor, [donor]);
        var registry = new SessionTransportRegistry { Lineage = lineage };
        registry.Register("sm-runspace", Local, "ps-tab", donor);
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok($$"""{ "known": false, "daemonInstanceId": "{{successor}}" }"""));
        bridge.ResponseQueue.Enqueue(Ok($$"""{ "processes": [], "daemonInstanceId": "{{successor}}" }"""));

        Assert.True(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-runspace").WaitAsync(TestTimeouts.Hang));
        Assert.False(registry.TryGet("sm-runspace", out _));
    }

    /// <summary>
    /// A manager the successor does not hold but whose terminals it runs — handed over without their manager
    /// (an older donor, or a second upgrade before the first one's rebuild) — is kept: retiring it refused every
    /// keystroke into live terminals. Re-stamped with the successor, as a held one is.
    /// </summary>
    [Fact]
    public async Task ASuspectTheSuccessorDoesNotHold_ButRunsTerminalsUnder_IsKept()
    {
        var lineage = new DaemonLineage();
        string donor = Id(), successor = Id();
        lineage.Note(successor, [donor]);
        var registry = new SessionTransportRegistry { Lineage = lineage };
        registry.Register("sm-orphan", Local, "ws-tab", donor);
        registry.Register("sm-shell", Local, "shell-tab", successor);
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok($$"""{ "known": false, "daemonInstanceId": "{{successor}}" }"""));
        bridge.ResponseQueue.Enqueue(Ok($$"""
            { "processes": [
                { "processId": "p-claude", "sessionManagerId": "sm-orphan" },
                { "processId": "p-other", "sessionManagerId": "sm-shell" } ],
              "daemonInstanceId": "{{successor}}" }
            """));

        Assert.False(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-orphan").WaitAsync(TestTimeouts.Hang));

        Assert.True(registry.TryGet("sm-orphan", out _));
        Assert.Equal(["sm.reconcile", "process.listActivity"], bridge.SentRequests.Select(r => r.Method));
        Assert.Empty(registry.Supersession("sm-shell").Suspects);
    }
}
