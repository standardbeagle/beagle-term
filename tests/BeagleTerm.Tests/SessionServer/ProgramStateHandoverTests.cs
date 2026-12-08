using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A live upgrade hands a terminal's screen to the next daemon, and the screen carries the title. What the program
/// said about itself out of band — its OSC 7501 status records, status line, progress, user variables and badges —
/// is not on the screen, and was dropped: build2's agents came back from a deploy with their dock task lines gone
/// (seven records before, one or none after). These hold the manifest to carrying it.
/// </summary>
public class ProgramStateHandoverTests
{
    private sealed class IdlePty : IPtyConnection
    {
        public Stream ReaderStream { get; } = Stream.Null;
        public Stream WriterStream { get; } = Stream.Null;
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }

    private static ManagedProcess NewProcess() => new(
        new ProcessModel
        {
            Id = "p1", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        },
        new IdlePty(), onExited: null) { ProcessTable = () => [] };

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    /// <summary>Through the manifest's own JSON, as the wire carries it between two builds.</summary>
    private static HandedProgramState? OverTheWire(HandedProgramState? state) =>
        state is null ? null : JsonSerializer.Deserialize<HandedProgramState>(
            JsonSerializer.Serialize(state, HandoverManifest.Json), HandoverManifest.Json);

    [Fact]
    public void WhatTheProgramSaid_ComesBackOnTheAdopter()
    {
        var donor = NewProcess();
        donor.OnOscForTest("7501;state=working:app=claude-code:msg=" + B64("Rewind to the land step"));
        donor.OnOscForTest("7501;state=working:id=a1:title=" + B64("Fix R2 forms bugs"));
        donor.OnOscForTest("7501;state=done:id=b2:title=" + B64("Wait for the test run"));
        donor.OnOscForTest("1337;BeagleStatus=reviewing PR 122");
        donor.OnOscForTest("1337;SetUserVar=branch=" + B64("fix/labels"));
        donor.OnOscForTest("9;4;1;40");
        Assert.Null(donor.ApplyBadges(new ProcessBadges.Change([new ProcessBadge("pr", "#122", null)], [], false)));
        var before = donor.CurrentSurface();

        var adopter = NewProcess();
        adopter.RestoreProgramState(OverTheWire(donor.DescribeProgramState()));
        var after = adopter.CurrentSurface();

        Assert.Equal(before.ProgramStatus!.Select(v => v.Record), after.ProgramStatus!.Select(v => v.Record));
        Assert.Equal(new[] { null, "a1", "b2" }, after.ProgramStatus!.Select(v => v.Record.Id));
        Assert.Equal("claude-code", after.ProgramStatus![1].EffectiveApp);   // inherited from the root, as before
        Assert.Equal("reviewing PR 122", after.Status);
        Assert.Equal(("normal", 40), (after.ProgressState, after.Progress));
        Assert.Equal("fix/labels", after.UserVars!["branch"]);
        Assert.Equal(new ProcessBadge("pr", "#122", null), Assert.Single(after.Badges!));
    }

    [Fact]
    public void TheTitle_RidesTheScreen_AndRestoringWhatTheProgramSaidLeavesIt()
    {
        // Claude Code titles its terminal with what the session is about ("✳ beagle-term-private"): that is the
        // label a window shows for it, so an upgrade that lost it named the terminal "claude".
        var donor = NewProcess();
        donor.SeedScreen(B64("\u001b]0;\u2733 beagle-term-private\u0007> "));
        Assert.Equal("beagle-term-private", donor.CurrentSurface().Title);
        donor.OnOscForTest("7501;state=idle:msg=" + B64("waiting"));

        var adopter = NewProcess();
        adopter.SeedScreen(donor.Pump.SnapshotForHandover());
        adopter.RestoreProgramState(OverTheWire(donor.DescribeProgramState()));

        var after = adopter.CurrentSurface();
        Assert.Equal("beagle-term-private", after.Title);
        Assert.Equal("waiting", Assert.Single(after.ProgramStatus!).Record.Msg);
    }

    [Fact]
    public void AMutedAlias_StaysMuted_SoAnAliasAfterTheUpgradeCannotOverwriteARealRecord()
    {
        var donor = NewProcess();
        donor.OnOscForTest("7501;state=working:msg=" + B64("real report"));
        var adopter = NewProcess();
        adopter.RestoreProgramState(OverTheWire(donor.DescribeProgramState()));

        adopter.OnOscForTest("1337;BeagleState=idle");
        Assert.Equal("real report", Assert.Single(adopter.CurrentSurface().ProgramStatus!).Record.Msg);
    }

    [Fact]
    public void AProgramThatSaidNothing_HandsNothing() => Assert.Null(NewProcess().DescribeProgramState());

    [Fact]
    public void AnOlderDonor_WithNoProgramState_LeavesTheAdopterEmpty()
    {
        var adopter = NewProcess();
        adopter.RestoreProgramState(null);
        var s = adopter.CurrentSurface();
        Assert.Null(s.ProgramStatus);
        Assert.Null(s.Badges);
        Assert.Null(s.Status);
    }

    [Fact]
    public void TheDonorsLimitsAreNotTrusted_TheAdoptersAreApplied()
    {
        var adopter = NewProcess();
        adopter.RestoreProgramState(new HandedProgramState
        {
            Progress = 900,
            ProgressState = "normal",
            Badges = Enumerable.Range(0, 10).Select(i => new ProcessBadge($"k{i}", "v", null))
                .Append(new ProcessBadge("not a name!", "v", null)).ToList(),
            StatusRecords = Enumerable.Range(0, ProgramStatusSet.Capacity + 5)
                .Select(i => new ProgramStatusRecord($"r{i}", "working", null, null, null, null, null, DateTime.UtcNow, "osc7501"))
                .ToList(),
        });
        var s = adopter.CurrentSurface();
        Assert.Equal(100, s.Progress);
        Assert.Equal(ProcessBadges.MaxBadges, s.Badges!.Count);
        Assert.Equal(ProgramStatusSet.Capacity, s.ProgramStatus!.Count);
        // The newest are kept, as if applied in order.
        Assert.Contains(s.ProgramStatus!, v => v.Record.Id == $"r{ProgramStatusSet.Capacity + 4}");
        Assert.DoesNotContain(s.ProgramStatus!, v => v.Record.Id == "r0");
    }
}
