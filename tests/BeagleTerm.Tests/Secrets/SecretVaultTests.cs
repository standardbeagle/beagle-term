using BeagleTerm.Secrets;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// The vault at rest (docs/design/secrets/SPEC.md §4). None of these tests touches the process-wide
/// lease cache: a value leased there would be redacted out of every other test's PTY output.
/// </summary>
public sealed class SecretVaultTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("secret-tests");
    private string _dir => _dirTemp.Path;
    private const string Canary = "canary-7f3e9a1b2c4d5e6f";

    public void Dispose()
    {
        _dirTemp.Dispose();
    }

    private SecretVault Open(TimeProvider? time = null) => SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector(), time);

    [Fact]
    public void Value_IsNeverWrittenInTheClear_AndSurvivesReopen()
    {
        Open().Put("OPENAI_API_KEY", Canary, scopes: ["hosts:*"]);

        var file = File.ReadAllText(Path.Combine(_dir, "vault.json"));
        Assert.DoesNotContain(Canary, file);
        Assert.Contains("OPENAI_API_KEY", file); // metadata is in the clear on purpose

        var lease = Assert.Single(Open().LeasesFor("beagle@buildhost3:22", DateTimeOffset.MaxValue));
        Assert.Equal(Canary, lease.Value);
    }

    [Fact]
    public void Ciphertext_MovedToAnotherName_DoesNotOpen()
    {
        var vault = Open();
        vault.Put("AAAA", Canary, scopes: ["local"]);
        vault.Put("BBBB", "other-value-123456", scopes: ["local"]);
        var path = Path.Combine(_dir, "vault.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var secrets = json["secrets"]!.AsArray();
        // Give B the sealed value of A: the name is the associated data, so B must not open.
        foreach (var field in new[] { "nonce", "cipher", "tag" })
            secrets[1]![field] = secrets[0]![field]!.GetValue<string>();
        File.WriteAllText(path, json.ToJsonString());

        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(
            () => Open().LeasesFor("local", DateTimeOffset.MaxValue));
    }

    [Fact]
    public void List_CarriesNoValue()
    {
        var vault = Open();
        vault.Put("TOKEN", Canary, description: "dev token");
        var meta = Assert.Single(vault.List());
        Assert.Equal("TOKEN", meta.Name);
        Assert.Equal(Canary.Length, meta.ValueLength);
        Assert.DoesNotContain(Canary, System.Text.Json.JsonSerializer.Serialize(meta));
    }

    [Fact]
    public void Put_OverAnExistingName_IsARotation_ThatKeepsMetadata()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-01T00:00:00Z"));
        var vault = Open(time);
        vault.Put("TOKEN", Canary, aliases: ["MY_TOKEN"], scopes: ["hosts:*"]);
        time.Advance(TimeSpan.FromDays(1));
        var rotated = vault.Put("TOKEN", "rotated-value-abcdef");

        Assert.Equal(["MY_TOKEN"], rotated.Aliases);
        Assert.Equal(["hosts:*"], rotated.Scopes);
        Assert.Equal(time.GetUtcNow(), rotated.RotatedAt);
        Assert.Equal("rotated-value-abcdef", Assert.Single(vault.LeasesFor("h", DateTimeOffset.MaxValue)).Value);
    }

    [Theory]
    [InlineData("1BAD", "value-ok-123")]
    [InlineData("has space", "value-ok-123")]
    [InlineData("OK", "")]
    [InlineData("OK", "nul\0inside")]
    public void Put_RefusesBadInput(string name, string value)
    {
        Assert.Throws<ArgumentException>(() => Open().Put(name, value));
    }

    [Fact]
    public void Put_RefusesUnknownScopeAndDelivery()
    {
        var vault = Open();
        Assert.Throws<ArgumentException>(() => vault.Put("A", "value-ok-123", scopes: ["everywhere"]));
        Assert.Throws<ArgumentException>(() => vault.Put("A", "value-ok-123", delivery: "sometimes"));
    }

    [Fact]
    public void LeasesFor_FollowsScope_AndRecordsLastUse()
    {
        var vault = Open();
        vault.Put("LOCAL_ONLY", "value-local-1234", scopes: ["local"]);
        vault.Put("ONE_HOST", "value-host-1234", scopes: ["host:beagle@buildhost3:22"]);
        vault.Put("ALL_REMOTE", "value-all-12345", scopes: ["hosts:*"]);

        Assert.Equal(["LOCAL_ONLY"], vault.LeasesFor("local", DateTimeOffset.MaxValue).Select(l => l.Name));
        Assert.Equal(["ALL_REMOTE", "ONE_HOST"], vault.LeasesFor("BEAGLE@BUILDHOST3:22", DateTimeOffset.MaxValue).Select(l => l.Name));
        Assert.Equal(["ALL_REMOTE"], vault.LeasesFor("wsl:Ubuntu", DateTimeOffset.MaxValue).Select(l => l.Name));
        Assert.Contains("wsl:Ubuntu", vault.Get("ALL_REMOTE")!.LastUsed.Keys);
    }

    [Fact]
    public void Delete_ForgetsTheSecret()
    {
        var vault = Open();
        vault.Put("A", "value-ok-123");
        Assert.True(vault.Delete("A"));
        Assert.False(vault.Delete("A"));
        Assert.Empty(Open().List());
    }

    [Fact]
    public void KeyFile_IsOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;
        Open().Put("A", "value-ok-123");
        var mode = File.GetUnixFileMode(Path.Combine(_dir, "vault.key"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir));
    }
}

public sealed class SecretPolicyTests
{
    [Theory]
    [InlineData("local", "local", true)]
    [InlineData("local", "beagle@h:22", false)]
    [InlineData("hosts:*", "local", false)]
    [InlineData("hosts:*", "beagle@h:22", true)]
    [InlineData("host:beagle@h:22", "Beagle@H:22", true)]
    [InlineData("host:beagle@h:22", "beagle@h:2222", false)]
    [InlineData("hosts:*", "", false)]
    public void Allows(string scope, string key, bool expected) =>
        Assert.Equal(expected, SecretPolicy.Allows([scope], key));

    [Fact]
    public void NoConnectionKey_GetsNothing() => Assert.False(SecretPolicy.Allows(["hosts:*", "local"], null));

    [Theory]
    [InlineData("local", true)]
    [InlineData("hosts:*", true)]
    [InlineData("host:x", true)]
    [InlineData("host:", false)]
    [InlineData("hosts:x", false)]
    [InlineData("", false)]
    public void IsValidScope(string scope, bool expected) => Assert.Equal(expected, SecretPolicy.IsValidScope(scope));
}

public sealed class SecretLeaseCacheTests
{
    [Fact]
    public void VersionedSnapshot_ChangesOnlyWhenTheHeldSetDoes()
    {
        var cache = new SecretLeaseCache();
        var (v0, _) = cache.VersionedSnapshot();
        Assert.Equal(v0, cache.VersionedSnapshot().Version);
        cache.Lease([new SecretLease("K", [], "value-dddddddd", SecretDelivery.Auto, DateTimeOffset.UtcNow.AddHours(1))], replace: true);
        var (v1, held) = cache.VersionedSnapshot();
        Assert.NotEqual(v0, v1);
        Assert.Equal("value-dddddddd", Assert.Single(held).Value);
        Assert.Equal(v1, cache.VersionedSnapshot().Version);
        cache.Revoke(null);
        Assert.NotEqual(v1, cache.VersionedSnapshot().Version);
    }

    [Fact]
    public void PtyEnvironment_GivesAPipesProcessNoAutoSecrets()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([new SecretLease("DEV_KEY", [], "value-cccccccc", SecretDelivery.Auto, DateTimeOffset.UtcNow.AddHours(1))], replace: true);
        var parent = new System.Collections.Hashtable();
        Assert.Equal("value-cccccccc", PtyEnvironment.Build(80, 24, parent: parent, secrets: cache)["DEV_KEY"]);
        Assert.False(PtyEnvironment.Build(80, 24, parent: parent, secrets: cache, autoSecrets: false).ContainsKey("DEV_KEY"));
    }

    [Fact]
    public void Resolve_MatchesByNameThenAlias_AndListsTheRest()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([
            new SecretLease("DEV_KEY", ["OPENAI_API_KEY"], "value-aaaaaaaa", SecretDelivery.OnRequest, DateTimeOffset.UtcNow.AddHours(1)),
            new SecretLease("OTHER", ["OTHER_VAR"], "value-bbbbbbbb", SecretDelivery.Auto, DateTimeOffset.UtcNow.AddHours(1)),
        ], replace: true);

        var (found, missing, conflicts) = cache.Resolve(["OTHER", "OPENAI_API_KEY", "DEV_KEY", "NOPE", "NOPE"]);
        Assert.Equal(["OTHER", "DEV_KEY"], found.Select(l => l.Name));
        Assert.Equal(["NOPE"], missing);
        Assert.Empty(conflicts);
    }

    private static SecretLease L(string name, string value, DateTimeOffset expires, string delivery = SecretDelivery.Auto) =>
        new(name, [], value, delivery, expires);

    [Fact]
    public void AutoEnvironment_HasOnlyUnexpiredAutoSecrets()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-01T00:00:00Z"));
        var cache = new SecretLeaseCache(time);
        cache.Lease([
            L("A", "value-a-12345", time.GetUtcNow().AddHours(1)),
            L("B", "value-b-12345", time.GetUtcNow().AddHours(1), SecretDelivery.OnRequest),
            L("C", "value-c-12345", time.GetUtcNow().AddMinutes(1)),
        ], replace: false);

        Assert.Equal(["A", "C"], cache.AutoEnvironment().Keys.Order());
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(["A"], cache.AutoEnvironment().Keys);
        Assert.Equal("‹secret:C›", SecretText.Redact(cache.Redaction, "value-c-12345")); // a program started with it has it still
    }

    [Fact]
    public void Replace_ForgetsWhatIsNotResent_AndRevokeForgets()
    {
        var cache = new SecretLeaseCache();
        var later = DateTimeOffset.UtcNow.AddHours(1);
        cache.Lease([L("A", "value-a-12345", later), L("B", "value-b-12345", later)], replace: false);
        cache.Lease([L("B", "value-b-12345", later)], replace: true);
        Assert.Equal(["B"], cache.AutoEnvironment().Keys);

        Assert.Equal(1, cache.Revoke(["B", "nope"]));
        Assert.Empty(cache.AutoEnvironment());
        Assert.Equal("‹secret:A› ‹secret:B›", SecretText.Redact(cache.Redaction, "value-a-12345 value-b-12345"));
    }

    [Fact]
    public void AReplacedValue_StaysMasked_AndOnlyTheNewOneIsGiven()
    {
        var cache = new SecretLeaseCache();
        var later = DateTimeOffset.UtcNow.AddHours(1);
        cache.Lease([L("A", "first-value-123", later)], replace: true);
        cache.Lease([L("A", "second-value-123", later)], replace: true);

        Assert.Equal("‹secret:A› ‹secret:A›", SecretText.Redact(cache.Redaction, "first-value-123 second-value-123"));
        Assert.Equal("second-value-123", cache.AutoEnvironment()["A"]);
        Assert.Equal("second-value-123", Assert.Single(cache.Resolve(["A"]).Found).Value);
    }

    [Fact]
    public async Task AMaskedValueThatIsNoLongerHeld_IsNotHeldAgain()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([L("A", "value-a-12345", DateTimeOffset.UtcNow.AddHours(1))], replace: true);
        cache.Revoke(null);

        Assert.Empty(cache.Snapshot());
        Assert.Equal(["A"], cache.Resolve(["A"]).Missing);
        using var stop = new CancellationTokenSource();
        var waits = cache.CanReplaceAsync(["A"], stop.Token);
        Assert.False(waits.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waits);
    }

    [Fact]
    public void PtyEnvironment_InjectsAutoSecrets_ButTheSessionsOwnVariableWins()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([L("API_KEY", "leased-value-123", DateTimeOffset.UtcNow.AddHours(1)),
                     L("OTHER_KEY", "other-value-1234", DateTimeOffset.UtcNow.AddHours(1))], replace: false);
        var env = PtyEnvironment.Build(80, 24,
            overlay: new Dictionary<string, string?> { ["OTHER_KEY"] = "session-choice" },
            parent: new Dictionary<string, string>(), toolDir: "", secrets: cache);

        Assert.Equal("leased-value-123", env["API_KEY"]);
        Assert.Equal("session-choice", env["OTHER_KEY"]);
    }
}

public sealed class SecretRedactorTests
{
    private const string Value = "sk-live-0123456789abcdef";

    private static RedactionSet Set(params string[] values) =>
        RedactionSet.From(values.Select((v, i) => new SecretLease($"S{i}", [], v, SecretDelivery.Auto, DateTimeOffset.MaxValue)));

    private static string Run(RedactionSet set, params string[] chunks)
    {
        var redactor = new SecretRedactor();
        var output = new List<byte>();
        foreach (var chunk in chunks) output.AddRange(redactor.Process(set, Encoding.UTF8.GetBytes(chunk)).ToArray());
        output.AddRange(redactor.Flush(set));
        return Encoding.UTF8.GetString([.. output]);
    }

    [Fact]
    public void WholeValue_IsReplaced() =>
        Assert.Equal("key=‹secret:S0› ok", Run(Set(Value), $"key={Value} ok"));

    [Theory]
    [InlineData(4)]
    [InlineData(10)]
    [InlineData(23)]
    public void ValueSplitAcrossChunks_IsReplaced(int split) =>
        Assert.Equal("a ‹secret:S0› b", Run(Set(Value), "a " + Value[..split], Value[split..] + " b"));

    [Fact]
    public void UrlEncodedForm_IsReplaced()
    {
        const string withSymbols = "p@ss/word+12345";
        Assert.Equal("https://u:‹secret:S0›@h", Run(Set(withSymbols), $"https://u:{Uri.EscapeDataString(withSymbols)}@h"));
    }

    [Fact]
    public void ShortValues_AreNotRedacted() => Assert.True(Set("short").IsEmpty);

    [Fact]
    public void HeldPrefix_ThatNeverCompletes_IsReleasedByFlush()
    {
        var set = Set(Value);
        var redactor = new SecretRedactor();
        var first = Encoding.UTF8.GetString(redactor.Process(set, Encoding.UTF8.GetBytes("echo sk-live")).ToArray());
        Assert.Equal("echo ", first);
        Assert.True(redactor.HasHeld);
        Assert.Equal("sk-live", Encoding.UTF8.GetString(redactor.Flush(set)));
    }

    [Fact]
    public void NothingHeld_AndNothingToRedact_PassesThrough() =>
        Assert.Equal("plain output\r\n", Run(Set(Value), "plain output\r\n"));

    [Fact]
    public void EmptySet_ReleasesAPreviouslyHeldTail()
    {
        var redactor = new SecretRedactor();
        _ = redactor.Process(Set(Value), Encoding.UTF8.GetBytes("x sk-live"));
        var next = Encoding.UTF8.GetString(redactor.Process(RedactionSet.Empty, Encoding.UTF8.GetBytes("-tail")).ToArray());
        Assert.Equal("sk-live-tail", next);
    }
}
