using System.Text.Json;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// Who a session server answers with a secret's value, and whose changes to the vault it makes, refuses or brings to the user,
/// over its socket (docs/design/secrets/SPEC.md §4.1, "Who is answered with a value" and "Who changes the vault").
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecretCallerRuleTests : IAsyncLifetime
{
    private const string Canary = "canary-caller-rule-31fe07";
    private const string Host = "beagle@buildhost3:22";
    private const string Login = "ssh-login:" + Host;
    private const string LoginSecret = "SSH_PASSWORD_X";

    public enum Who
    {
        Window,
        /// <summary>A program of this user that shows no process token.</summary>
        NoToken,
        TerminalsToken,
        /// <summary>A token whose terminal has gone.</summary>
        EndedTerminalsToken,
        /// <summary>The request has no token; an earlier one on its connection had.</summary>
        TokenShownEarlier,
        /// <summary>The connection declared itself a window, and the request carries a token.</summary>
        WindowWithATerminalsToken,
    }

    private readonly TestTempDir _temp = TestTempDir.Create("secret-caller-rule");
    private readonly string _terminalId = "terminal-" + Guid.NewGuid().ToString("N");
    private readonly List<DaemonWireClient> _clients = [];
    private string _token = "";
    private Daemon _daemon = null!;
    private SecretBackupService? _backup;
    private SecretVault _vault = null!;

    public Task InitializeAsync()
    {
        _token = ProcessTokens.Issue(_terminalId);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) await client.DisposeAsync();
        if (_daemon is not null) await _daemon.DisposeAsync();
        _backup?.Dispose();
        ProcessTokens.Revoke(_terminalId);
        _temp.Dispose();
    }

    [Theory]
    [InlineData(Who.Window, true)]
    [InlineData(Who.NoToken, true)]
    [InlineData(Who.TerminalsToken, false)]
    [InlineData(Who.EndedTerminalsToken, false)]
    [InlineData(Who.TokenShownEarlier, false)]
    [InlineData(Who.WindowWithATerminalsToken, false)]
    public async Task LeasesFor_AnswersAnyoneButATerminal(Who who, bool answered)
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", "host:" + Host);
        AssertAnswered(answered, await AskAsync(who, "secret.leasesFor", new() { ["connectionKey"] = Host }));
    }

    [Theory]
    [InlineData(Who.Window, true)]
    [InlineData(Who.NoToken, true)]
    [InlineData(Who.TerminalsToken, false)]
    [InlineData(Who.EndedTerminalsToken, false)]
    [InlineData(Who.TokenShownEarlier, false)]
    [InlineData(Who.WindowWithATerminalsToken, false)]
    public async Task Credential_AnswersAnyoneButATerminal(Who who, bool answered)
    {
        await StartWithAVaultAsync();
        await PutAsync(LoginSecret, "host:" + Login);
        AssertAnswered(answered, await AskAsync(who, "secret.credential", new() { ["name"] = LoginSecret, ["keys"] = new[] { Login } }));
    }

    [Theory]
    [InlineData(Who.Window, true)]
    [InlineData(Who.NoToken, true)]
    [InlineData(Who.TerminalsToken, false)]
    [InlineData(Who.EndedTerminalsToken, false)]
    [InlineData(Who.TokenShownEarlier, false)]
    [InlineData(Who.WindowWithATerminalsToken, false)]
    public async Task RecoveryCreate_AnswersAnyoneButATerminal(Who who, bool answered)
    {
        await StartWithAVaultAsync();
        var reply = await AskAsync(who, "secret.recovery.create", []);
        if (answered) Assert.NotEmpty(reply.GetProperty("result").GetProperty("recoveryKey").GetString()!);
        else Assert.Equal("not-you", Reason(reply));
    }

    [Theory]
    [InlineData(Who.Window, null)]
    [InlineData(Who.NoToken, "not-found")]
    [InlineData(Who.TerminalsToken, "not-you")]
    [InlineData(Who.EndedTerminalsToken, "not-you")]
    [InlineData(Who.TokenShownEarlier, "not-you")]
    [InlineData(Who.WindowWithATerminalsToken, "not-you")]
    public async Task TakeStore_AnswersALocalWindowAlone(Who who, string? refusal)
    {
        Start(null);
        await _daemon.StartLocalAsync();
        var window = await ConnectAsync(Who.Window);
        var asker = await ConnectAsync(who);
        var program = await ConnectAsync(Who.NoToken);
        var store = program.Send("secret.store", new { secrets = new[] { new { name = "DEV_KEY", value = Canary } } });
        var asked = await window.WaitForNotificationAsync("secret.storeRequested");
        var id = asked.GetProperty("params").GetProperty("storeId").GetString()!;

        var reply = await RequestAsync(asker, who, "secret.takeStore", new() { ["storeId"] = id });

        if (refusal is null)
        {
            Assert.Contains(Canary, reply.GetRawText());
            window = asker; // who took it reports it
        }
        else
        {
            Assert.Equal(refusal, Reason(reply));
            Assert.DoesNotContain(Canary, reply.GetRawText());
            // The refused one took nothing: the request is still the window's to take.
            Assert.Contains(Canary, (await window.RequestAsync("secret.takeStore", new { storeId = id })).GetRawText());
        }
        await window.RequestAsync("secret.answerStore", new { storeId = id, stored = new[] { "DEV_KEY" } });
        Assert.True((await program.AwaitReplyAsync(store)).TryGetProperty("result", out _));
    }

    /// <summary>What <c>bctl secret run</c> asks in a terminal.</summary>
    [Theory]
    [InlineData(Who.Window)]
    [InlineData(Who.NoToken)]
    [InlineData(Who.TerminalsToken)]
    [InlineData(Who.EndedTerminalsToken)]
    [InlineData(Who.TokenShownEarlier)]
    [InlineData(Who.WindowWithATerminalsToken)]
    public async Task Resolve_AnswersEveryone_ATerminalToo(Who who)
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", "local");
        AssertAnswered(true, await AskAsync(who, "secret.resolve", new() { ["names"] = new[] { "DEV_KEY" } }));
    }

    [Theory]
    [InlineData(Login)]
    [InlineData("SSH-Login:" + Host)]
    [InlineData("psremote:http:beagle@winhost:5985")]
    [InlineData("mosh:" + Login)]
    [InlineData("other:name")]
    [InlineData("mosh:")]
    public async Task LeasesFor_RefusesAKeyNoSessionServerConnectsUnder(string key)
    {
        await StartWithAVaultAsync();
        await PutAsync(LoginSecret, "host:" + key);
        await PutAsync("EVERYWHERE", "hosts:*");
        var reply = await AskAsync(Who.Window, "secret.leasesFor", new() { ["connectionKey"] = key });
        Assert.Equal("bad-request", Reason(reply));
        Assert.DoesNotContain(Canary, reply.GetRawText());
    }

    [Theory]
    [InlineData("local")]
    [InlineData(Host)]
    [InlineData("corp\\beagle@buildhost3:2222")]
    [InlineData("beagle@corp.example@buildhost3:22")]
    [InlineData("beagle@::1:22")]
    [InlineData("mosh:" + Host)]
    [InlineData("Ubuntu-24.04")]
    [InlineData("default")]
    public async Task LeasesFor_AnswersForAHostsKey(string key)
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", SecretPolicy.ForHost(key));
        AssertAnswered(true, await AskAsync(Who.Window, "secret.leasesFor", new() { ["connectionKey"] = key }));
    }

    // ---- changes to the vault ------------------------------------------------------------------

    private static readonly Who[] Terminals = [Who.TerminalsToken, Who.EndedTerminalsToken, Who.TokenShownEarlier, Who.WindowWithATerminalsToken];
    private static readonly string[] AskedChanges = ["secret.store", "secret.setDelivery", "secret.backup.hook.set"];

    public static TheoryData<Who, string> EveryoneTimes(params string[] methods)
    {
        var data = new TheoryData<Who, string>();
        foreach (var who in Enum.GetValues<Who>())
            foreach (var method in methods) data.Add(who, method);
        return data;
    }

    public static TheoryData<Who, string> WindowsOwn => EveryoneTimes("secret.put", "secret.update", "secret.delete");
    public static TheoryData<Who, string> Asked => EveryoneTimes(AskedChanges);

    /// <summary>The change <paramref name="method"/> makes in these tests; <see cref="IsChanged"/> looks for it.</summary>
    private static Dictionary<string, object> ChangeOf(string method) => method switch
    {
        "secret.put" => new() { ["name"] = "DEV_KEY", ["value"] = "another-value", ["scopes"] = new[] { "local", "hosts:*" } },
        "secret.update" => new() { ["name"] = "DEV_KEY", ["scopes"] = new[] { "local", "hosts:*" } },
        "secret.delete" => new() { ["name"] = "DEV_KEY" },
        "secret.store" => new()
        {
            ["secrets"] = new[] { new { name = "DEV_KEY", value = "another-value", scopes = new[] { "local", "hosts:*" } } },
            ["replace"] = true,
        },
        "secret.setDelivery" => new() { ["names"] = new[] { "DEV_KEY" }, ["delivery"] = "auto-agents" },
        "secret.backup.hook.set" => new() { ["command"] = "upload.sh", ["secrets"] = new[] { "DEV_KEY" }, ["timeoutSeconds"] = 90 },
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
    };

    private async Task<bool> IsChangedAsync(string method)
    {
        var secret = _vault.List().SingleOrDefault(s => s.Name == "DEV_KEY");
        switch (method)
        {
            case "secret.delete": return secret is null;
            case "secret.setDelivery": return secret!.Delivery == "auto-agents";
            case "secret.backup.hook.set":
                var status = await (await ConnectAsync(Who.NoToken)).RequestAsync("secret.backup.status", new { });
                return status.GetProperty("result").TryGetProperty("hook", out var hook) && hook.ValueKind == JsonValueKind.Object;
            default: return secret!.Scopes.Contains("hosts:*");
        }
    }

    [Theory]
    [MemberData(nameof(WindowsOwn))]
    public async Task AChangeOfTheWindows_IsMadeForAnyoneButATerminal(Who who, string method)
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", "local");

        var reply = await AskAsync(who, method, ChangeOf(method));

        Assert.Equal(Terminals.Contains(who) ? "not-you" : null, Reason(reply));
        Assert.Equal(!Terminals.Contains(who), reply.TryGetProperty("result", out _));
        Assert.Equal(!Terminals.Contains(who), await IsChangedAsync(method));
    }

    /// <summary>The window, and a program that shows no token, are served at once; for a terminal the user decides, in a window.</summary>
    [Theory]
    [MemberData(nameof(Asked))]
    public async Task ATerminalsChange_IsMadeWhenTheUserSaysSo(Who who, string method)
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", "local");
        var window = await ConnectAsync(Who.Window);
        var asker = await ConnectAsync(who);
        var asks = Terminals.Contains(who);
        Assert.Equal(asks, (await RequestAsync(asker, who, "secret.status", [])).GetProperty("result").GetProperty("asksUser").GetBoolean());

        var sent = Send(asker, who, method, ChangeOf(method));
        if (asks)
        {
            var question = (await window.WaitForNotificationAsync(QuestionOf(method))).GetProperty("params");
            Assert.DoesNotContain("another-value", question.GetRawText());
            // Named by the token of a terminal that is still there; the wire has no field for "nobody".
            var named = question.TryGetProperty("processId", out var terminal) ? terminal.GetString() : null;
            Assert.Equal(who is Who.TerminalsToken or Who.WindowWithATerminalsToken ? _terminalId : null, named);
            Assert.False(await IsChangedAsync(method));
            // What the window does on the user's yes, while the terminal's request still waits.
            var storeId = question.GetProperty("storeId").GetString();
            Assert.True((await window.RequestAsync("secret.takeStore", new { storeId })).TryGetProperty("result", out _));
            Assert.True((await window.RequestAsync(method, ChangeOf(method))).TryGetProperty("result", out _));
            object told = method == "secret.store" ? new { storeId, stored = new[] { "DEV_KEY" } } : new { storeId, changed = new[] { "DEV_KEY" } };
            await window.RequestAsync("secret.answerStore", told);
        }

        var reply = await asker.AwaitReplyAsync(sent);
        Assert.True(reply.TryGetProperty("result", out _), reply.GetRawText());
        Assert.True(await IsChangedAsync(method));
    }

    [Theory]
    [MemberData(nameof(Asked))]
    public async Task ATerminalsChange_IsRefusedWithNoWindowToAsk(Who who, string method)
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", "local");
        var reply = await AskAsync(who, method, ChangeOf(method));
        Assert.Equal(Terminals.Contains(who) ? "no-window" : null, Reason(reply));
        Assert.Equal(!Terminals.Contains(who), await IsChangedAsync(method));
    }

    /// <summary>Two windows of this computer look in the same vault: the first one's answer ends the request, a no and a pass alike.</summary>
    [Theory]
    [InlineData("secret.store", "declined")]
    [InlineData("secret.setDelivery", "declined")]
    [InlineData("secret.backup.hook.set", "declined")]
    [InlineData("secret.store", "exists")]
    [InlineData("secret.setDelivery", "not-found")]
    [InlineData("secret.backup.hook.set", "failed")]
    public async Task ATerminalsChange_OneWindowsRefusalEndsIt(string method, string reason)
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", "local");
        var (first, second) = (await ConnectAsync(Who.Window), await ConnectAsync(Who.Window));
        var asker = await ConnectAsync(Who.TerminalsToken);

        var sent = Send(asker, Who.TerminalsToken, method, ChangeOf(method));
        var question = (await first.WaitForNotificationAsync(QuestionOf(method))).GetProperty("params");
        await second.WaitForNotificationAsync(QuestionOf(method));
        await first.RequestAsync("secret.answerStore", new { storeId = question.GetProperty("storeId").GetString(), reason });

        Assert.Equal(reason, Reason(await asker.AwaitReplyAsync(sent)));
        await second.WaitForNotificationAsync("secret.storeClosed");
        Assert.False(await IsChangedAsync(method));
    }

    /// <summary>What the vault refuses anyway is said at once, by the vault's own rules, and nobody is asked.</summary>
    [Fact]
    public async Task ATerminalsStore_ThatTheVaultWouldRefuse_IsNoQuestion()
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", "local");
        await ConnectAsync(Who.Window);
        var before = _vault.List().Select(s => (s.Name, string.Join(',', s.Scopes))).ToList();

        Assert.Equal("exists", Reason(await StoreAsync(new { name = "DEV_KEY", value = "v" })));
        Assert.Equal("bad-request", Reason(await StoreAsync(new { name = "OTHER", value = "v", scopes = new[] { "nowhere:x" } })));
        // The good one beside a bad one is not left behind.
        Assert.Equal("bad-request", Reason(await StoreAsync(new { name = "GOOD", value = "v" }, new { name = "not a name!", value = "v" })));
        Assert.Equal("bad-request", Reason(await AskAsync(Who.TerminalsToken, "secret.backup.hook.set", new() { ["command"] = "" })));
        Assert.Equal(before, _vault.List().Select(s => (s.Name, string.Join(',', s.Scopes))));

        Task<JsonElement> StoreAsync(params object[] secrets) => AskAsync(Who.TerminalsToken, "secret.store", new() { ["secrets"] = secrets });
    }

    /// <summary>A question belongs to the caller's connection, so a live upgrade has it asked again; a change to the vault is passed on.</summary>
    [Fact]
    public async Task ATerminalsChange_IsAskedAgainAfterALiveUpgrade()
    {
        await StartWithAVaultAsync();
        var handler = new SecretRpcHandler(_vault, new SecretLeaseCache());
        foreach (var method in AskedChanges)
        {
            Assert.Null(handler.HandoverRuleOf(new JsonRpcRequest(1, method, null)));
            var terminals = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [ProcessTokens.Param] = _token });
            Assert.Equal(HandoverRule.AskAgain, handler.HandoverRuleOf(new JsonRpcRequest(1, method, terminals)));
        }
    }

    /// <summary>What a live upgrade passes on says that its connection is a terminal's, also when the request shows no token.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestPassedOn_IsJudgedAsOnItsOwnConnection(bool terminals)
    {
        await StartWithAVaultAsync();
        await PutAsync("DEV_KEY", "local");
        var asker = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(new MemoryStream()));
        if (terminals) asker.MarkProcessCaller();
        var change = new JsonRpcRequest(1, "secret.update", JsonSerializer.SerializeToElement(ChangeOf("secret.update")));

        var outcome = await HandoverForwarder.SendAsync(_daemon.LocalSocketPath, null, asker, change, TestTimeouts.Hang);

        Assert.True(outcome.Sent);
        Assert.Equal(terminals, outcome.Reply!.IsError);
        Assert.Equal(!terminals, await IsChangedAsync("secret.update"));
    }

    /// <summary>A store that names no aliases keeps those of the secret it replaces.</summary>
    [Fact]
    public async Task AStore_KeepsTheAliasesItDoesNotName()
    {
        await StartWithAVaultAsync();
        _vault.Put("DEV_KEY", Canary, ["DEV_ALIAS"], null, null, ["local"]);
        await StoreAsync(new { name = "DEV_KEY", value = "v2" });
        Assert.Equal(["DEV_ALIAS"], _vault.Get("DEV_KEY")!.Aliases);
        await StoreAsync(new { name = "DEV_KEY", value = "v3", aliases = new[] { "OTHER_ALIAS" } });
        Assert.Equal(["OTHER_ALIAS"], _vault.Get("DEV_KEY")!.Aliases);

        async Task StoreAsync(object secret)
        {
            var reply = await AskAsync(Who.NoToken, "secret.store", new() { ["secrets"] = new[] { secret }, ["replace"] = true });
            Assert.True(reply.TryGetProperty("result", out _), reply.GetRawText());
        }
    }

    private static string QuestionOf(string method) => method switch
    {
        "secret.store" => "secret.storeRequested",
        "secret.setDelivery" => "secret.deliveryRequested",
        _ => "secret.hookRequested",
    };

    // ---- the daemon and its callers ------------------------------------------------------------

    private void Start(SecretVault? vault)
    {
        _daemon = IsolatedDaemon.Create();
        var cache = new SecretLeaseCache();
        _backup = vault is null ? null
            : new SecretBackupService(vault, Path.Combine(_temp.Path, "vault"), "test", "PC-A", cache, Path.Combine(_temp.Path, "hook.log"));
        _daemon.UseSecretsForTests(clients => new SecretRpcHandler(vault, cache, clients: clients, backup: _backup));
    }

    private async Task StartWithAVaultAsync()
    {
        _vault = SecretVault.Open(Path.Combine(_temp.Path, "vault"), new OwnerOnlyFileKeyProtector());
        Start(_vault);
        await _daemon.StartLocalAsync();
    }

    private async Task PutAsync(string name, string scope)
    {
        var client = await ConnectAsync(Who.NoToken);
        var put = await client.RequestAsync("secret.put", new { name, value = Canary, scopes = new[] { scope } });
        Assert.False(put.TryGetProperty("error", out var error), error.ToString());
    }

    private async Task<DaemonWireClient> ConnectAsync(Who who)
    {
        var client = await DaemonWireClient.ConnectSocketAsync(_daemon.LocalSocketPath);
        _clients.Add(client);
        object? declares = who switch
        {
            Who.Window or Who.WindowWithATerminalsToken => new { window = true },
            Who.TokenShownEarlier => new { window = true, callerToken = _token },
            _ => null,
        };
        if (declares is not null) await client.RequestAsync("surface.list", declares);
        return client;
    }

    private async Task<JsonElement> AskAsync(Who who, string method, Dictionary<string, object> args) =>
        await RequestAsync(await ConnectAsync(who), who, method, args);

    private Task<JsonElement> RequestAsync(DaemonWireClient client, Who who, string method, Dictionary<string, object> args) =>
        client.AwaitReplyAsync(Send(client, who, method, args));

    /// <summary>Sends it without waiting for the reply; the result is for <c>AwaitReplyAsync</c>.</summary>
    private int Send(DaemonWireClient client, Who who, string method, Dictionary<string, object> args)
    {
        if (who is Who.EndedTerminalsToken) ProcessTokens.Revoke(_terminalId);
        if (who is Who.TerminalsToken or Who.EndedTerminalsToken or Who.WindowWithATerminalsToken) args[ProcessTokens.Param] = _token;
        return client.Send(method, args);
    }

    private static void AssertAnswered(bool answered, JsonElement reply)
    {
        if (answered)
        {
            Assert.Contains(Canary, reply.GetRawText());
            return;
        }
        Assert.Equal("not-you", Reason(reply));
        Assert.DoesNotContain(Canary, reply.GetRawText());
    }

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r) ? r.GetString() : null;
}
