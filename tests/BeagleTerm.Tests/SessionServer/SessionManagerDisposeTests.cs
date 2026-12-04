using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>SessionManagerInstance.Dispose</c> must return even while a spawn holds the process gate.
///
/// <para>
/// Dispose took <c>_processGate.Wait()</c> with no timeout, and a spawn holds that gate across its
/// await on the PTY provider. A provider that never answered therefore pinned Dispose — and with it
/// <c>SessionServer.DisposeAsync</c>, which disposes every manager in turn before it closes the
/// listener: one wedged spawn hung the whole daemon's shutdown. Dispose is the last resort and must
/// never hang; the late child is still killed, by the spawn itself, when it sees the manager gone.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class SessionManagerDisposeTests : IAsyncLifetime
{
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly SmRpcHandler _handler;

    public SessionManagerDisposeTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index));
    }

    private async Task<SessionManagerInstance> ConnectAsync(string key)
    {
        _output.SetLength(0);
        await _handler.HandleAsync("sm.connect", _client,
            new JsonRpcRequest(1L, "sm.connect",
                JsonSerializer.SerializeToElement(new { connectionKind = "local", sessionKey = key })),
            CancellationToken.None);
        var reply = JsonDocument.Parse(Encoding.UTF8.GetString(_output.ToArray())).RootElement;
        return _managers[reply.GetProperty("result").GetProperty("sessionManagerId").GetString()!];
    }

    [Fact]
    public async Task Dispose_ReturnsWhileASpawnHoldsTheProcessGate_AndTheLateChildIsStillKilled()
    {
        var manager = await ConnectAsync("dispose-under-spawn");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TaskCompletionSource<IPtyConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pty = new RecordingPty();
        manager.SpawnPtyAsync = (_, _) => { entered.TrySetResult(); return provider.Task; };

        var spawn = manager.SpawnProcessAsync("/stubbed/x", null, 80, 24, null);
        try
        {
            await entered.Task.WaitAsync(TestTimeouts.Hang);

            // Hung forever before the fix: the spawn holds the gate until the provider answers.
            await Task.Run(manager.Dispose).WaitAsync(TestTimeouts.Hang);

            // The provider answers late. The spawn must refuse to publish into a disposed manager
            // and kill what it was handed, rather than leak a child nobody will ever reap.
            provider.SetResult(pty);
            await Assert.ThrowsAnyAsync<Exception>(() => spawn.WaitAsync(TestTimeouts.Hang));
            Assert.True(pty.Killed, "the late child of a disposed manager was never killed");
            Assert.True(pty.Disposed);
            Assert.Empty(manager.GetAllProcesses());
        }
        finally
        {
            provider.TrySetResult(pty);
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
    }

    private sealed class RecordingPty : IPtyConnection
    {
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => Killed;
        public void Kill() => Killed = true;
        public void Resize(int cols, int rows) { }
        public void Dispose() => Disposed = true;
    }
}
