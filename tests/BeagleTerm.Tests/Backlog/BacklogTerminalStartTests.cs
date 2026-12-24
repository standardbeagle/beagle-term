using System.Collections.Concurrent;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>What the backlog is told about a terminal it asked for, when opening it goes wrong half way.</summary>
public sealed class BacklogTerminalStartTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("backlog-start");
    private readonly ProcessRpcHandler _processes = new(new(), new ConcurrentDictionary<string, ServerClient>());
    private readonly BacklogItem _item = new() { Id = "bl_1", Project = "a", ProjectName = "a", Title = "t", Prompt = "do it", Agent = "claude", ProcessId = "p-bl" };

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task A_terminal_that_opened_is_a_start_whatever_fails_after_it()
    {
        _processes.Indexed = _ => throw new InvalidOperationException("a listener failed");
        _processes.SpawnBacklogOverride = (command, _, _, _) => Task.FromResult(new ManagedProcess(new ProcessModel
        {
            Id = "p-bl", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, new EndedPty(), onExited: null, hasScreen: true));

        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);

        Assert.Equal("p-bl", result.ProcessId);
        Assert.Contains("backlog:bl_1", _processes.TagsOf("p-bl"));
    }

    [Fact]
    public async Task A_program_that_could_be_neither_used_nor_ended_may_be_running()
    {
        _processes.SpawnBacklogOverride = (_, _, _, _) =>
            throw new AggregateException(new InvalidOperationException("not published"), new IOException("not ended"));

        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);

        Assert.True(result is { ProcessId: null, Final: true, MayBeRunning: true });
        Assert.StartsWith("start-unsure: ", result.Reason);
    }

    [Fact]
    public async Task A_host_that_did_not_say_whether_it_started_it_is_not_asked_again()
    {
        _processes.SpawnBacklogOverride = (_, _, _, _) =>
            throw new BeagleTerm.SessionServer.PtyHost.PtyHostSpawnUnsureException(new TimeoutException("no answer"));

        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);

        Assert.True(result is { ProcessId: null, Final: true, MayBeRunning: true });
        Assert.StartsWith("start-unsure: ", result.Reason);
    }

    [Fact]
    public async Task A_program_that_did_not_start_is_tried_again()
    {
        _processes.SpawnBacklogOverride = (_, _, _, _) => throw new IOException("no");
        var result = await _processes.StartBacklogItemAsync(_item, "a: t", _dir.Path, CancellationToken.None);
        Assert.True(result is { Final: false, MayBeRunning: false });
    }

    private sealed class EndedPty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => true;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }
    }
}
