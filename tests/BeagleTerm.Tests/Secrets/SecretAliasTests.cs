using BeagleTerm.Secrets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Secrets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// A secret's aliases: it is set as its own name and as every alias; a lookup takes either; two held
/// secrets that would set one variable are never resolved by picking one; and a vault from before
/// aliases (one <c>envName</c>) migrates without losing the variable it used to set. The canary rule
/// holds throughout: no value appears in an error, a status or a list.
/// </summary>
public sealed class SecretAliasTests : IAsyncDisposable
{
    private const string Canary = "canary-alias-31415926535";
    private const string Other = "canary-other-27182818284";
    private static readonly DateTimeOffset Later = DateTimeOffset.MaxValue;

    private readonly TestTempDir _dirTemp = TestTempDir.Create("secret-alias-tes");
    private string _dir => _dirTemp.Path;
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private long _id;

    public SecretAliasTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        _dirTemp.Dispose();
    }

    private string VaultPath => Path.Combine(_dir, "vault.json");

    private SecretVault Open(Func<byte[], byte[]>? filter = null) =>
        SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector(), migrationWriteFilter: filter);

    private async Task<JsonElement> Call(SecretRpcHandler handler, string method, object args)
    {
        var start = _output.Length;
        await handler.HandleAsync(method, _client,
            new JsonRpcRequest(++_id, method, JsonSerializer.SerializeToElement(args)), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        var text = Encoding.UTF8.GetString(_output.ToArray(), (int)start, (int)(_output.Length - start)).Trim();
        return JsonDocument.Parse(text.Split('\n')[^1]).RootElement.Clone();
    }

    private static SecretLease Lease(string name, string[] aliases, string value, string delivery = SecretDelivery.Auto) =>
        new(name, aliases, value, delivery, Later);

    // --- delivery -------------------------------------------------------------------------------

    /// <summary>
    /// A server that starts anew holds nothing, and says so: output with secrets in it is not read before each can be
    /// replaced, or the window has said that it is not coming. One the user is still being asked about is.
    /// </summary>
    [Fact]
    public async Task OutputWaits_UntilEachOfItsSecretsIsHeldOrSettled()
    {
        var cache = new SecretLeaseCache();
        SecretLease Of(string name) => new(name, [], "value-of-" + name, SecretDelivery.Auto, DateTimeOffset.MaxValue);
        Assert.True(cache.CanReplaceAsync([], default).IsCompletedSuccessfully);
        var ready = cache.CanReplaceAsync(["A", "B"], default);
        cache.Lease([Of("A")], replace: false); // one of them, and not said to be all there is
        Assert.False(cache.CanReplaceAsync(["B"], default).IsCompleted);
        cache.Lease([Of("A")], replace: true, awaited: ["B"]);
        Assert.False(cache.CanReplaceAsync(["B"], default).IsCompleted);
        Assert.False(ready.IsCompleted);
        cache.Lease([Of("A")], replace: true);
        await ready.WaitAsync(BeagleTerm.Tests.Helpers.TestTimeouts.Hang);

        using var stop = new CancellationTokenSource();
        var never = new SecretLeaseCache().CanReplaceAsync(["A"], stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => never.WaitAsync(BeagleTerm.Tests.Helpers.TestTimeouts.Hang));
    }

    [Fact]
    public void Delivery_SetsTheName_AndEveryAlias()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([Lease("ANTHROPIC_API_KEY", ["CLAUDE_API_KEY", "ANTHROPIC_KEY"], Canary)], replace: true);

        var env = PtyEnvironment.Build(80, 24, parent: new System.Collections.Hashtable(), secrets: cache);
        Assert.Equal(Canary, env["ANTHROPIC_API_KEY"]);
        Assert.Equal(Canary, env["CLAUDE_API_KEY"]);
        Assert.Equal(Canary, env["ANTHROPIC_KEY"]);
        Assert.Empty(cache.Conflicts);
    }

    [Fact]
    public async Task RunWithSecrets_GetsTheNameAndEveryAlias_ForWhatBctlSets()
    {
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(null, cache);
        cache.Lease([Lease("ANTHROPIC_API_KEY", ["CLAUDE_API_KEY"], Canary, SecretDelivery.OnRequest)], replace: true);

        var reply = (await Call(handler, "secret.resolve", new { names = new[] { "CLAUDE_API_KEY" } })).GetProperty("result");
        var value = Assert.Single(reply.GetProperty("values").EnumerateArray().ToList());
        Assert.Equal("ANTHROPIC_API_KEY", value.GetProperty("name").GetString());
        Assert.Equal(["ANTHROPIC_API_KEY", "CLAUDE_API_KEY"], value.GetProperty("variables").EnumerateArray().Select(e => e.GetString()));
        // A bctl from before aliases sets envName only: it is the variable it always set.
        Assert.Equal("CLAUDE_API_KEY", value.GetProperty("envName").GetString());
    }

    // --- lookup ---------------------------------------------------------------------------------

    [Fact]
    public void Lookup_ByAnAlias_FindsTheSecret_AndANameBeatsAnotherSecretsAlias()
    {
        var held = new[]
        {
            Lease("ANTHROPIC_API_KEY", ["CLAUDE_API_KEY"], Canary),
            Lease("CLAUDE_API_KEY_OLD", ["LEGACY"], Other),
        };
        Assert.Equal("ANTHROPIC_API_KEY", SecretVariables.Find(held, "CLAUDE_API_KEY").Lease?.Name);
        Assert.Equal("ANTHROPIC_API_KEY", SecretVariables.Find(held, "ANTHROPIC_API_KEY").Lease?.Name);
        Assert.Null(SecretVariables.Find(held, "NOPE").Lease);

        // A secret's name is its identity: another listing it as an alias does not make the name ambiguous.
        var shadowed = new[] { Lease("X_KEY", [], Canary), Lease("Y_KEY", ["X_KEY"], Other) };
        var (lease, conflict) = SecretVariables.Find(shadowed, "X_KEY");
        Assert.Equal("X_KEY", lease?.Name);
        Assert.Null(conflict);
    }

    // --- conflicts at the point of use ------------------------------------------------------------

    [Fact]
    public void TwoHeldSecrets_SettingOneVariable_SetItAsNeither_AndSaySo()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([
            Lease("OPENAI_KEY", ["OPENAI_API_KEY"], Canary),
            Lease("OPENAI_API_KEY", [], Other),
        ], replace: true);

        var env = cache.AutoEnvironment();
        Assert.False(env.ContainsKey("OPENAI_API_KEY"), "a contested variable must not be silently given one value");
        Assert.Equal(Canary, env["OPENAI_KEY"]);
        var c = Assert.Single(cache.Conflicts);
        Assert.Equal("OPENAI_API_KEY", c.Variable);
        Assert.Equal(["OPENAI_API_KEY", "OPENAI_KEY"], new[] { c.Secret, c.Other }.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Canary, c.Message);
        Assert.DoesNotContain(Other, c.Message);
    }

    [Fact]
    public async Task Resolve_OfTwoSecretsSettingOneVariable_IsAnError_NamingBoth_AndNoValue()
    {
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(null, cache);
        cache.Lease([
            Lease("ANTHROPIC_API_KEY", ["CLAUDE_API_KEY"], Canary),
            Lease("CLAUDE_TOKEN", ["CLAUDE_API_KEY"], Other),
        ], replace: true);

        foreach (var args in new object[]
                 {
                     new { names = new[] { "ANTHROPIC_API_KEY", "CLAUDE_TOKEN" } }, // two secrets, one variable
                     new { names = new[] { "CLAUDE_API_KEY" } },                     // an alias two secrets share
                     new { },                                                         // everything held
                 })
        {
            var reply = await Call(handler, "secret.resolve", args);
            var error = reply.GetProperty("error");
            Assert.Equal("secret-conflict", error.GetProperty("data").GetProperty("reason").GetString());
            var message = error.GetProperty("message").GetString()!;
            Assert.Contains("ANTHROPIC_API_KEY", message);
            Assert.Contains("CLAUDE_TOKEN", message);
            Assert.Contains("CLAUDE_API_KEY", message);
            Assert.DoesNotContain(Canary, reply.GetRawText());
            Assert.DoesNotContain(Other, reply.GetRawText());
        }

        // Each alone is fine.
        var one = await Call(handler, "secret.resolve", new { names = new[] { "ANTHROPIC_API_KEY" } });
        Assert.False(one.TryGetProperty("error", out _));

        var status = (await Call(handler, "secret.status", new { })).GetProperty("result");
        var conflict = Assert.Single(status.GetProperty("conflicts").EnumerateArray().ToList());
        Assert.Equal("CLAUDE_API_KEY", conflict.GetProperty("variable").GetString());
        Assert.DoesNotContain(Canary, status.GetRawText());
    }

    // --- save-time validation ---------------------------------------------------------------------

    [Fact]
    public void Save_RefusesAnAlias_ThatIsAnotherSecretsNameOrAlias_OnASharedHost()
    {
        var vault = Open();
        vault.Put("ANTHROPIC_API_KEY", Canary, aliases: ["CLAUDE_API_KEY"], scopes: ["local", "hosts:*"]);

        var byAlias = Assert.Throws<ArgumentException>(() =>
            vault.Put("OTHER_KEY", Other, aliases: ["CLAUDE_API_KEY"], scopes: ["host:beagle@build:22"]));
        Assert.Contains("ANTHROPIC_API_KEY", byAlias.Message);
        Assert.Contains("OTHER_KEY", byAlias.Message);
        Assert.Contains("CLAUDE_API_KEY", byAlias.Message);
        Assert.DoesNotContain(Other, byAlias.Message);

        var byName = Assert.Throws<ArgumentException>(() => vault.Put("OTHER_KEY", Other, aliases: ["ANTHROPIC_API_KEY"], scopes: ["local"]));
        Assert.Contains("ANTHROPIC_API_KEY", byName.Message);

        // A new secret named like another's alias is the same collision from the other side.
        Assert.Throws<ArgumentException>(() => vault.Put("CLAUDE_API_KEY", Other, scopes: ["local"]));

        Assert.Equal(["ANTHROPIC_API_KEY"], vault.List().Select(m => m.Name));
    }

    [Fact]
    public void Save_AllowsTheSameAlias_WhereNoHostGetsBoth()
    {
        var vault = Open();
        vault.Put("WORK_KEY", Canary, aliases: ["API_KEY"], scopes: ["host:me@work:22"]);
        vault.Put("HOME_KEY", Other, aliases: ["API_KEY"], scopes: ["local", "host:me@home:22"]);
        Assert.Equal(2, vault.List().Count);
        Assert.Empty(vault.Conflicts());

        // Widening one to every remote host would hand both to me@work: refused, and nothing changes.
        var before = File.ReadAllBytes(VaultPath);
        Assert.Throws<ArgumentException>(() => vault.Update("HOME_KEY", scopes: ["local", "hosts:*"]));
        Assert.Equal(before, File.ReadAllBytes(VaultPath));
        Assert.Equal(["local", "host:me@home:22"], vault.Get("HOME_KEY")!.Scopes);
    }

    [Fact]
    public void Aliases_AreNormalised_AndBounded()
    {
        Assert.Equal(["B", "C"], SecretVariables.Normalize("A", ["B", "A", "C", "B"]));
        Assert.Throws<ArgumentException>(() => SecretVariables.Normalize("A", ["not valid"]));
        Assert.Throws<ArgumentException>(() =>
            SecretVariables.Normalize("A", Enumerable.Range(0, SecretVariables.MaxAliases + 1).Select(i => $"V{i}")));
        Assert.Equal(SecretVariables.MaxAliases,
            SecretVariables.Normalize("A", Enumerable.Range(0, SecretVariables.MaxAliases).Select(i => $"V{i}")).Count);
    }

    [Theory]
    [InlineData(new[] { "local" }, new[] { "local", "hosts:*" }, true)]
    [InlineData(new[] { "local" }, new[] { "hosts:*" }, false)]
    [InlineData(new[] { "hosts:*" }, new[] { "host:a@b:22" }, true)]
    [InlineData(new[] { "host:A@B:22" }, new[] { "host:a@b:22" }, true)]
    [InlineData(new[] { "host:a@b:22" }, new[] { "host:a@c:22" }, false)]
    public void ScopesOverlap_WhereSomeHostGetsBoth(string[] a, string[] b, bool overlap)
    {
        Assert.Equal(overlap, SecretPolicy.Overlaps(a, b));
        Assert.Equal(overlap, SecretPolicy.Overlaps(b, a));
    }

    // --- migration of a format 1 vault ------------------------------------------------------------

    /// <summary>
    /// A version 1 vault holding <c>DEV_KEY</c> (set as OPENAI_API_KEY) and <c>PLAIN</c> (set as its name):
    /// made by sealing with this build and rewriting the file in the old shape — the ciphertext does
    /// not change, its associated data is the name.
    /// </summary>
    private byte[] WriteFormat1Vault()
    {
        var v = Open();
        v.Put("DEV_KEY", Canary, scopes: ["local", "hosts:*"]);
        v.Put("PLAIN", Other, scopes: ["local"]);
        var json = JsonNode.Parse(File.ReadAllText(VaultPath))!;
        json["version"] = 1;
        foreach (var s in json["secrets"]!.AsArray())
        {
            var name = s!["name"]!.GetValue<string>();
            s.AsObject().Remove("aliases");
            s["envName"] = name == "DEV_KEY" ? "OPENAI_API_KEY" : name;
        }
        var bytes = Encoding.UTF8.GetBytes(json.ToJsonString());
        File.WriteAllBytes(VaultPath, bytes);
        return bytes;
    }

    [Fact]
    public void Migration_TurnsAnEnvName_IntoAnAlias_AndRewritesTheFileOnce()
    {
        WriteFormat1Vault();

        var vault = Open();
        Assert.Equal(SecretVault.MigrationOutcome.Migrated, vault.Migration);
        Assert.Equal(["OPENAI_API_KEY"], vault.Get("DEV_KEY")!.Aliases);
        Assert.Empty(vault.Get("PLAIN")!.Aliases);

        var file = JsonNode.Parse(File.ReadAllText(VaultPath))!;
        Assert.Equal(SecretVault.FormatVersion, file["version"]!.GetValue<int>());
        Assert.All(file["secrets"]!.AsArray(), s => Assert.Null(s!["envName"]));
        Assert.DoesNotContain(Canary, File.ReadAllText(VaultPath));
        Assert.False(File.Exists(VaultPath + ".tmp"));

        // Nothing breaks: the old variable is still set, and the name now is too.
        var lease = vault.LeasesFor("local", Later).Single(l => l.Name == "DEV_KEY");
        Assert.Equal(Canary, lease.Value);
        Assert.Equal(["DEV_KEY", "OPENAI_API_KEY"], lease.Variables);

        Assert.Equal(SecretVault.MigrationOutcome.None, Open().Migration);
    }

    [Fact]
    public void Migration_ThatWritesSomethingElse_RollsBack_ToTheOriginalBytes()
    {
        var original = WriteFormat1Vault();

        // The write "succeeds" but the file that lands is not the migrated vault: verify catches it.
        var vault = Open(bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("OPENAI_API_KEY", "SOMETHING_ELSE")));
        Assert.Equal(SecretVault.MigrationOutcome.RolledBack, vault.Migration);
        Assert.Equal(original, File.ReadAllBytes(VaultPath));
        Assert.False(File.Exists(VaultPath + ".tmp"));
        // The vault still works, read the old way.
        Assert.Equal(["OPENAI_API_KEY"], vault.Get("DEV_KEY")!.Aliases);
        Assert.Equal(Canary, vault.LeasesFor("local", Later).Single(l => l.Name == "DEV_KEY").Value);

        // The next save writes format 2 (the lease above recorded its last use), so there is nothing
        // left to migrate.
        Assert.Equal(SecretVault.FormatVersion, JsonNode.Parse(File.ReadAllText(VaultPath))!["version"]!.GetValue<int>());
        Assert.Equal(SecretVault.MigrationOutcome.None, Open().Migration);
    }

    [Fact]
    public void Migration_WhoseWriteFails_LeavesTheOriginalFile()
    {
        var original = WriteFormat1Vault();
        var vault = Open(_ => throw new IOException("disk full"));
        Assert.Equal(SecretVault.MigrationOutcome.RolledBack, vault.Migration);
        Assert.Equal(original, File.ReadAllBytes(VaultPath));
        Assert.Equal(2, vault.List().Count);
        // Nothing saved since: the next open tries again.
        Assert.Equal(SecretVault.MigrationOutcome.Migrated, Open().Migration);
    }

    [Fact]
    public void Migration_OfAnEnvNameThatIsAnotherSecretsName_KeepsBoth_AndReportsTheConflict()
    {
        // Before aliases, OPENAI_KEY was set as OPENAI_API_KEY, the name of another secret: two values
        // fought over one variable. Migration keeps everything and says so rather than picking.
        var v = Open();
        v.Put("OPENAI_KEY", Canary, scopes: ["local"]);
        v.Put("OPENAI_API_KEY", Other, scopes: ["local"]);
        var json = JsonNode.Parse(File.ReadAllText(VaultPath))!;
        json["version"] = 1;
        foreach (var s in json["secrets"]!.AsArray())
        {
            s!.AsObject().Remove("aliases");
            s["envName"] = "OPENAI_API_KEY";
        }
        File.WriteAllText(VaultPath, json.ToJsonString());

        var vault = Open();
        Assert.Equal(SecretVault.MigrationOutcome.Migrated, vault.Migration);
        var c = Assert.Single(vault.Conflicts());
        Assert.Equal("OPENAI_API_KEY", c.Variable);
        // A change that does not create a NEW collision is not blocked by the old one...
        vault.Update("OPENAI_KEY", description: "still editable");
        vault.Update("OPENAI_API_KEY", description: "this one too");
        // ...but one that adds another is.
        Assert.Throws<ArgumentException>(() => vault.Update("OPENAI_API_KEY", aliases: ["OPENAI_KEY"]));
    }

    // --- an older client's envName ------------------------------------------------------------------

    [Fact]
    public async Task LegacyEnvName_OnInput_IsOneAlias_AndListsCarryBothShapes()
    {
        var cache = new SecretLeaseCache();
        var handler = new SecretRpcHandler(Open(), cache);

        var put = await Call(handler, "secret.put", new { name = "DEV_KEY", value = Canary, envName = "OPENAI_API_KEY", scopes = new[] { "local", "hosts:*" } });
        var secret = put.GetProperty("result").GetProperty("secret");
        Assert.Equal(["OPENAI_API_KEY"], secret.GetProperty("aliases").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("DEV_KEY", secret.GetProperty("envName").GetString());

        // An older GUI saving the form sends envName = name: no change. A new one is added, never a replace.
        await Call(handler, "secret.update", new { name = "DEV_KEY", envName = "DEV_KEY" });
        var updated = (await Call(handler, "secret.update", new { name = "DEV_KEY", envName = "OPENAI_KEY" }))
            .GetProperty("result").GetProperty("secret");
        Assert.Equal(["OPENAI_API_KEY", "OPENAI_KEY"], updated.GetProperty("aliases").EnumerateArray().Select(e => e.GetString()));

        // `aliases` replaces the list.
        var replaced = (await Call(handler, "secret.update", new { name = "DEV_KEY", aliases = new[] { "CLAUDE_API_KEY" } }))
            .GetProperty("result").GetProperty("secret");
        Assert.Equal(["CLAUDE_API_KEY"], replaced.GetProperty("aliases").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(Canary, cache.AutoEnvironment()["CLAUDE_API_KEY"]);
        Assert.Equal(Canary, cache.AutoEnvironment()["DEV_KEY"]);
        Assert.False(cache.AutoEnvironment().ContainsKey("OPENAI_API_KEY"));

        // A lease names its aliases, and an envName an older host daemon sets.
        var lease = (await Call(handler, "secret.leasesFor", new { connectionKey = "beagle@buildhost3:22" }))
            .GetProperty("result").GetProperty("leases")[0];
        Assert.Equal(["CLAUDE_API_KEY"], lease.GetProperty("aliases").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("CLAUDE_API_KEY", lease.GetProperty("envName").GetString());

        var bad = await Call(handler, "secret.update", new { name = "DEV_KEY", aliases = new[] { "not valid" } });
        Assert.Equal("bad-request", bad.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task LegacyEnvName_InALease_OrAStore_IsOneAlias()
    {
        var cache = new SecretLeaseCache();
        var host = new SecretRpcHandler(null, cache);
        await Call(host, "secret.lease", new
        {
            leases = new[] { new { name = "DEV_KEY", envName = "OPENAI_API_KEY", value = Canary, delivery = "auto" } },
            replace = true,
        });
        Assert.Equal(Canary, cache.AutoEnvironment()["OPENAI_API_KEY"]);
        Assert.Equal(Canary, cache.AutoEnvironment()["DEV_KEY"]);

        var vault = Open();
        var local = new SecretRpcHandler(vault, new SecretLeaseCache());
        var stored = await Call(local, "secret.store", new
        {
            secrets = new object[]
            {
                new { name = "GH", value = Canary, envName = "GH_TOKEN" },                              // an old bctl's --env
                new { name = "CLAUDE", value = Other, aliases = new[] { "CLAUDE_API_KEY", "CLAUDE" } }, // its own name is dropped
            },
        });
        Assert.False(stored.TryGetProperty("error", out _), stored.ToString());
        Assert.Equal(["GH_TOKEN"], vault.Get("GH")!.Aliases);
        Assert.Equal(["CLAUDE_API_KEY"], vault.Get("CLAUDE")!.Aliases);
    }
}

/// <summary>
/// The session runspace's view of aliases (the <c>secret:</c> drive and <c>Get-BeagleSecret</c>), through
/// the process-wide lookups the daemon installs — so serial with everything else that installs them.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class SessionSecretAliasTests : IDisposable
{
    private const string Canary = "canary-alias-session-1618033";
    private readonly Func<(long, IReadOnlyList<HeldSessionSecret>)>? _previous = SessionSecretSource.Current;

    public void Dispose()
    {
        SessionSecretSource.Current = _previous;
        SecretService.Resolver = null;
        SecretService.Lister = null;
    }

    [Fact]
    public void TheDrive_FindsASecretByAlias_AndHoldsNoContestedVariable()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([
            new SecretLease("ANTHROPIC_API_KEY", ["CLAUDE_API_KEY", "SHARED"], Canary, SecretDelivery.Auto, DateTimeOffset.MaxValue),
            new SecretLease("OTHER", ["SHARED"], "canary-other-session-99", SecretDelivery.Auto, DateTimeOffset.MaxValue),
        ], replace: true);
        SecretRpcHandler.InstallRunspaceLookup(cache);

        Assert.Equal("ANTHROPIC_API_KEY", SessionSecretSource.Find("CLAUDE_API_KEY")?.Name);
        Assert.Equal(Canary, SessionSecretSource.Find("ANTHROPIC_API_KEY")?.Value);
        Assert.Null(SessionSecretSource.Find("SHARED"));
        var held = SessionSecretSource.Current!().Held.Single(s => s.Name == "ANTHROPIC_API_KEY");
        Assert.Equal(["ANTHROPIC_API_KEY", "CLAUDE_API_KEY"], held.Variables);

        var service = new SecretService();
        Assert.Equal(Canary, service.GetValue("CLAUDE_API_KEY"));
        var conflict = Assert.Throws<InvalidOperationException>(() => service.GetValue("SHARED"));
        Assert.Contains("ANTHROPIC_API_KEY", conflict.Message);
        Assert.Contains("OTHER", conflict.Message);
        Assert.DoesNotContain(Canary, conflict.Message);
    }
}
