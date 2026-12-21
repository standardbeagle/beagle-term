using Xunit;
using BeagleTerm.Sessions;

namespace BeagleTerm.Tests.Sessions;

public class SessionManagerModelTests
{
    [Fact]
    public void HasRequiredProperties()
    {
        var sm = new SessionManagerModel
        {
            Id = "sm-1",
            ConnectionKind = ConnectionKind.Local,
            ConnectionUri = null,
            Cwd = "/home/user",
            ShellPath = "/bin/bash",
            State = SessionManagerState.Connected
        };

        Assert.Equal("sm-1", sm.Id);
        Assert.Equal(ConnectionKind.Local, sm.ConnectionKind);
        Assert.Null(sm.ConnectionUri);
        Assert.Equal("/home/user", sm.Cwd);
        Assert.Equal("/bin/bash", sm.ShellPath);
        Assert.Equal(SessionManagerState.Connected, sm.State);
        Assert.NotNull(sm.Env);
        Assert.Empty(sm.Env);
    }

    [Fact]
    public void Env_CanStoreVariables()
    {
        var sm = new SessionManagerModel
        {
            Id = "sm-2",
            ConnectionKind = ConnectionKind.Ssh,
            ConnectionUri = "ssh://user@host",
            Cwd = "/work",
            ShellPath = "/bin/zsh"
        };
        sm.Env["TERM"] = "xterm-256color";
        sm.Env["HOME"] = "/home/user";

        Assert.Equal(2, sm.Env.Count);
        Assert.Equal("xterm-256color", sm.Env["TERM"]);
    }

    [Fact]
    public void AllConnectionKinds()
    {
        Assert.Equal(0, (int)ConnectionKind.Local);
        Assert.Equal(1, (int)ConnectionKind.Ssh);
        Assert.Equal(2, (int)ConnectionKind.Wsl);
        Assert.Equal(3, (int)ConnectionKind.Docker);
    }

    [Fact]
    public void AllSessionManagerStates()
    {
        Assert.Equal(0, (int)SessionManagerState.Connected);
        Assert.Equal(1, (int)SessionManagerState.Reconnecting);
        Assert.Equal(2, (int)SessionManagerState.Disconnected);
        Assert.Equal(3, (int)SessionManagerState.Failed);
    }
}

public class ProcessModelTests
{
    [Fact]
    public void HasRequiredProperties()
    {
        var now = DateTime.UtcNow;
        var proc = new ProcessModel
        {
            Id = "p-1",
            SessionManagerId = "sm-1",
            Kind = ProcessKind.Pty,
            Command = "/bin/bash",
            Name = "bash",
            Cols = 80,
            Rows = 24,
            StartedAt = now
        };

        Assert.Equal("p-1", proc.Id);
        Assert.Equal("sm-1", proc.SessionManagerId);
        Assert.Equal(ProcessKind.Pty, proc.Kind);
        Assert.Equal("/bin/bash", proc.Command);
        Assert.Equal("bash", proc.Name);
        Assert.Equal(ProcessModelState.Running, proc.State);
        Assert.Null(proc.Pid);
        Assert.Null(proc.ExitCode);
        Assert.Equal(80, proc.Cols);
        Assert.Equal(24, proc.Rows);
        Assert.NotNull(proc.History);
        Assert.Empty(proc.History);
        Assert.Equal(now, proc.StartedAt);
        Assert.Null(proc.ExitedAt);
    }

    [Fact]
    public void AllProcessKinds()
    {
        Assert.Equal(0, (int)ProcessKind.Pty);
        Assert.Equal(1, (int)ProcessKind.Job);
        Assert.Equal(2, (int)ProcessKind.Console);
    }
}

public class HistoryEntryModelTests
{
    [Fact]
    public void HasRequiredProperties()
    {
        var ts = DateTime.UtcNow;
        var entry = new HistoryEntryModel
        {
            Id = "h-1",
            Seq = 42,
            Timestamp = ts,
            Kind = HistoryEntryKind.Output,
            Data = "hello world"
        };

        Assert.Equal("h-1", entry.Id);
        Assert.Equal(42, entry.Seq);
        Assert.Equal(ts, entry.Timestamp);
        Assert.Equal(HistoryEntryKind.Output, entry.Kind);
        Assert.Equal("hello world", entry.Data);
    }

    [Fact]
    public void AllHistoryEntryKinds()
    {
        Assert.Equal(0, (int)HistoryEntryKind.Output);
        Assert.Equal(1, (int)HistoryEntryKind.Object);
        Assert.Equal(2, (int)HistoryEntryKind.Error);
        Assert.Equal(3, (int)HistoryEntryKind.Snapshot);
        Assert.Equal(4, (int)HistoryEntryKind.System);
    }
}

public class ProcessModelStateTransitionTests
{
    [Theory]
    [InlineData(ProcessModelState.Running, ProcessModelState.Backgrounded)]
    [InlineData(ProcessModelState.Running, ProcessModelState.Exited)]
    [InlineData(ProcessModelState.Running, ProcessModelState.Detached)]
    [InlineData(ProcessModelState.Backgrounded, ProcessModelState.Running)]
    [InlineData(ProcessModelState.Backgrounded, ProcessModelState.Exited)]
    [InlineData(ProcessModelState.Backgrounded, ProcessModelState.Detached)]
    [InlineData(ProcessModelState.Detached, ProcessModelState.Running)]
    [InlineData(ProcessModelState.Detached, ProcessModelState.Exited)]
    public void ValidTransitions_Succeed(ProcessModelState from, ProcessModelState to)
    {
        Assert.True(ProcessModelStateTransitions.IsValid(from, to));
    }

    [Theory]
    [InlineData(ProcessModelState.Exited, ProcessModelState.Running)]
    [InlineData(ProcessModelState.Exited, ProcessModelState.Backgrounded)]
    [InlineData(ProcessModelState.Exited, ProcessModelState.Detached)]
    [InlineData(ProcessModelState.Exited, ProcessModelState.Exited)]
    [InlineData(ProcessModelState.Detached, ProcessModelState.Backgrounded)]
    public void InvalidTransitions_Rejected(ProcessModelState from, ProcessModelState to)
    {
        Assert.False(ProcessModelStateTransitions.IsValid(from, to));
    }

    [Theory]
    [InlineData(ProcessModelState.Running, ProcessModelState.Backgrounded)]
    [InlineData(ProcessModelState.Backgrounded, ProcessModelState.Running)]
    [InlineData(ProcessModelState.Detached, ProcessModelState.Running)]
    public void TryTransition_ValidTransition_UpdatesState(ProcessModelState from, ProcessModelState to)
    {
        var proc = new ProcessModel
        {
            Id = "p-1",
            SessionManagerId = "sm-1",
            Kind = ProcessKind.Pty,
            Command = "bash",
            Name = "bash",
            State = from,
            StartedAt = DateTime.UtcNow
        };

        Assert.True(ProcessModelStateTransitions.TryTransition(proc, to));
        Assert.Equal(to, proc.State);
    }

    [Theory]
    [InlineData(ProcessModelState.Exited, ProcessModelState.Running)]
    [InlineData(ProcessModelState.Detached, ProcessModelState.Backgrounded)]
    public void TryTransition_InvalidTransition_ReturnsFalse_StateUnchanged(ProcessModelState from, ProcessModelState to)
    {
        var proc = new ProcessModel
        {
            Id = "p-1",
            SessionManagerId = "sm-1",
            Kind = ProcessKind.Pty,
            Command = "bash",
            Name = "bash",
            State = from,
            StartedAt = DateTime.UtcNow
        };

        Assert.False(ProcessModelStateTransitions.TryTransition(proc, to));
        Assert.Equal(from, proc.State);
    }

    [Fact]
    public void Transition_ToExited_SetsExitedAt()
    {
        var proc = new ProcessModel
        {
            Id = "p-1",
            SessionManagerId = "sm-1",
            Kind = ProcessKind.Pty,
            Command = "bash",
            Name = "bash",
            State = ProcessModelState.Running,
            StartedAt = DateTime.UtcNow
        };

        var before = DateTime.UtcNow;
        Assert.True(ProcessModelStateTransitions.TryTransition(proc, ProcessModelState.Exited));
        Assert.NotNull(proc.ExitedAt);
        Assert.True(proc.ExitedAt >= before);
    }

    [Fact]
    public void SelfTransition_Rejected()
    {
        Assert.False(ProcessModelStateTransitions.IsValid(
            ProcessModelState.Running, ProcessModelState.Running));
        Assert.False(ProcessModelStateTransitions.IsValid(
            ProcessModelState.Backgrounded, ProcessModelState.Backgrounded));
        Assert.False(ProcessModelStateTransitions.IsValid(
            ProcessModelState.Detached, ProcessModelState.Detached));
    }
}
