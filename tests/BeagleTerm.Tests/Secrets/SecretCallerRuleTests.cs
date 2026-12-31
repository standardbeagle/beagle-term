using System.Text.Json;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// Who a session server answers with a secret's value, over its socket, for each method that has one in its reply
/// (docs/design/secrets/SPEC.md §4.1, "Who is answered with a value").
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
        Start(SecretVault.Open(Path.Combine(_temp.Path, "vault"), new OwnerOnlyFileKeyProtector()));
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

    private Task<JsonElement> RequestAsync(DaemonWireClient client, Who who, string method, Dictionary<string, object> args)
    {
        if (who is Who.EndedTerminalsToken) ProcessTokens.Revoke(_terminalId);
        if (who is Who.TerminalsToken or Who.EndedTerminalsToken or Who.WindowWithATerminalsToken) args[ProcessTokens.Param] = _token;
        return client.RequestAsync(method, args);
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
