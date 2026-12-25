using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// What a program really starts with, read where the daemon hands it to the pseudo-terminal: <see cref="AgentSecretsTests"/>
/// tests the rule, this that each start asks it. Serial: it leases into the process-wide <see cref="SecretLeaseCache.Process"/>.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class AgentSecretsSpawnTests : IDisposable
{
    private const string Plain = "AGENT_SPAWN_TEST_PLAIN", Allowed = "AGENT_SPAWN_TEST_ALLOWED";
    private const string PlainValue = "value-plain-1234567";

    public AgentSecretsSpawnTests() => SecretLeaseCache.Process.Lease(
        [
            new SecretLease(Plain, [], PlainValue, SecretDelivery.Auto, DateTimeOffset.MaxValue),
            new SecretLease(Allowed, [], "value-allowed-1234567", SecretDelivery.AutoAgents, DateTimeOffset.MaxValue),
        ], replace: false);

    public void Dispose() => SecretLeaseCache.Process.Revoke([Plain, Allowed]);

    private static string[] Mine(IEnumerable<string> names) => [.. names.Where(n => n is Plain or Allowed).Order(StringComparer.Ordinal)];

    public static TheoryData<bool, string, string[]> Starts => new()
    {
        { false, "/stubbed/shell", [] },
        { true, "/stubbed/claude", ["-p", "x"] },
        // As a launch is put in tman's queue (FleetAllocations.WrapForQueue).
        { true, "/stubbed/tman", ["run", "--label", "kind=agent", "--", "env", "A=1", "claude", "-p", "x"] },
        { false, "/stubbed/tman", ["run", "--label", "agent=claude", "--", "npm", "test"] },
    };

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task ATerminal_StartsWithTheSecretsItsProgramMayHave_AndSaysWhichItMayNot(bool agent, string command, string[] args)
    {
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1") { JobControlBash = () => null };
        PtyOptions? started = null;
        sm.SpawnPtyAsync = (o, _) => { started = o; return Task.FromResult<IPtyConnection>(new QuietPty()); };

        var managed = await sm.SpawnProcessAsync(command, args, 80, 24, null);

        string[] given = agent ? [Allowed] : [Allowed, Plain];
        Assert.Equal(given, Mine(started!.Environment.Keys));
        Assert.Equal(given, Mine(managed.SecretNames));
        Assert.Equal(agent ? [Plain] : Array.Empty<string>(), Mine(managed.SecretsWithheld));
    }

    [Fact]
    public async Task ASecretHandedToAnAgentByName_IsNotCalledWithheld()
    {
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1") { JobControlBash = () => null };
        PtyOptions? started = null;
        sm.SpawnPtyAsync = (o, _) => { started = o; return Task.FromResult<IPtyConnection>(new QuietPty()); };

        var managed = await sm.SpawnProcessAsync("/stubbed/claude", [], 80, 24, null,
            extraEnv: new Dictionary<string, string> { [Plain] = PlainValue });

        Assert.Equal(PlainValue, started!.Environment[Plain]);
        Assert.Empty(Mine(managed.SecretsWithheld));
    }

    [Theory]
    [InlineData(false, "/stubbed/shell")]
    [InlineData(true, "/stubbed/claude")]
    public async Task ASessionCreate_AsksTheSameRule(bool agent, string command)
    {
        PtyOptions? started = null;
        var handler = new SessionRpcHandler(new(), new(), new(), null!)
        {
            // Seen, then refused: what it would have started with is all this asks.
            SpawnPtyAsync = (o, _) => { started = o; throw new IOException("no more ptys"); },
        };
        using var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        try
        {
            await handler.HandleAsync("session.create", client, new JsonRpcRequest(1, "session.create",
                JsonSerializer.SerializeToElement(new { command, cols = 80, rows = 24 })), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        }
        catch (IOException) { }

        Assert.Equal(agent ? [Allowed] : new[] { Allowed, Plain }, Mine(started!.Environment.Keys));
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
