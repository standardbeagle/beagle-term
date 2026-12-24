using System.Collections.Concurrent;
using System.Reflection;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Sessions;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>What the daemon tells the backlog about the agents it runs: <see cref="BacklogService.AgentFolders"/>.</summary>
public sealed class AgentFoldersTests
{
    [Fact]
    public void Agent_terminals_and_claude_chats_that_run_are_named_with_their_folder()
    {
        var handler = new ProcessRpcHandler(new(), new ConcurrentDictionary<string, ServerClient>());
        Seed(handler, "terminal", "claude", "/w/a");
        Seed(handler, "chat", "claude", "/w/b", usePty: false);
        Seed(handler, "shell", "bash", "/w/c");
        Seed(handler, "over", "claude", "/w/d").Model.State = ProcessModelState.Exited;

        Assert.Equal(["/w/a", "/w/b"], handler.AgentFolders().Order());
    }

    [Fact]
    public async Task Acp_chats_count_while_their_agent_runs()
    {
        var handler = new AcpRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        try
        {
            var journal = (AgentSessionJournal)typeof(AcpRpcHandler)
                .GetField("_journal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(handler)!;
            journal.Register("runs", "c", "opencode acp", "/w/a");
            journal.Register("over", "c", "opencode acp", "/w/b").MarkExited();

            Assert.Equal(["/w/a"], handler.AgentFolders());
        }
        finally { await ((IAsyncDisposable)handler).DisposeAsync(); }
    }

    private static ManagedProcess Seed(ProcessRpcHandler handler, string id, string command, string folder, bool usePty = true)
    {
        var process = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, new IdlePty(), onExited: null, hasScreen: usePty) { ProcessTable = () => [], LaunchCwd = folder };
        handler.SeedProcessForTest(process);
        return process;
    }

    private sealed class IdlePty : Porta.Pty.IPtyConnection
    {
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<Porta.Pty.PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }
}
