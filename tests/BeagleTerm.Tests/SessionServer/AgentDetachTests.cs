using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>acp.detach</c> releases the caller's ownership and leaves the session in the journal for the
/// next attach.
/// </summary>
public sealed class AgentDetachTests
{
    [Fact]
    public async Task Detach_ReleasesOwnership_AndKeepsTheSession()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        await using var handler = new AcpRpcHandler(clients);
        var journal = (AgentSessionJournal)handler.GetType()
            .GetField("_journal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(handler)!;
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        journal.Register("s", client.Id, "agent", null);

        using var parameters = JsonDocument.Parse("""{"sessionId":"s"}""");
        await handler.HandleAsync("acp.detach", client,
                new JsonRpcRequest(1L, "acp.detach", parameters.RootElement.Clone()), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        var result = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).Trim())
            .RootElement.GetProperty("result");
        Assert.True(result.GetProperty("detached").GetBoolean());
        Assert.Equal("s", result.GetProperty("sessionId").GetString());
        Assert.Null(journal.OwnerOf("s"));
        Assert.True(journal.TryGet("s", out _));
    }
}
