using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;
// BeagleTerm.Tests.AiSession is a namespace, and it wins the lookup from inside BeagleTerm.Tests.
using AiCliSession = BeagleTerm.SessionServer.AiSession;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The <c>ai.*</c> surface has no production caller, but it is reachable by any authenticated
/// client, so it keeps the same two guarantees as its siblings: a mutation names a session the
/// caller holds (or nobody holds), and a line of CLI output is bounded while it is read.
/// </summary>
public class AiOwnershipAndBoundsTests
{
    [Theory]
    [InlineData("ai.input", ", \"text\": \"x\"")]
    [InlineData("ai.close", "")]
    public async Task ForeignClientMutationIsRefused(string method, string extra)
    {
        using var manager = new AiSessionManager();
        var handler = new AiRpcHandler(manager, new ConcurrentDictionary<string, ServerClient>());
        var (owner, _) = NewClient();
        var (foreign, foreignSink) = NewClient();
        handler.RegisterOwnerForTest("ai-held", owner.Id);

        await handler.HandleAsync(method, foreign,
            Request(method, $"\"sessionId\": \"ai-held\"{extra}"), CancellationToken.None);

        var reply = foreignSink.ToString();
        Assert.Contains(OwnershipGuard.RefusedMessage, reply);
        Assert.Contains(owner.Id, reply);
    }

    /// <summary>The holder is not refused; with no CLI behind the id it is told "not found".</summary>
    [Fact]
    public async Task HolderIsNotRefused()
    {
        using var manager = new AiSessionManager();
        var handler = new AiRpcHandler(manager, new ConcurrentDictionary<string, ServerClient>());
        var (owner, sink) = NewClient();
        handler.RegisterOwnerForTest("ai-own", owner.Id);

        await handler.HandleAsync("ai.input", owner,
            Request("ai.input", "\"sessionId\": \"ai-own\", \"text\": \"x\""), CancellationToken.None);

        var reply = sink.ToString();
        Assert.DoesNotContain(OwnershipGuard.RefusedMessage, reply);
        Assert.Contains("not found", reply);
    }

    [Fact]
    public async Task OutputLines_AreBoundedWhileRead()
    {
        var lines = new List<string>();
        var input = "short\n" + new string('x', 5000) + "\nafter\n";

        await AiCliSession.PumpLinesAsync(new StringReader(input), 100, lines.Add)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new[] { "short", new string('x', 100), "after" }, lines);
    }

    /// <summary>A stream that never sends a newline is the case the bound exists for.</summary>
    [Fact]
    public async Task NewlinelessOutput_NeverExceedsTheBound()
    {
        var lines = new List<string>();

        await AiCliSession.PumpLinesAsync(new StringReader(new string('y', 200_000)), 64, lines.Add)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new string('y', 64), Assert.Single(lines));
    }

    private static JsonRpcRequest Request(string method, string paramsBody)
    {
        using var doc = JsonDocument.Parse($"{{ {paramsBody} }}");
        return new JsonRpcRequest(1, method, doc.RootElement.Clone());
    }

    private static (ServerClient Client, StringWriter Sink) NewClient()
    {
        var sink = new StringWriter();
        var stream = new SinkStream(sink);
        var client = new ServerClient(
            new StreamReader(Stream.Null),
            new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true });
        return (client, sink);
    }

    /// <summary>Decodes what the client writes into a string the test can search.</summary>
    private sealed class SinkStream(StringWriter sink) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (sink) sink.Write(Encoding.UTF8.GetString(buffer, offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (sink) sink.Write(Encoding.UTF8.GetString(buffer));
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
