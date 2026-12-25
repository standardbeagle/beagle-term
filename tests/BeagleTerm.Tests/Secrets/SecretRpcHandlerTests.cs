using BeagleTerm.Secrets;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// <c>secret.*</c> over the wire. The canary rule (SPEC §9): the value appears in exactly one reply —
/// <c>secret.leasesFor</c>'s — and in no other reply, error, or the local daemon's own status.
/// </summary>
public sealed class SecretRpcHandlerTests : IAsyncDisposable
{
    private const string Canary = "canary-value-55aa77bb99cc";
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly TestTempDir _dirTemp = TestTempDir.Create("secret-rpc-tests");
    private string _dir => _dirTemp.Path;
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private long _id;

    public SecretRpcHandlerTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        _dirTemp.Dispose();
    }

    private async Task<JsonElement> Call(SecretRpcHandler handler, string method, object args)
    {
        var start = _output.Length;
        await handler.HandleAsync(method, _client,
            new JsonRpcRequest(++_id, method, JsonSerializer.SerializeToElement(args)), CancellationToken.None).WaitAsync(Bound);
        var text = Encoding.UTF8.GetString(_output.ToArray(), (int)start, (int)(_output.Length - start)).Trim();
        return JsonDocument.Parse(text.Split('\n')[^1]).RootElement.Clone();
    }

    /// <summary>Two windows change the vault at once: the slower one had read it before the deletion and put the secret back on this computer.</summary>
    [Fact]
    public async Task ASecretDeletedWhileAnotherChangeIsLent_StaysDeleted()
    {
        var cache = new SecretLeaseCache();
        var vault = SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector());
        var handler = new SecretRpcHandler(vault, cache);
        await Call(handler, "secret.put", new { name = "DEV_KEY", value = Canary, scopes = new[] { "local" } });
        Assert.True(cache.AutoEnvironment().ContainsKey("DEV_KEY"));

        await using var other = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });
        var deleting = new Thread(() => handler.HandleAsync("secret.delete", other,
            new JsonRpcRequest(1L, "secret.delete", JsonSerializer.SerializeToElement(new { name = "DEV_KEY" })), CancellationToken.None)
            .GetAwaiter().GetResult()) { IsBackground = true };
        handler.LendingForTest = () =>
        {
            handler.LendingForTest = null;
            deleting.Start();
            // It has been deleted, and its own lending is over or waits for this one.
            Assert.True(SpinWait.SpinUntil(() => vault.List().Count == 0
                && (!deleting.IsAlive || (deleting.ThreadState & ThreadState.WaitSleepJoin) != 0), Bound));
        };
        await Call(handler, "secret.update", new { name = "DEV_KEY", description = "d" });
        Assert.True(deleting.Join(Bound));

        Assert.False(cache.AutoEnvironment().ContainsKey("DEV_KEY"));
    }

    [Fact]
    public async Task Value_LeavesOnlyBy_LeasesFor()
    {
        var cache = new SecretLeaseCache();
        var vault = SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector());
        var handler = new SecretRpcHandler(vault, cache);

        var put = await Call(handler, "secret.put", new { name = "DEV_KEY", value = Canary, scopes = new[] { "local", "hosts:*" } });
        var list = await Call(handler, "secret.list", new { });
        var status = await Call(handler, "secret.status", new { });
        var update = await Call(handler, "secret.update", new { name = "DEV_KEY", description = "d" });
        foreach (var reply in new[] { put, list, status, update })
        {
            Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
            Assert.DoesNotContain(Canary, reply.GetRawText());
        }

        // The local daemon lent itself its own `local` secrets as the vault changed.
        Assert.Equal(Canary, cache.AutoEnvironment()["DEV_KEY"]);

        var leases = await Call(handler, "secret.leasesFor", new { connectionKey = "beagle@buildhost3:22" });
        var lease = Assert.Single(leases.GetProperty("result").GetProperty("leases").EnumerateArray().ToList());
        Assert.Equal(Canary, lease.GetProperty("value").GetString());

        await Call(handler, "secret.delete", new { name = "DEV_KEY" });
        Assert.Empty(cache.AutoEnvironment());
    }

    [Fact]
    public async Task ALoginCredential_IsGivenOnlyForItsOwnLogin_AndNeverLentToAHost()
    {
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector()), cache);
        const string login = "ssh-login:beagle@buildhost3:22";
        var put = await Call(handler, "secret.put", new
        {
            name = "SSH_PASSWORD_BEAGLE_BUILDHOST3_22_ABC123", value = Canary, delivery = "on-request",
            scopes = new[] { "host:" + login },
        });
        Assert.False(put.TryGetProperty("error", out _), put.ToString());
        var everywhere = await Call(handler, "secret.put", new { name = "EVERYWHERE", value = "x-value-for-all", scopes = new[] { "hosts:*" } });
        Assert.False(everywhere.TryGetProperty("error", out _), everywhere.ToString());

        var given = await Call(handler, "secret.credential", new { name = "SSH_PASSWORD_BEAGLE_BUILDHOST3_22_ABC123", keys = new[] { login } });
        Assert.True(given.TryGetProperty("result", out _), given.ToString());
        Assert.Equal(Canary, given.GetProperty("result").GetProperty("value").GetString());

        // Another login, or a secret reaching it only through hosts:*, gets nothing.
        var other = await Call(handler, "secret.credential", new { name = "SSH_PASSWORD_BEAGLE_BUILDHOST3_22_ABC123", keys = new[] { "ssh-login:root@buildhost3:22" } });
        Assert.Equal(JsonValueKind.Null, other.GetProperty("result").GetProperty("value").ValueKind);
        var wildcard = await Call(handler, "secret.credential", new { name = "EVERYWHERE", keys = new[] { login } });
        Assert.Equal(JsonValueKind.Null, wildcard.GetProperty("result").GetProperty("value").ValueKind);

        // The host it logs in to is never lent it: its connection key is not the login identity.
        var leases = await Call(handler, "secret.leasesFor", new { connectionKey = "beagle@buildhost3:22" });
        Assert.DoesNotContain(Canary, leases.GetRawText());
        Assert.DoesNotContain(Canary, cache.AutoEnvironment().Values);
    }

    [Fact]
    public async Task ALoginCredential_IsNeverGivenToATerminal()
    {
        var handler = new SecretRpcHandler(SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector()), new SecretLeaseCache());
        const string login = "ssh-login:beagle@buildhost3:22";
        var put = await Call(handler, "secret.put", new { name = "SSH_PASSWORD_X", value = Canary, scopes = new[] { "host:" + login } });
        Assert.False(put.TryGetProperty("error", out _), put.ToString());
        var token = ProcessTokens.Issue("proc-under-test");
        try
        {
            var reply = await Call(handler, "secret.credential", new { name = "SSH_PASSWORD_X", keys = new[] { login }, callerToken = token });
            Assert.Equal("not-you", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
            Assert.DoesNotContain(Canary, reply.GetRawText());
        }
        finally { ProcessTokens.Revoke("proc-under-test"); }
    }

    [Fact]
    public async Task BadInput_IsRefused_WithoutEchoingIt()
    {
        var handler = new SecretRpcHandler(SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector()), new SecretLeaseCache());
        var reply = await Call(handler, "secret.put", new { name = "bad name", value = Canary });
        Assert.Equal("bad-request", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain(Canary, reply.GetRawText());
    }

    [Fact]
    public async Task RemoteDaemon_HasNoVault_ButHoldsLeasesUntilRevoked()
    {
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(null, cache);

        var list = await Call(handler, "secret.list", new { });
        Assert.Equal("no-vault", list.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var lease = await Call(handler, "secret.lease", new
        {
            leases = new[] { new { name = "DEV_KEY", envName = "DEV_KEY", value = Canary, delivery = "auto" } },
            replace = true,
        });
        Assert.DoesNotContain(Canary, lease.GetRawText());
        Assert.Equal(Canary, cache.AutoEnvironment()["DEV_KEY"]);

        var status = await Call(handler, "secret.status", new { });
        Assert.DoesNotContain(Canary, status.GetRawText());
        Assert.Equal("DEV_KEY", status.GetProperty("result").GetProperty("held")[0].GetProperty("name").GetString());

        await Call(handler, "secret.revoke", new { all = true });
        Assert.Empty(cache.AutoEnvironment());
    }

    [Fact]
    public async Task Resolve_ReturnsHeldValues_ByNameOrVariable_AndListsWhatIsNotHeld()
    {
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(null, cache);
        await Call(handler, "secret.lease", new
        {
            leases = new object[]
            {
                new { name = "DEV_KEY", envName = "OPENAI_API_KEY", value = Canary, delivery = "on-request" },
                new { name = "OTHER", value = "other-value-123456" },
            },
        });

        var reply = (await Call(handler, "secret.resolve", new { names = new[] { "OPENAI_API_KEY", "NOPE" } })).GetProperty("result");
        var value = Assert.Single(reply.GetProperty("values").EnumerateArray().ToList());
        Assert.Equal("DEV_KEY", value.GetProperty("name").GetString());
        Assert.Equal(Canary, value.GetProperty("value").GetString());
        Assert.Equal(["NOPE"], reply.GetProperty("missing").EnumerateArray().Select(e => e.GetString()));

        var all = (await Call(handler, "secret.resolve", new { })).GetProperty("result");
        Assert.Equal(2, all.GetProperty("values").GetArrayLength());
    }

    [Fact]
    public async Task Lease_AskingToOutliveTheCap_IsClamped()
    {
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(null, cache);
        await Call(handler, "secret.lease", new
        {
            leases = new[] { new { name = "K", value = Canary, expiresAt = DateTimeOffset.UtcNow.AddYears(5).ToString("O") } },
        });
        Assert.True(Assert.Single(cache.Snapshot()).ExpiresAt <= DateTimeOffset.UtcNow + SecretRpcHandler.MaxLeaseLifetime);
    }
}
