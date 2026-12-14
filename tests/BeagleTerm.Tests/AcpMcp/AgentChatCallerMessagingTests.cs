using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.AcpMcp;

/// <summary>
/// An <c>/acp</c> chat's identity (<see cref="AgentChatCallers"/>) on <c>msg.*</c>: what BeagleTerm's MCP server does
/// for it with its token. It sends as itself (verified, named as the chat), reads only its own mailbox, takes a
/// message naming it, and acts as nobody once the chat has ended.
/// </summary>
public sealed class AgentChatCallerMessagingTests : IDisposable
{
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly MessageRpcHandler _messages;
    private readonly string _session = Guid.NewGuid().ToString();
    private readonly string _token;

    public AgentChatCallerMessagingTests()
    {
        _messages = new MessageRpcHandler(new ProcessRpcHandler(new(), _clients));
        _token = AgentChatCallers.Begin(_session, "Antigravity chat", "agy", "/work/repo");
    }

    public void Dispose() => AgentChatCallers.End(_session);

    private string ChatId => AgentChatCallers.CallerIdOf(_session);

    private (ServerClient Client, MemoryStream Output) Client()
    {
        var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        _clients[client.Id] = client;
        return (client, output);
    }

    private static async Task<JsonElement> Call(ServerClient client, MemoryStream output, int id, string method, object @params, RpcHandlerBase handler)
    {
        await handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, @params))!,
            CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .Last(l => l.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() == id);
    }

    [Fact]
    public async Task Chat_SendsAsItself_AndReadsItsOwnMailbox()
    {
        var (chat, chatOut) = Client();

        var sent = await Call(chat, chatOut, 1, "msg.send", new { to = ChatId, text = "note to self", callerToken = _token }, _messages);
        var from = sent.GetProperty("result").GetProperty("from");
        Assert.Equal(ChatId, from.GetProperty("address").GetString());
        Assert.True(sent.GetProperty("result").GetProperty("results")[0].GetProperty("delivered").GetBoolean());

        var read = await Call(chat, chatOut, 2, "msg.recv", new { callerToken = _token }, _messages);
        var message = Assert.Single(read.GetProperty("result").GetProperty("messages").EnumerateArray());
        Assert.Equal("note to self", message.GetProperty("text").GetString());
        Assert.Equal("Antigravity chat", message.GetProperty("from").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Others_CanWriteToTheChat_ButNotReadItsMailbox_AndTyping_IsRefused()
    {
        var (other, otherOut) = Client();
        var (chat, chatOut) = Client();

        var typed = await Call(other, otherOut, 1, "msg.send", new { to = ChatId, text = "x", mode = "typed" }, _messages);
        Assert.Equal("bad-mode", typed.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var queued = await Call(other, otherOut, 2, "msg.send", new { to = ChatId, text = "hello chat" }, _messages);
        Assert.True(queued.GetProperty("result").GetProperty("results")[0].GetProperty("delivered").GetBoolean());

        var stolen = await Call(other, otherOut, 3, "msg.recv", new { @as = ChatId }, _messages);
        Assert.True(stolen.TryGetProperty("error", out _));

        var read = await Call(chat, chatOut, 4, "msg.recv", new { callerToken = _token }, _messages);
        Assert.Equal("hello chat", Assert.Single(read.GetProperty("result").GetProperty("messages").EnumerateArray()).GetProperty("text").GetString());
    }

    [Fact]
    public async Task Chat_CannotClaimAnotherSender()
    {
        var (chat, chatOut) = Client();
        var refused = await Call(chat, chatOut, 1, "msg.send", new { to = ChatId, text = "x", from = "someone-else", callerToken = _token }, _messages);
        Assert.Equal("not-you", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task EndedChat_ActsAsNobody()
    {
        var (chat, chatOut) = Client();
        AgentChatCallers.End(_session);

        Assert.Null(ProcessTokens.ProcessOf(_token));
        var read = await Call(chat, chatOut, 1, "msg.recv", new { callerToken = _token }, _messages);
        Assert.Equal("no-identity", read.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public void CallerIds_AreKeptApartFromTerminalIds()
    {
        // A client names the session id; it must never be the id a terminal's token was issued for.
        Assert.StartsWith(AgentChatCallers.Prefix, ChatId);
        Assert.Equal(ChatId, ProcessTokens.ProcessOf(_token));
    }
}
