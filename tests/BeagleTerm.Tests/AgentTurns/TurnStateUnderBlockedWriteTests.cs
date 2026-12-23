using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// B11 must not block anything a blocked /claude stdin write did not already block. A
/// <c>process.input {turnStart}</c> whose write is stuck holds that process's own ordering chain
/// (pre-existing: attach and kill for that process wait behind it — not fixed here), but
/// <c>sm.listProcesses</c> runs on the manager's chain and answers at once, turn state included,
/// because a snapshot reads fields under a lock no write ever holds.
/// </summary>
[Trait("Category", "Integration")]
public class TurnStateUnderBlockedWriteTests
{
    [Fact]
    public async Task SmListProcesses_AnswersAtOnce_WhileATurnStartWriteIsBlocked()
    {
        var serverToClientPipe = new AnonymousPipeServerStream(PipeDirection.Out);
        var serverToClientRead = new AnonymousPipeClientStream(PipeDirection.In, serverToClientPipe.ClientSafePipeHandle);
        var clientToServerPipe = new AnonymousPipeServerStream(PipeDirection.In);
        var clientToServerWrite = new AnonymousPipeClientStream(PipeDirection.Out, clientToServerPipe.ClientSafePipeHandle);
        var serverClient = new ServerClient(new StreamReader(clientToServerPipe),
            new StreamWriter(serverToClientPipe) { AutoFlush = true });
        var bridge = new SessionBridge(new StreamReader(serverToClientRead),
            new StreamWriter(clientToServerWrite) { AutoFlush = true }, "in-process");
        bridge.StartReading();
        // Local mode with a nonzero port: auto-authenticated, private transcript directory.
        var server = new BeagleTerm.SessionServer.SessionServer(40000 + Random.Shared.Next(20000));
        using var cts = new CancellationTokenSource();
        _ = server.HandleStreamClientAsync(serverClient, cts.Token);
        var writer = new BlockingWriter();
        try
        {
            var connected = await bridge.SendRequestAsync("sm.connect",
                new { connectionKind = "local", sessionKey = "b11-blocked-write" }).WaitAsync(TestTimeouts.Hang);
            Assert.False(connected.IsError, connected.Error?.Message);
            var smId = connected.Result!.Value.GetProperty("sessionManagerId").GetString()!;

            // A /claude-shaped pipes process whose stdin write blocks, registered where both the
            // manager's list and process.input find it.
            var model = new ProcessModel
            {
                Id = "b11-claude", SessionManagerId = smId, Kind = ProcessKind.Pty,
                Command = "claude", Name = "claude", StartedAt = DateTime.UtcNow,
            };
            var process = new ManagedProcess(model, new BlockedPty(writer), onExited: null, hasScreen: false);
            var manager = server.ManagerRegistryForTest.Managers[smId];
            Field<ConcurrentDictionary<string, ManagedProcess>>(manager, "_processes")[model.Id] = process;
            Field<ProcessRpcHandler>(server, "_processHandler").SeedProcessForTest(process);

            var input = bridge.SendRequestAsync("process.input", new
            {
                processId = model.Id,
                data = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"type\":\"user\"}\n")),
                turnStart = true,
            });
            await writer.Started.WaitAsync(TestTimeouts.Hang);

            var list = bridge.SendRequestAsync("sm.listProcesses", new { sessionId = smId });
            var first = await Task.WhenAny(list, Task.Delay(TestTimeouts.Hang));
            Assert.True(first == list, "sm.listProcesses waited behind a blocked stdin write");
            var pending = Row(await list, model.Id).GetProperty("turnState");
            Assert.Equal(0, pending.GetProperty("turnOrdinal").GetInt64()); // a pending start is not a turn yet
            Assert.False(input.IsCompleted);

            writer.Release();
            var reply = await input.WaitAsync(TestTimeouts.Hang);
            Assert.False(reply.IsError, reply.Error?.Message);

            var after = Row(await bridge.SendRequestAsync("sm.listProcesses", new { sessionId = smId })
                .WaitAsync(TestTimeouts.Hang), model.Id).GetProperty("turnState");
            Assert.Equal(1, after.GetProperty("turnOrdinal").GetInt64());
            Assert.Equal(0, after.GetProperty("completedOrdinal").GetInt64());
            Assert.False(after.GetProperty("uncertain").GetBoolean());
        }
        finally
        {
            writer.Release();
            await cts.CancelAsync();
            bridge.Dispose();
            await server.DisposeAsync();
            foreach (var d in new IDisposable[] { serverToClientPipe, serverToClientRead, clientToServerPipe, clientToServerWrite })
                try { d.Dispose(); } catch { }
        }
    }

    private static JsonElement Row(BeagleTerm.Terminal.JsonRpcResponse response, string processId)
    {
        Assert.False(response.IsError, response.Error?.Message);
        return response.Result!.Value.GetProperty("processes").EnumerateArray()
            .Single(p => p.GetProperty("id").GetString() == processId);
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private sealed class BlockingWriter : Stream
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();
        public Task Started => _started.Task;
        public void Release() => _release.Set();
        public override void Write(byte[] b, int o, int c) => Block();
        public override void Write(ReadOnlySpan<byte> s) => Block();
        private void Block()
        {
            _started.TrySetResult();
            if (!_release.Wait(TestTimeouts.Hang)) throw new IOException("test writer never released");
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }

    private sealed class BlockedPty(Stream writer) : IPtyConnection
    {
        private volatile bool _ended;
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream => writer;
        public int Pid => 4243;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => _ended;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() => _ended = true;
    }
}
