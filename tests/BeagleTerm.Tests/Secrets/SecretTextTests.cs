using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Secrets;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer.Secrets;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Secrets;

/// <summary>The command bar's streams are redacted as a PTY's are (SPEC §7.1), whole strings at a time.</summary>
public sealed class SecretTextTests
{
    private const string Canary = "canary-value-55aa77bb99cc";

    private static RedactionSet Set(params string[] values) =>
        RedactionSet.From(values.Select((v, i) => new SecretLease($"S{i}", [], v, SecretDelivery.Auto, DateTimeOffset.MaxValue)));

    [Fact]
    public void Redact_ReplacesThePlainAndUrlEncodedForms()
    {
        var set = Set("sk/abc+def=123456");
        Assert.Equal("key=‹secret:S0› url=‹secret:S0›",
            SecretText.Redact(set, "key=sk/abc+def=123456 url=" + Uri.EscapeDataString("sk/abc+def=123456")));
        Assert.True(SecretText.ContainsHeldValue(set, "echo sk/abc+def=123456"));
        Assert.False(SecretText.ContainsHeldValue(set, "echo nothing here"));
    }

    [Fact]
    public void RelayedValues_AreRedacted_ScalarsPassThrough()
    {
        // sm.variable.get, sm.jobs.output and sm.widget.get relay these from the runspace.
        var set = Set(Canary);
        Assert.Equal("k=‹secret:S0›", SecretText.RedactValue(set, "k=" + Canary));
        Assert.DoesNotContain(Canary, ((ObjectData)SecretText.RedactValue(set, Row(Canary))!).DisplayName);
        var many = (ObjectData[])SecretText.RedactValue(set, new[] { Row(Canary), Row("x") })!;
        Assert.DoesNotContain(Canary, many[0].DisplayName);
        Assert.Equal(42, SecretText.RedactValue(set, 42));
        Assert.Null(SecretText.RedactValue(set, null));
    }

    [Fact]
    public void NothingHeld_ReturnsTheSameInstances()
    {
        const string text = "plain output";
        Assert.Same(text, SecretText.Redact(RedactionSet.Empty, text));
        var obj = Row(Canary);
        Assert.Same(obj, SecretText.Redact(RedactionSet.Empty, obj));
        Assert.Same(obj, SecretText.Redact(Set("unrelated-value-1234"), obj));
    }

    [Fact]
    public void ObjectData_IsRedactedAtEveryDepth()
    {
        var obj = Row(Canary) with
        {
            Children = [Row("child " + Canary)],
        };
        var redacted = SecretText.Redact(Set(Canary), obj);

        var text = System.Text.Json.JsonSerializer.Serialize(redacted);
        Assert.DoesNotContain(Canary, text);
        Assert.Equal("‹secret:S0›", redacted.ColumnValues[1]);
        Assert.Equal("‹secret:S0›", ((Dictionary<string, object?>)redacted.Properties["Nested"]!)["Value"]);
        Assert.Equal(42, redacted.Properties["Count"]);
    }

    private static ObjectData Row(string value) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        TypeName = "System.Collections.DictionaryEntry",
        DisplayName = "OPENAI_API_KEY=" + value,
        Kind = ObjectKind.Generic,
        ColumnValues = ["OPENAI_API_KEY", value],
        Properties = new()
        {
            ["Value"] = value,
            ["Count"] = 42,
            ["Nested"] = new Dictionary<string, object?> { ["Value"] = value },
            ["List"] = new List<object?> { value, 1 },
        },
    };
}

/// <summary>
/// <c>Get-BeagleSecret</c> in a session runspace reads the session server's leases. Serial: the lookup
/// is process-wide and a SessionServer built by another test installs its own.
/// </summary>
[Collection("ProcessEnvironment")]
[Trait("Category", "Integration")]
public sealed class GetBeagleSecretTests : IDisposable
{
    private const string Canary = "canary-value-55aa77bb99cc";
    private readonly PowerShellHost _host;

    public GetBeagleSecretTests()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([new SecretLease("DEV_KEY", ["OPENAI_API_KEY"], Canary, SecretDelivery.OnRequest, DateTimeOffset.MaxValue)], replace: true);
        SecretRpcHandler.InstallRunspaceLookup(cache);
        _host = new PowerShellHost("GetBeagleSecretTest", converters: BeagleServices.Converters, services: BeagleServices.Registrations);
    }

    public void Dispose()
    {
        _host.Dispose();
        SecretService.Resolver = null;
        SecretService.Lister = null;
    }

    private async Task<(string Text, List<ObjectData> Objects, List<string> Errors)> Run(string command)
    {
        var text = new System.Text.StringBuilder();
        var objects = new List<ObjectData>();
        var errors = new List<string>();
        await _host.ExecuteAsync(command, b => text.Append(b.Content), objects.Add, errors.Add)
            .WaitAsync(TestTimeouts.Hang);
        return (text.ToString(), objects, errors);
    }

    [Fact]
    public async Task ReturnsAPlainValueOnlyWhenAsked_ByNameOrVariable()
    {
        Assert.Contains(Canary, (await Run("Get-BeagleSecret DEV_KEY -AsPlainText")).Text);
        Assert.Contains("SecureString", (await Run("(Get-BeagleSecret OPENAI_API_KEY).GetType().Name")).Text);
    }

    [Fact]
    public async Task ListsWithoutValues_AndSaysWhatIsNotHeld()
    {
        var list = await Run("Get-BeagleSecret | ForEach-Object { \"$($_.Name)|$($_.Aliases -join ',')|$($_.Delivery)\" }");
        Assert.Contains("DEV_KEY|OPENAI_API_KEY|on-request", list.Text);
        Assert.DoesNotContain(Canary, list.Text);

        var missing = await Run("Get-BeagleSecret NOPE");
        Assert.Contains(missing.Errors, e => e.Contains("not held on this host"));
    }
}
