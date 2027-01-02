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
    public async Task The_settings_are_changed_in_their_file_and_count_at_once()
    {
        await AskAsync("proof.set", new { project = new { key = "folder:/app", wishes = new { video = "never", report = "never" } } });
        await AskAsync("proof.set", new { project = new { key = "folder:/other", wishes = new { video = "always" } } });
        await AskAsync("proof.set", new { privateNames = new[] { " Example Client ", "", "Example Client" } });
        var now = (await AskAsync("proof.set", new { wishes = new Dictionary<string, string> { ["press-release"] = "never" }, taskMb = 50, oldVideos = "30" })).GetProperty("result");
        Assert.Equal(("never", 50, "30", "Example Client"), (now.GetProperty("wishes").GetProperty("press-release").GetString(), now.GetProperty("taskMb").GetInt32(),
            now.GetProperty("oldVideos").GetString(), Assert.Single(now.GetProperty("privateNames").EnumerateArray()).GetString()));
        Assert.Equal(["folder:/app", "folder:/other"], now.GetProperty("projects").EnumerateArray().Select(p => p.GetProperty("key").GetString()!));
        // Another reader of the file has the same.
        var read = ProofSettings.In(_temp.Path, _ => { }).Now;
        Assert.Equal(["presentation"], read.AsksOf("folder:/app").Select(a => a.Kind));
        await AskAsync("proof.set", new { project = new { key = "folder:/app", wishes = new { } } });
        Assert.Equal(["folder:/other"], ProofSettings.In(_temp.Path, _ => { }).Now.Projects.Keys);
    }

    [Fact]
    public async Task A_terminal_may_say_what_is_asked_for_but_sees_no_private_name_and_sets_no_limit()
    {
        await AskAsync("proof.set", new { privateNames = new[] { "Example Client" } });
        var token = ProcessTokens.Issue(Mine);
        foreach (var change in new object[] { new { taskMb = 9000, callerToken = token }, new { oldVideos = "1", callerToken = token }, new { writer = "codex:other", callerToken = token }, new { privateNames = Array.Empty<string>(), callerToken = token } })
            Assert.Equal("terminal-refused", Reason(await AskAsync("proof.set", change)));
        foreach (var answer in new[] { await AskAsync("proof.settings", new { callerToken = token }), await AskAsync("proof.set", new { wishes = new { video = "never" }, callerToken = token }) })
        {
            Assert.DoesNotContain("Example Client", answer.GetRawText());
            Assert.Equal(1, answer.GetProperty("result").GetProperty("privateCount").GetInt32());
        }
    }

    [Theory]
    [InlineData("""{"wishes":{"film":"always"}}""")]
    [InlineData("""{"wishes":{"video":"sometimes"}}""")]
    [InlineData("""{"taskMb":1}""")]
    [InlineData("""{"taskMb":[5]}""")]
    [InlineData("""{"oldVideos":"now"}""")]
    [InlineData("""{"writer":"claude:opus"}""")]
    [InlineData("""{"privateNames":["ab"]}""")]
    [InlineData("""{"project":{"key":"a\nb","wishes":{"video":"never"}}}""")]
    [InlineData("""{"project":{"key":"a","wishes":{"video":"never"}},"privateNames":["Example"]}""")]
    public async Task What_can_not_be_set_is_refused_and_changes_nothing(string change)
    {
        Assert.Equal("bad-request", Reason(await AskAsync("proof.set", JsonSerializer.Deserialize<JsonElement>(change))));
        Assert.False(File.Exists(Path.Combine(_temp.Path, ProofSettings.FileName)));
    }

    private sealed class Writer : IProofModel
    {
        public Task<(string? Text, string? Problem)> AskAsync(string model, string instructions, string question, CancellationToken ct) => Task.FromResult<(string?, string?)>(("# News\n\nFast [F1].", null));
    }

    [Fact]
    public async Task Only_the_user_has_a_text_written_and_anybody_who_sees_the_proof_reads_it()
    {
        Assert.Equal("unsupported", Reason(await AskAsync("proof.write", new { id = Id }, window: true)));
        var drafts = _handler.Drafts = new ProofDrafts(Path.Combine(_temp.Path, "proof", "texts"), _handler.Service.Store, _handler.Service.Settings, _ => new Writer());
        var facts = "It is fast\n"u8.ToArray();
        Assert.Equal("not-found", Reason(await AskAsync("proof.write", new { id = Id }, window: true)));
        Assert.Equal("not-found", Reason(await AskAsync("proof.read", new { id = Id, kind = "draft" })));
        var upload = _handler.Service.BeginFile("c", _item, Id, ProofKinds.PressRelease, "f.md", "facts", null, facts.Length, Convert.ToHexStringLower(SHA256.HashData(facts)));
        _handler.Service.Part("c", upload, 0, Convert.ToBase64String(facts));
        Assert.Equal("terminal-refused", Reason(await AskAsync("proof.write", new { id = Id, callerToken = ProcessTokens.Issue(Mine) })));
        Assert.Equal("terminal-refused", Reason(await AskAsync("proof.write", new { id = Id })));
        Assert.Equal("writing", (await AskAsync("proof.write", new { id = Id }, window: true)).GetProperty("result").GetProperty("draft").GetProperty("stage").GetString());
        await drafts.SettledAsync().WaitAsync(TestTimeouts.Hang);
        var listed = (await AskAsync("proof.list", new { id = Id })).GetProperty("result").GetProperty("drafts")[0];
        var read = (await AskAsync("proof.read", new { id = Id, kind = "draft" })).GetProperty("result");
        Assert.Equal(listed.GetProperty("bytes").GetInt64(), read.GetProperty("length").GetInt64());
        Assert.StartsWith("# News", Encoding.UTF8.GetString(read.GetProperty("data").GetBytesFromBase64()), StringComparison.Ordinal);
        Assert.Empty((await AskAsync("proof.list", new { })).GetProperty("result").GetProperty("projects").EnumerateArray());
        _handler.Service.Finished(Id);
        Assert.Equal("folder:/app", Assert.Single((await AskAsync("proof.list", new { })).GetProperty("result").GetProperty("projects").EnumerateArray()).GetString());
        foreach (var odd in new object[] { new { project = "folder:/app", from = "2027-01-02", to = "2027-01-01" }, new { project = "folder:/app", from = "soon", to = "2027-01-01" } })
            Assert.Equal("bad-request", Reason(await AskAsync("proof.write", odd, window: true)));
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
