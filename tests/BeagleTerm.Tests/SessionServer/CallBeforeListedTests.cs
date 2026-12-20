using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A program calls the daemon before the daemon has listed its terminal. The order is forced: the call is made, and has
/// reached the daemon, from inside the start of the program, before the start has returned a process to list.
/// </summary>
public sealed class CallBeforeListedTests : IAsyncLifetime
{
    private readonly BeagleTerm.SessionServer.SessionServer _server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
    private readonly SessionManagerInstance _sm = new(Guid.NewGuid().ToString("N"), "client-1") { JobControlBash = () => null };
    private DaemonWireClient _window = null!;
    private DaemonWireClient _program = null!;
    private int _call;
    private string _processId = "", _token = "";

    public async Task InitializeAsync()
    {
        _server.ManagerRegistryForTest.TryAddUnindexed(_sm);
        _window = await DaemonWireClient.ConnectAsync(_server);
        _program = await DaemonWireClient.ConnectAsync(_server);
    }

    public async Task DisposeAsync()
    {
        await _program.DisposeAsync();
        await _window.DisposeAsync();
        await _server.DisposeAsync();
    }

    /// <summary>The program's first instruction: a call with its own token. Returns once the daemon has it.</summary>
    private async Task CallFromTheProgramAsync(PtyOptions options)
    {
        _processId = options.Environment[SessionManagerInstance.ProcessIdEnvVar];
        _token = options.Environment[ProcessTokens.EnvVar];
        _call = _program.Send("msg.recv", new { callerToken = _token });
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (ProcessTokens.HeldForTest(_processId) == 0 && _program.TryFindReply(_call) is null)
        {
            Assert.True(DateTime.UtcNow < until, "the daemon never read the call");
            await Task.Delay(5);
        }
    }

    private Task<System.Text.Json.JsonElement> SpawnAsync() =>
        _window.RequestAsync("process.spawn", new { sessionManagerId = _sm.Id, command = "/stubbed/program", args = Array.Empty<string>(), usePty = true });

    [Fact]
    public async Task ACallFromTheProgramsFirstInstruction_IsAnswered_AsItsTerminal()
    {
        _sm.SpawnPtyAsync = async (options, _) => { await CallFromTheProgramAsync(options); return new QuietPty(); };

        var spawned = await SpawnAsync();
        Assert.Equal(_processId, spawned.GetProperty("result").GetProperty("processId").GetString());

        var reply = await _program.AwaitReplyAsync(_call);
        Assert.True(reply.TryGetProperty("result", out _), reply.GetRawText());
    }

    [Fact]
    public async Task ACallFromAProgramWhoseStartFails_IsRefused_AndItsTokenEnds()
    {
        _sm.SpawnPtyAsync = async (options, _) => { await CallFromTheProgramAsync(options); throw new IOException("no more ptys"); };

        Assert.True((await SpawnAsync()).TryGetProperty("error", out _));

        var reply = await _program.AwaitReplyAsync(_call);
        Assert.Equal("no-identity", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Null(ProcessTokens.ProcessOf(_token));
    }

    private sealed class QuietPty : IPtyConnection
    {
        private readonly System.IO.Pipelines.Pipe _output = new();
        private volatile bool _gone;

        public QuietPty() => ReaderStream = _output.Reader.AsStream();
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 0;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Kill() { _gone = true; _output.Writer.Complete(); }
        public bool WaitForExit(int milliseconds) => _gone;
        public void Resize(int cols, int rows) { }
        public void Dispose() { _gone = true; _output.Writer.Complete(); }
    }
}
