using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.CommandPolicy;
using BeagleTerm.SessionServer.Settings;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.CommandPolicy;

/// <summary>The wire of command approval: who may change it, what the file then says, and who is never answered for.</summary>
public sealed class CommandPolicyRpcHandlerTests : IDisposable
{
    private readonly TestTempDir _directory = TestTempDir.Create("command-policy");
    private readonly SettingsFile<CommandPolicySettings> _settings;

    public CommandPolicyRpcHandlerTests() => _settings = CommandPolicySettings.In(_directory.Path, _ => { });
    public void Dispose() => _directory.Dispose();

    private string FilePath => Path.Combine(_directory.Path, CommandPolicySettings.FileName);

    private async Task<JsonElement> AskAsync(string method, object args, bool terminal = false)
    {
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        if (terminal) client.MarkProcessCaller();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, args))!;
        await new CommandPolicyRpcHandler(_settings).HandleAsync(method, client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }

    private static string? Reason(JsonElement answer) => answer.GetProperty("error").GetProperty("data").GetProperty("reason").GetString();
    private async Task<string?> VerdictAsync(string command) =>
        (await AskAsync(CommandPolicyRpcHandler.JudgeMethod, new { command }, terminal: true)).GetProperty("result").GetProperty("verdict").GetString();

    [Fact]
    public async Task ItIsOffByDefault_AndTheWindowTurnsItOn()
    {
        Assert.Equal("off", await VerdictAsync("ls"));
        var now = (await AskAsync(CommandPolicyRpcHandler.SetMethod, new { on = true, window = true })).GetProperty("result");
        Assert.True(now.GetProperty("on").GetBoolean());
        Assert.Equal(CommandBlocklist.BuiltIn.Count, now.GetProperty("builtIn").GetArrayLength());
        Assert.Equal(("allow", "ask"), (await VerdictAsync("ls"), await VerdictAsync("rm -r a")));
    }

    [Fact]
    public async Task OnlyTheWindowOnThisComputer_ChangesIt()
    {
        Assert.Equal("not-window", Reason(await AskAsync(CommandPolicyRpcHandler.SetMethod, new { on = true })));
        Assert.Equal("not-window", Reason(await AskAsync(CommandPolicyRpcHandler.SetMethod, new { on = true, window = true }, terminal: true)));
        Assert.Equal("not-window", Reason(await AskAsync(CommandPolicyRpcHandler.SetMethod, new { on = true, window = true, remote = true })));
        Assert.False(_settings.Now.On);
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task OwnEntries_AreReplacedWhole_AndTheRestOfTheFileStays()
    {
        await File.WriteAllTextAsync(FilePath, "// mine\nblock \"old one\"\napprove \"on\"\nblock \"old two\"\n");
        _settings.Look();
        _settings.Look();
        Assert.Equal(2, _settings.Now.Own.Count);
        string[] own = ["git push origin main => Open a \"pull request\"", "  ", "a\\b *"];
        var now = (await AskAsync(CommandPolicyRpcHandler.SetMethod, new { own, window = true })).GetProperty("result");
        Assert.Equal([own[0], own[2]], now.GetProperty("own").EnumerateArray().Select(e => e.GetString()));
        Assert.True(_settings.Now.On);
        var text = await File.ReadAllTextAsync(FilePath);
        Assert.StartsWith("// mine\n", text);
        Assert.DoesNotContain("old", text);
        Assert.Equal(_settings.Now, CommandPolicySettings.In(_directory.Path, _ => { }).Now);
    }

    [Fact]
    public async Task AnEntryWrittenByHand_IsNotLost_WhenTheSwitchIsTurnedBeforeItWasSeen()
    {
        await File.WriteAllTextAsync(FilePath, "approve \"off\" // for now\nblock \"a b\" // why\n");
        var now = (await AskAsync(CommandPolicyRpcHandler.SetMethod, new { on = true, window = true })).GetProperty("result");
        Assert.Equal("a b", Assert.Single(now.GetProperty("own").EnumerateArray()).GetString());
        Assert.Equal("approve \"on\" // for now\nblock \"a b\" // why\n", await File.ReadAllTextAsync(FilePath));
    }

    [Theory]
    [InlineData("block \"a b\" // why\n")]
    [InlineData("/*\nblock \"a b\"\n*/\n")]
    public async Task EntriesWithTheUsersRemarks_AreNotReplaced(string text)
    {
        await File.WriteAllTextAsync(FilePath, text);
        Assert.Equal("failed", Reason(await AskAsync(CommandPolicyRpcHandler.SetMethod, new { own = new[] { "c" }, window = true })));
        Assert.Equal(text, await File.ReadAllTextAsync(FilePath));
    }

    [Fact]
    public async Task AWrongEntry_ChangesNothing()
    {
        await AskAsync(CommandPolicyRpcHandler.SetMethod, new { on = true, own = new[] { "a b" }, window = true });
        foreach (var args in new object[] { new { own = new[] { "=> x" }, on = false, window = true }, new { own = "x", window = true }, new { on = "yes", window = true },
                     new { own = Enumerable.Repeat("a", CommandPolicySettings.MaxOwn + 1), window = true } })
            Assert.Equal("bad-request", Reason(await AskAsync(CommandPolicyRpcHandler.SetMethod, args)));
        Assert.Equal((true, "a b"), (_settings.Now.On, Assert.Single(_settings.Now.Own).Line));
    }

    [Theory]
    [InlineData("approve \"maybe\"\n")]
    [InlineData("approve \"on\"\nblok \"rm\"\n")]
    public async Task ABrokenFile_TurnsNothingOn_AndSaysSo(string text)
    {
        await File.WriteAllTextAsync(FilePath, text);
        _settings.Look();
        _settings.Look();
        Assert.Equal("off", await VerdictAsync("ls"));
        Assert.NotNull((await AskAsync(CommandPolicyRpcHandler.GetMethod, new { })).GetProperty("result").GetProperty("problem").GetString());
    }

    [Fact]
    public async Task AnAcpChatsAgent_IsLeftToTheChatsOwnPermissionLevel()
    {
        await AskAsync(CommandPolicyRpcHandler.SetMethod, new { on = true, window = true });
        var session = Guid.NewGuid().ToString("N");
        var callerToken = AgentChatCallers.Begin(session, "chat", "claude", null);
        try
        {
            var judged = await AskAsync(CommandPolicyRpcHandler.JudgeMethod, new { command = "ls", callerToken }, terminal: true);
            Assert.Equal("off", judged.GetProperty("result").GetProperty("verdict").GetString());
        }
        finally { AgentChatCallers.End(session); }
    }

    [Fact]
    public void AJudgement_WaitsForNothing()
    {
        static string? Key(string method) => DispatchOrdering.KeyFor(JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, new { }))!, authenticated: true);
        Assert.Null(Key(CommandPolicyRpcHandler.JudgeMethod));
        Assert.NotNull(Key(CommandPolicyRpcHandler.SetMethod));
    }
}
