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
/// <c>acp.detach</c>, <c>copilot.detach</c> and <c>ai.detach</c> are one handler
/// (<see cref="AgentSessionAttach.DetachAsync"/>): each releases the caller's ownership and leaves
/// the session in the journal for the next attach. Copilot's and AI's copies detached the entry
/// alone, missing a create still reserved under the id.
/// </summary>
public sealed class AgentDetachTests
{
    [Theory]
    [InlineData("acp")]
    [InlineData("copilot")]
    [InlineData("ai")]
    public async Task Detach_ReleasesOwnership_AndKeepsTheSession(string surface)
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        using var aiManager = new AiSessionManager();
        RpcHandlerBase handler = surface switch
        {
            "acp" => new AcpRpcHandler(clients),
            "copilot" => new CopilotRpcHandler(clients),
            _ => new AiRpcHandler(aiManager, clients),
        };
        try
        {
            var journal = (AgentSessionJournal)handler.GetType()
                .GetField("_journal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(handler)!;
            var output = new MemoryStream();
            await using var client = new ServerClient(new StreamReader(new MemoryStream()),
                new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
            journal.Register("s", client.Id, "agent", null);

            using var parameters = JsonDocument.Parse("""{"sessionId":"s"}""");
            await handler.HandleAsync($"{surface}.detach", client,
                    new JsonRpcRequest(1L, $"{surface}.detach", parameters.RootElement.Clone()), CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);

            var result = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).Trim())
                .RootElement.GetProperty("result");
            Assert.True(result.GetProperty("detached").GetBoolean());
            Assert.Equal("s", result.GetProperty("sessionId").GetString());
            Assert.Null(journal.OwnerOf("s"));
            Assert.True(journal.TryGet("s", out _));
        }
        finally
        {
            if (handler is IAsyncDisposable disposable) await disposable.DisposeAsync();
        }
    }
}
