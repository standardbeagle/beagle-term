using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Proof;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Proof;

/// <summary>The wire of the proof: who may do what, and what the user hears when they send it back.</summary>
public sealed class ProofRpcHandlerTests : IDisposable
{
    private const string Id = "bl_0a1b2c", Mine = "proof-rpc-mine", Stranger = "proof-rpc-stranger";
    private readonly TestTempDir _temp = TestTempDir.Create("proof-rpc");
    private readonly BacklogItem _item = new() { Id = Id, Project = "folder:/app", ProjectName = "app", Prompt = "do it", Title = "Faster search", ProcessId = Mine };
    private readonly ProofRpcHandler _handler;

    public ProofRpcHandlerTests()
    {
        _handler = new ProofRpcHandler(new ProofService(new ProofStore(Path.Combine(_temp.Path, "proof")), ProofSettings.In(_temp.Path, _ => { })), id => id == Id ? _item : null, () => []);
        _handler.Service.Begin(_item);
    }

    public void Dispose()
    {
        ProcessTokens.Revoke(Mine);
        ProcessTokens.Revoke(Stranger);
        _temp.Dispose();
    }

    private async Task<JsonElement> AskAsync(string method, object args, bool terminal = false, bool window = false)
    {
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        if (terminal) client.MarkProcessCaller();
        if (window) Assert.True(client.TryDeclareWindow());
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, args))!;
        await _handler.HandleAsync(method, client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }

    /// <summary>As the list says it, and the window sends it back.</summary>
    private string Seen => JsonSerializer.SerializeToElement(_handler.Service.Store.Get(Id)!.ChangedAt).GetString()!;

    private static string? Reason(JsonElement answer) => answer.GetProperty("error").GetProperty("data").GetProperty("reason").GetString();

    [Fact]
    public async Task A_terminal_hands_in_for_its_own_task_alone()
    {
        object Skip(string? token) => new { id = Id, kind = "video", why = "nothing to see", callerToken = token };
        object Begin(string? token) => new { id = Id, kind = "report", name = "r.html", shows = "x", bytes = 1, sha256 = Convert.ToHexStringLower(SHA256.HashData("x"u8)), callerToken = token };
        foreach (var token in new[] { ProcessTokens.Issue(Stranger), "no-token-of-this-server" })
        {
            Assert.Equal("not-yours", Reason(await AskAsync("proof.skip", Skip(token))));
            Assert.Equal("not-yours", Reason(await AskAsync("proof.begin", Begin(token))));
        }
        Assert.Equal("not-yours", Reason(await AskAsync("proof.skip", Skip(null), terminal: true)));
        var mine = ProcessTokens.Issue(Mine);
        Assert.Equal("nothing to see", (await AskAsync("proof.skip", Skip(mine))).GetProperty("result").GetProperty("proof").GetProperty("reasons")[0].GetProperty("why").GetString());
        Assert.NotNull((await AskAsync("proof.begin", Begin(mine))).GetProperty("result").GetProperty("upload").GetString());
    }

    [Fact]
    public async Task No_terminal_accepts_its_own_proof_or_sends_it_back()
    {
        _handler.Service.Finished(Id);
        foreach (var token in new[] { ProcessTokens.Issue(Mine), "ended" })
        {
            Assert.Equal("terminal-refused", Reason(await AskAsync("proof.accept", new { id = Id, seen = Seen, callerToken = token })));
            Assert.Equal("terminal-refused", Reason(await AskAsync("proof.sendBack", new { id = Id, seen = Seen, comment = "x", callerToken = token })));
        }
        // A program that shows no token is not the user either.
        Assert.Equal("terminal-refused", Reason(await AskAsync("proof.accept", new { id = Id, seen = Seen })));
        Assert.Equal("bad-request", Reason(await AskAsync("proof.accept", new { id = Id }, window: true)));
        Assert.Equal("accepted", (await AskAsync("proof.accept", new { id = Id, seen = Seen }, window: true)).GetProperty("result").GetProperty("proof").GetProperty("stage").GetString());
    }

    [Fact]
    public async Task Sent_back_it_is_on_record_also_when_its_agent_can_not_be_told()
    {
        _handler.Service.Finished(Id);
        _handler.TellAgent = (_, _) => throw new InvalidOperationException("gone");
        var answer = (await AskAsync("proof.sendBack", new { id = Id, seen = Seen, comment = "Say who it is for" }, window: true)).GetProperty("result");
        Assert.Equal("Its agent could not be told", answer.GetProperty("untold").GetString());
        var listed = (await AskAsync("proof.list", new { project = "folder:/app" })).GetProperty("result").GetProperty("proofs")[0];
        Assert.Equal(("sentBack", "Say who it is for"), (listed.GetProperty("stage").GetString(), listed.GetProperty("comment").GetString()));
        Assert.Equal(0, (await AskAsync("proof.list", new { project = "folder:/other" })).GetProperty("result").GetProperty("proofs").GetArrayLength());
    }
}
