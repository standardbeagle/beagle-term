using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>Which processes ending a terminal may end, on a made-up process table (<see cref="TerminalSession"/>).</summary>
public sealed class TerminalSessionTests
{
    private const int Shell = 100;

    private sealed class Table : ISessionTable
    {
        public Dictionary<int, SessionMember> All { get; } = [];
        public Dictionary<int, string?> Markers { get; } = [];
        public Dictionary<int, string> Programs { get; } = [];
        public HashSet<int> Nohup { get; } = [];
        public List<(int Pid, int Signal)> Sent { get; } = [];
        public int ForegroundGroup = Shell;
        public int? Job;

        public void Add(int pid, int parent, int group, ulong start = 10, string? marker = "t1", int session = Shell)
        {
            All[pid] = new SessionMember(pid, start, 'S', parent, group, session, ForegroundGroup);
            Markers[pid] = marker;
        }

        public SessionMember? Read(int pid) => All.TryGetValue(pid, out var m) ? m with { Foreground = ForegroundGroup } : null;
        public IReadOnlyList<SessionMember> Members(int session) => [.. All.Keys.Select(p => Read(p)!.Value).Where(m => m.Session == session)];
        public bool? IgnoresHangup(int pid) => Nohup.Contains(pid);
        public string? Marker(int pid) => Markers.GetValueOrDefault(pid);
        public string? Program(int pid) => Programs.GetValueOrDefault(pid, $"program {pid}");

        public int? JobOf(int pid) => pid == Shell ? Job : null;

        public bool Signal(SessionMember member, int signal)
        {
            if (!All.TryGetValue(member.Pid, out var now) || now.StartTicks != member.StartTicks) return false;
            Sent.Add((member.Pid, signal));
            if (signal == TerminalSession.SigStop) All[member.Pid] = now with { State = 'T' };
            if (signal == TerminalSession.SigCont) All[member.Pid] = now with { State = 'S' };
            // A copy of the shell only notes the hangup, and forgets it as its own program starts.
            if (signal == TerminalSession.SigHup && Programs.Remove(member.Pid)) return true;
            if (signal == TerminalSession.SigKill || (signal == TerminalSession.SigHup && !Nohup.Contains(member.Pid))) All.Remove(member.Pid);
            return true;
        }

        public int[] Ended => [.. Sent.Where(s => s.Signal is TerminalSession.SigHup or TerminalSession.SigKill).Select(s => s.Pid).Distinct().Order()];
    }

    private static (Table Table, TerminalSession Session) Closing(Action<Table>? before = null)
    {
        var table = new Table();
        table.Add(Shell, 1, Shell);
        before?.Invoke(table);
        var session = TerminalSession.Of(table, Shell, _ => true)!;
        session.Freeze();
        session.Thaw();
        return (table, session);
    }

    [Fact]
    public void WhatTheDyingShellStarted_IsEnded()
    {
        var (table, session) = Closing();
        table.All.Remove(Shell);
        table.Add(201, 1, 201, start: 50);
        table.Add(202, 201, 201, start: 51);

        session.HangUpLateChildren();

        Assert.Equal([201, 202], table.Ended);
    }

    [Fact]
    public void WhatTheShellWasStarting_IsHungUpAgain_OnceItIsItsOwnProgram()
    {
        var (table, session) = Closing(t =>
        {
            t.ForegroundGroup = 201;
            t.Add(201, Shell, 201);
            t.Programs[Shell] = t.Programs[201] = "bash -i";
        });
        table.All.Remove(Shell);

        session.HangUpLateChildren();

        Assert.Equal(2, table.Sent.Count(s => s == (201, TerminalSession.SigHup)));
        Assert.DoesNotContain(201, table.All.Keys);
    }

    [Fact]
    public void ABackgroundSubshellThatWasThere_IsLeft()
    {
        var (table, session) = Closing(t =>
        {
            t.Add(201, Shell, 201); // ( … ) & disown: a copy of the shell for good, and not in the foreground
            t.Programs[Shell] = t.Programs[201] = "bash -i";
        });
        table.All.Remove(Shell);

        session.HangUpLateChildren();

        Assert.Empty(table.Ended);
    }

    [Fact]
    public void ABackgroundJobThatWasThere_IsLeft_AndSoIsWhatItStarts()
    {
        var (table, session) = Closing(t => t.Add(150, Shell, 150));
        table.All.Remove(Shell);
        table.Add(201, 150, 201, start: 50);  // its child, in a group of its own
        table.Add(202, 1, 150, start: 50);    // its orphaned grandchild, in its group
        table.Add(203, 201, 203, start: 51);  // and one further down

        session.HangUpLateChildren();

        Assert.Empty(table.Ended);
    }

    [Fact]
    public void ANohupJob_IsLeft_EvenWhenItStartedLate()
    {
        var (table, session) = Closing();
        table.All.Remove(Shell);
        table.Nohup.Add(201);
        table.Add(201, 1, 201, start: 50);

        session.HangUpLateChildren();

        Assert.Empty(table.Ended);
    }

    [Theory]
    [InlineData("another-terminal")]
    [InlineData(null)]
    public void OnceTheShellIsGone_AReusedSessionNumber_IsNotThisTerminal(string? marker)
    {
        var (table, session) = Closing();
        table.All.Remove(Shell);
        table.Add(Shell, 1, Shell, start: 50, marker: marker);
        table.Add(201, Shell, 201, start: 51, marker: marker);

        session.HangUpLateChildren();

        Assert.Empty(table.Ended);
    }

    [Fact]
    public void AReusedShellPid_IsNeitherHungUpNorKilled()
    {
        var (table, session) = Closing();
        table.Sent.Clear();
        table.ForegroundGroup = 201;
        table.Add(Shell, 1, Shell, start: 50);
        table.Add(201, Shell, 201, start: 51);

        session.HangUp();
        session.HangUpForeground();
        Assert.False(session.KillHard());

        Assert.Empty(table.Sent);
    }

    [Fact]
    public void AKilledShell_TakesItsForegroundJobWithIt_AndNoBackgroundJobOrOtherSession()
    {
        var (table, session) = Closing(t =>
        {
            t.ForegroundGroup = 160;
            t.Add(150, Shell, 150);                  // background: disowned or not, nobody can tell
            t.Add(160, Shell, 160);
            t.Add(161, 160, 160);
            t.Add(170, Shell, 170, session: 170);    // setsid
        });

        Assert.True(session.KillHard());

        Assert.Equal([Shell, 160, 161], table.Ended);
    }

    [Fact]
    public void UnderAJobControlParent_TheShellAndItsProgramAreHungUpWhileStopped_AndTheParentIsNot()
    {
        var table = new Table { Job = 110, ForegroundGroup = 160 };
        table.Add(Shell, 1, Shell);
        table.Add(110, Shell, 110);  // the user's shell
        table.Add(120, 110, 120);    // a shell in it
        table.Add(150, 110, 150);    // a background job
        table.Add(160, 120, 160);    // the foreground program and its child
        table.Add(161, 160, 160);
        var session = TerminalSession.Of(table, Shell, _ => true)!;

        session.Freeze();
        var stopped = table.Sent.Where(s => s.Signal == TerminalSession.SigStop).Select(s => s.Pid).ToList();
        session.HangUp();
        session.Thaw();

        Assert.True(session.UnderJobParent);
        Assert.Equal([Shell, 110, 120, 160, 161], stopped); // parents first
        Assert.Equal([110, 120, 160, 161], table.Ended);
        Assert.DoesNotContain(table.Sent, s => s.Pid == 150);
        Assert.Equal((Shell, TerminalSession.SigCont), table.Sent[^1]);
        Assert.True(session.OwnProgramEnded);
    }

    [Theory]
    [InlineData(false, new[] { Shell, 110 })]
    [InlineData(true, new[] { Shell, 110, 160 })] // the shell's own `trap '' HUP`, inherited
    public void AKilledShell_LeavesANohupInTheForeground_UnlessItOnlyInheritedThat(bool shellIgnoresToo, int[] ended)
    {
        var (table, session) = Closing(t =>
        {
            (t.Job, t.ForegroundGroup) = (110, 160);
            t.Add(110, Shell, 110);
            t.Add(160, 110, 160);
            t.Nohup.Add(160);
            if (shellIgnoresToo) t.Nohup.Add(110);
        });

        Assert.True(session.KillHard());

        Assert.Equal(ended, table.Ended);
    }

    [Fact]
    public void AChildThatLeadsNoSession_OrIsNotOurs_HasNoTerminalSession()
    {
        var table = new Table();
        table.Add(Shell, 1, Shell);
        table.Add(300, 1, 300, session: Shell);

        Assert.Null(TerminalSession.Of(table, Shell, _ => false));
        Assert.Null(TerminalSession.Of(table, 300, _ => true));
        Assert.Null(TerminalSession.Of(table, 999, _ => true));
    }

    [Fact]
    public void Stat_IsReadPastAParenthesisedName()
    {
        var m = ProcSessionTable.Parse(42, "42 (we (ird) name) S 7 42 40 34816 41 4194560 1 2 3 4 5 6 7 8 20 0 1 0 987654 1 1");
        Assert.Equal(new SessionMember(42, 987654, 'S', 7, 42, 40, 41), m);
        Assert.Null(ProcSessionTable.Parse(1, "no parens"));
        Assert.Null(ProcSessionTable.Parse(1, "1 (x) S 0"));
    }
}
