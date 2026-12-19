using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Where a terminal is, by source rank and foreground generation (<see cref="PlaceObserver"/>): the running program's
/// own place over the shell's last report, never the local <c>ssh</c> process's directory behind ssh, and a short hold
/// so a build that cd's through folders does not strobe.
/// </summary>
public sealed class PlaceObserverTests
{
    private const int Shell = 100;
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private static PlaceFacts AtPrompt(string? report = null, long seq = 0, string? own = "/home/u") =>
        new(Shell, Shell, false, null, report, report is null ? null : new OscSignals.CwdReport(report, ""), seq, T0, null, null, false, own);

    private static PlaceFacts Running(int front, string? frontCwd, string? report = null, long seq = 0, bool transparent = false,
        OscSignals.CwdReport? raw = null, string? agentCwd = null, DateTime? agentAt = null) =>
        new(Shell, front, transparent, frontCwd, report, raw ?? (report is null ? null : new OscSignals.CwdReport(report, "")), seq, T0,
            agentCwd, agentAt, agentCwd is not null, "/home/u");

    [Fact]
    public void AtThePrompt_TheShellsReport_ThenItsOwnDirectory()
    {
        var o = new PlaceObserver();
        Assert.Equal(("/home/u", CwdSources.Process), Pair(o.Observe(AtPrompt(), T0)));
        // The user typed cd: the shell's own report is shown at once, no hold.
        Assert.Equal(("/w/client-site", CwdSources.Osc7), Pair(o.Observe(AtPrompt("/w/client-site", 1), T0.AddMilliseconds(100))));
    }

    [Fact]
    public void AShellAtItsPromptThatMovesItself_IsShownAtOnce()
    {
        var o = new PlaceObserver();
        o.Observe(AtPrompt(own: "/w/scratch"), T0);
        Assert.Equal("/w/repo", o.Observe(AtPrompt(own: "/w/repo"), T0.AddMilliseconds(10))!.Cwd);
    }

    [Fact]
    public void AProgramInFront_IsPlacedByItsOwnDirectory_NotTheShellsLastReport()
    {
        // The reported bug: a shell in client-site ran `cd ../beagle-term && claude`.
        var o = new PlaceObserver();
        o.Observe(AtPrompt("/w/client-site", 1), T0);
        var shown = o.Observe(Running(200, "/w/beagle-term", report: "/w/client-site", seq: 1), T0.AddSeconds(1));
        Assert.Equal(("/w/beagle-term", CwdSources.Foreground), Pair(shown));
    }

    [Fact]
    public void BehindSsh_TheLocalReportIsVoid_AndThePlaceIsUnknownUntilTheFarSideReports()
    {
        var o = new PlaceObserver();
        o.Observe(AtPrompt("/w/client-site", 1), T0);
        var entered = o.Observe(Running(300, "/w/client-site", report: "/w/client-site", seq: 1, transparent: true), T0.AddSeconds(1));
        Assert.Null(entered!.Cwd);
        Assert.Equal(CwdSources.Pending, entered.Source);
        var later = o.Observe(Running(300, null, seq: 1, transparent: true, raw: new("/w/client-site", "")), T0.AddSeconds(5));
        Assert.Equal(CwdSources.Unknown, later!.Source);
        Assert.Null(later.Cwd);
        // The remote shell's prompt reports; its host is kept.
        var remote = o.Observe(Running(300, null, seq: 2, transparent: true, raw: new("/srv/kw", "devbox")), T0.AddSeconds(6));
        Assert.Equal(("/srv/kw", CwdSources.Remote), Pair(remote));
        Assert.Equal("devbox", remote!.Host);
    }

    [Fact]
    public void TheAgentsReport_WinsOnlyWhenItCameAfterTheForegroundDirectoryLastChanged()
    {
        var o = new PlaceObserver();
        o.Observe(AtPrompt(), T0);
        o.Observe(Running(200, "/w/a"), T0.AddSeconds(1));
        // Polling an unchanged directory does not override the agent's newer report.
        var agent = o.Observe(Running(200, "/w/a", agentCwd: "/w/b", agentAt: T0.AddSeconds(3)), T0.AddSeconds(4));
        Assert.Equal(("/w/a", CwdSources.Foreground), Pair(agent)); // held: a new place waits 1.5 s
        agent = o.Observe(Running(200, "/w/a", agentCwd: "/w/b", agentAt: T0.AddSeconds(3)), T0.AddSeconds(6));
        Assert.Equal(("/w/b", CwdSources.Agent), Pair(agent));
        // The foreground directory changes after the agent's report: the poll wins again.
        var moved = o.Observe(Running(200, "/w/c", agentCwd: "/w/b", agentAt: T0.AddSeconds(3)), T0.AddSeconds(8));
        moved = o.Observe(Running(200, "/w/c", agentCwd: "/w/b", agentAt: T0.AddSeconds(3)), T0.AddSeconds(10));
        Assert.Equal(("/w/c", CwdSources.Foreground), Pair(moved));
    }

    [Fact]
    public void ANewPlace_HoldsBeforeItIsShown_ButANewForegroundIsShownAtOnce()
    {
        var o = new PlaceObserver();
        o.Observe(AtPrompt(), T0);
        Assert.Equal("/w/a", o.Observe(Running(200, "/w/a"), T0.AddSeconds(1))!.Cwd); // generation change: at once
        Assert.Equal("/w/a", o.Observe(Running(200, "/w/b"), T0.AddSeconds(2))!.Cwd); // held
        Assert.True(o.Unsettled);
        Assert.Equal("/w/a", o.Observe(Running(200, "/w/c"), T0.AddSeconds(3))!.Cwd); // a third folder restarts the hold
        Assert.Equal("/w/c", o.Observe(Running(200, "/w/c"), T0.AddSeconds(5))!.Cwd);
        Assert.False(o.Unsettled);
    }

    [Fact]
    public void AForegroundThatCannotBeRead_LeavesTheShellsReportValid()
    {
        // Windows: `npm run dev` from pwsh, a child whose directory cannot be read.
        var o = new PlaceObserver();
        o.Observe(AtPrompt("C:\\work\\site", 1), T0);
        Assert.Equal(("C:\\work\\site", CwdSources.Osc7), Pair(o.Observe(Running(200, null, report: "C:\\work\\site", seq: 1), T0.AddSeconds(1))));
    }

    [Theory]
    [InlineData("ssh", new string[0], true)]
    [InlineData("ssh.exe", new string[0], true)]
    [InlineData("tmux", new[] { "tmux", "attach" }, true)]
    [InlineData("docker", new[] { "docker", "exec", "-it", "box", "bash" }, true)]
    [InlineData("docker", new[] { "docker", "build", "." }, false)]
    [InlineData("sudo", new[] { "sudo", "-i" }, true)]
    [InlineData("sudo", new[] { "sudo", "make" }, false)]
    [InlineData("claude", new string[0], false)]
    public void TransparentPrograms_AreThoseThatCarryAShellFromElsewhere(string name, string[] args, bool expected) =>
        Assert.Equal(expected, TransparentPrograms.Is(name, args));

    private static (string?, string?) Pair(CwdObservation? o) => (o?.Cwd, o?.Source);
}
