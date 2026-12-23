using System.Collections.Concurrent;
using System.Reflection;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Reaping of exited PTY processes from a session manager.
///
/// <c>SessionManagerInstance._processes</c> had no removal path at all — only a wholesale
/// <c>Clear()</c> when the whole session manager is disposed. Under the tmux model a session
/// manager lives as long as the daemon (days), so every PTY process ever spawned stayed in the
/// dictionary after exiting, and its <see cref="IPtyConnection"/> was never disposed: the PTY
/// master fd leaked for the daemon's lifetime. Enough spawn/exit cycles exhaust the process fd
/// limit. <c>Reconcile()</c> also re-reported the ever-growing exited list on every reconnect.
///
/// Exited processes are retained for a TTL rather than reaped instantly, so a GUI that was
/// disconnected when the process exited still learns the exit code when it reattaches — the same
/// contract the abandoned-session-manager sweep keeps.
/// </summary>
public class ExitedProcessReapTests
{
    [Fact]
    public void Reap_RemovesAndDisposesProcessesExitedBeforeCutoff()
    {
        var processes = new ConcurrentDictionary<string, ManagedProcess>();
        var (longGonePty, longGone) = AddProcess(processes, "long-gone");
        var (recentPty, _) = AddProcess(processes, "recent");
        var (runningPty, _) = AddProcess(processes, "running");

        MarkExited(longGone, DateTime.UtcNow - TimeSpan.FromMinutes(30));
        MarkExited(processes["recent"], DateTime.UtcNow);
        // "running" stays in its default Running state.

        var reaped = SessionManagerInstance.ReapExitedProcesses(
            processes, cutoff: DateTime.UtcNow - TimeSpan.FromMinutes(5));

        Assert.Equal(1, reaped);
        Assert.False(processes.ContainsKey("long-gone"));
        Assert.True(processes.ContainsKey("recent"));
        Assert.True(processes.ContainsKey("running"));

        // The reap must release the OS resource, not merely drop the reference.
        Assert.True(longGonePty.Disposed);
        Assert.False(recentPty.Disposed);
        Assert.False(runningPty.Disposed);
    }

    [Fact]
    public void Reap_LeavesRunningProcessesAlone_EvenWhenAllAreOld()
    {
        var processes = new ConcurrentDictionary<string, ManagedProcess>();
        AddProcess(processes, "p1");
        AddProcess(processes, "p2");

        var reaped = SessionManagerInstance.ReapExitedProcesses(
            processes, cutoff: DateTime.UtcNow + TimeSpan.FromDays(1));

        Assert.Equal(0, reaped);
        Assert.Equal(2, processes.Count);
    }

    /// <summary>
    /// Detached and Backgrounded are alive: not <c>IsRunning</c>, but nothing the sweep may touch.
    /// A detached-but-running process (an htop in a closed tab) is what detach exists to keep —
    /// "ownership is not lifetime" — however old the cutoff.
    /// </summary>
    [Theory]
    [InlineData(ProcessModelState.Detached)]
    [InlineData(ProcessModelState.Backgrounded)]
    public void Reap_NeverTakesADetachedOrBackgroundedProcess(ProcessModelState state)
    {
        var processes = new ConcurrentDictionary<string, ManagedProcess>();
        var (pty, process) = AddProcess(processes, "alive");
        process.Model.State = state;

        var reaped = SessionManagerInstance.ReapExitedProcesses(
            processes, cutoff: DateTime.UtcNow + TimeSpan.FromDays(1));

        Assert.Equal(0, reaped);
        Assert.True(processes.ContainsKey("alive"));
        Assert.False(pty.Disposed);
    }

    /// <summary>
    /// A pipes process (<c>/claude</c>, no screen) follows the same retention rule as a PTY: kept
    /// while alive or within the TTL, reaped once it has been exited for longer.
    /// </summary>
    [Fact]
    public void Reap_TreatsAPipesProcessLikeAPty()
    {
        var processes = new ConcurrentDictionary<string, ManagedProcess>();
        var (gonePty, gone) = AddProcess(processes, "pipe-gone", hasScreen: false);
        var (recentPty, recent) = AddProcess(processes, "pipe-recent", hasScreen: false);
        var (detachedPty, detached) = AddProcess(processes, "pipe-detached", hasScreen: false);
        MarkExited(gone, DateTime.UtcNow - TimeSpan.FromMinutes(30));
        MarkExited(recent, DateTime.UtcNow);
        detached.Model.State = ProcessModelState.Detached;

        var reaped = SessionManagerInstance.ReapExitedProcesses(
            processes, cutoff: DateTime.UtcNow - TimeSpan.FromMinutes(5));

        Assert.Equal(1, reaped);
        Assert.Equal(new[] { "pipe-detached", "pipe-recent" }, processes.Keys.Order());
        Assert.True(gonePty.Disposed);
        Assert.False(recentPty.Disposed);
        Assert.False(detachedPty.Disposed);
    }

    [Fact]
    public void Reap_IsIdempotent()
    {
        var processes = new ConcurrentDictionary<string, ManagedProcess>();
        var (_, gone) = AddProcess(processes, "gone");
        MarkExited(gone, DateTime.UtcNow - TimeSpan.FromHours(1));

        var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(5);
        Assert.Equal(1, SessionManagerInstance.ReapExitedProcesses(processes, cutoff));
        Assert.Equal(0, SessionManagerInstance.ReapExitedProcesses(processes, cutoff));
        Assert.Empty(processes);
    }

    // ---- helpers -----------------------------------------------------------

    private static (RecordingPty Pty, ManagedProcess Process) AddProcess(
        ConcurrentDictionary<string, ManagedProcess> processes, string id, bool hasScreen = true)
    {
        var pty = new RecordingPty();
        var model = new ProcessModel
        {
            Id = id,
            SessionManagerId = "sm",
            Kind = ProcessKind.Pty,
            Command = "x",
            Name = "x",
            StartedAt = DateTime.UtcNow
        };
        var process = new ManagedProcess(model, pty, onExited: null, hasScreen);
        processes[id] = process;
        return (pty, process);
    }

    private static void MarkExited(ManagedProcess process, DateTime exitedAt)
    {
        process.Model.State = ProcessModelState.Exited;
        process.Model.ExitedAt = exitedAt;
    }

    private sealed class RecordingPty : IPtyConnection
    {
        public bool Disposed { get; private set; }
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => Disposed;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose()
        {
            Disposed = true;
            ProcessExited?.Invoke(this, MakeExitArgs(0));
        }

        private static PtyExitedEventArgs MakeExitArgs(int code) =>
            (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { code }, culture: null)!;
    }
}
