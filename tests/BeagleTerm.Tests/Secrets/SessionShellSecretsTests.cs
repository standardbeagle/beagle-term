using System.Management.Automation;
using BeagleTerm.PowerShell;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// A session runspace's secrets (docs/design/secrets/SPEC.md §5.4, the <c>secret:</c> drive §5.3). The canary
/// rule: a value the host lends is readable in the session it was lent to, reaches the programs that
/// session starts only by grant, and is never in the process environment every session shares.
/// </summary>
/// <remarks>
/// Serial: <see cref="SessionSecretSource.Current"/> is process-wide. Which session a construction or a
/// command "is" comes from an <see cref="AsyncLocal{T}"/> the source reads, because a session reads
/// the source on the calling thread before each command (<c>PowerShellHost.ExecuteAsync</c>).
/// </remarks>
[Trait("Category", "Integration")]
[Collection("ProcessEnvironment")]
public sealed class SessionShellSecretsTests : IDisposable
{
    private const string AutoName = "BT_CANARY_AUTO";
    private const string RequestName = "BT_CANARY_ONREQ";
    private const string AutoValue = "canary-auto-7f3e19aa55";
    private const string RequestValue = "canary-onreq-2b8c44dd11";
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly ITestOutputHelper _output;
    private readonly AsyncLocal<IReadOnlyList<HeldSessionSecret>?> _held = new();
    private long _version;
    private readonly Func<(long, IReadOnlyList<HeldSessionSecret>)>? _previous;

    public SessionShellSecretsTests(ITestOutputHelper output)
    {
        _output = output;
        _previous = SessionSecretSource.Current;
        // A fresh version on every read whose answer differs is what a rotation looks like; reading
        // the same list twice returns the same number, as the cache does.
        var lastList = (IReadOnlyList<HeldSessionSecret>?)null;
        SessionSecretSource.Current = () =>
        {
            var held = _held.Value ?? [];
            if (!ReferenceEquals(held, lastList)) { lastList = held; Interlocked.Increment(ref _version); }
            return (Interlocked.Read(ref _version), held);
        };
    }

    public void Dispose() => SessionSecretSource.Current = _previous;

    private static IReadOnlyList<HeldSessionSecret> Both(string auto = AutoValue) =>
    [
        new("AUTO_KEY", ["AUTO_KEY", AutoName], auto, Auto: true),
        new("ONREQ_KEY", ["ONREQ_KEY", RequestName], RequestValue, Auto: false),
    ];

    private static PowerShellHost NewHost(string name) =>
        new(name, noPsBashProfile: true, sessionEnvironment: new SessionEnvironment());

    private static async Task<string?> EvalAsync(PowerShellHost host, string expression)
    {
        var errors = new List<string>();
        await host.ExecuteAsync($"& {{ $global:btSecretResult = $({expression}) -join '|' }}", _ => { }, _ => { }, errors.Add)
            .WaitAsync(Bound);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        return host.GetVariable("btSecretResult") switch
        {
            null => null,
            PSObject pso => NullIfEmpty(pso.BaseObject?.ToString()),
            var other => NullIfEmpty(other.ToString()),
        };
    }

    // `-join` turns $null into "": nothing read is null here.
    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static async Task<string> BashAsync(PowerShellHost host, string bash)
    {
        var transpiled = PowerShellHost.TranspileBashStatic(bash) ?? bash;
        var output = new List<string>();
        await host.ExecuteAsync(transpiled, o => output.Add(o.Content), o => output.Add(o.ToString() ?? ""), output.Add)
            .WaitAsync(Bound);
        return string.Join("\n", output);
    }

    private static bool PsBashHasSessionSecrets(PowerShellHost host) => host.HoldsShellSecrets;

    private static void AssertNotInProcessEnvironment()
    {
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var value = entry.Value as string ?? "";
            Assert.DoesNotContain(AutoValue, value);
            Assert.DoesNotContain(RequestValue, value);
        }
    }

    [Fact]
    public async Task ALentSecret_IsReadInItsSessionOnly_AndNeverInTheProcessEnvironment()
    {
        _held.Value = Both();
        using var a = NewHost("secrets-a");
        _held.Value = [];
        using var b = NewHost("secrets-b");

        _held.Value = Both();
        var full = PsBashHasSessionSecrets(a);
        _output.WriteLine(full ? "ps-bash has ShellSecrets: shell + children path" : "ps-bash lacks ShellSecrets: drive only");
        // A ps-bash that ships the overlay must be wired, not silently degraded to the drive.
        var shipped = AppDomain.CurrentDomain.GetAssemblies()
            .Any(asm => asm.GetType("PsBash.Cmdlets.ShellSecretsSession", throwOnError: false) is not null);
        Assert.Equal(shipped, full);

        // The secret: drive works with any ps-bash, and reaches an on-request secret by either name.
        Assert.Equal(RequestValue, await EvalAsync(a, "$secret:ONREQ_KEY"));
        Assert.Equal(RequestValue, await EvalAsync(a, "$secret:" + RequestName));
        Assert.Equal("AUTO_KEY|ONREQ_KEY", await EvalAsync(a, "Get-ChildItem secret: | ForEach-Object Name"));
        Assert.DoesNotContain("canary", await EvalAsync(a, "Get-ChildItem secret: | Out-String") ?? "");

        if (full)
        {
            Assert.Equal(AutoValue, await EvalAsync(a, "$env:" + AutoName));
            Assert.Equal(RequestValue, await EvalAsync(a, "$env:" + RequestName));
            Assert.Equal(SessionSecrets.Mask,
                await EvalAsync(a, $"(Get-ChildItem Env: | Where-Object Name -eq '{AutoName}').Value"));
            Assert.Contains(AutoValue, await BashAsync(a, $"printenv {AutoName}"));
            Assert.DoesNotContain(AutoValue, await BashAsync(a, "env"));
        }
        else
        {
            Assert.Null(await EvalAsync(a, "$env:" + AutoName));
        }

        // Session B holds nothing: neither the shell nor the drive.
        _held.Value = [];
        Assert.Null(await EvalAsync(b, "$env:" + AutoName));
        Assert.Null(await EvalAsync(b, "$secret:ONREQ_KEY"));
        Assert.DoesNotContain(AutoValue, await BashAsync(b, $"printenv {AutoName}"));

        AssertNotInProcessEnvironment();
    }

    [Fact]
    public async Task AProgramTheSessionStarts_GetsTheAutoSecret_NotTheOnRequestOne()
    {
        if (OperatingSystem.IsWindows()) return; // the child below is /bin/sh; Windows' launcher is §3.3
        _held.Value = Both();
        using var host = NewHost("secrets-child");
        if (!PsBashHasSessionSecrets(host))
        {
            // Fails closed: without ps-bash's ShellSecrets nothing reaches a child.
            Assert.Equal("[][]", await EvalAsync(host, $"& /bin/sh -c 'echo \"[${AutoName}][${RequestName}]\"'"));
            return;
        }

        Assert.Equal($"[{AutoValue}][]", await EvalAsync(host, $"& /bin/sh -c 'echo \"[${AutoName}][${RequestName}]\"'"));

        // A session's own variable still reaches the child beside the secret (the env ticket composes).
        await EvalAsync(host, "$env:BT_SESSION_ONLY = 'session-value'");
        Assert.Equal($"[{AutoValue}][session-value]",
            await EvalAsync(host, $"& /bin/sh -c 'echo \"[${AutoName}][$BT_SESSION_ONLY]\"'"));
        Assert.Null(Environment.GetEnvironmentVariable("BT_SESSION_ONLY"));
        AssertNotInProcessEnvironment();
    }

    [Fact]
    public async Task ARotation_ReachesTheNextCommand_AndARevocation_TakesItAway()
    {
        _held.Value = Both();
        using var host = NewHost("secrets-rotate");
        if (!PsBashHasSessionSecrets(host)) return; // nothing in the shell to rotate (the drive reads live)

        Assert.Equal(AutoValue, await EvalAsync(host, "$env:" + AutoName));
        _held.Value = Both("canary-rotated-99aa00bb");
        Assert.Equal("canary-rotated-99aa00bb", await EvalAsync(host, "$env:" + AutoName));

        // A script's own assignment stays in the session — never the process environment.
        await EvalAsync(host, $"$env:{AutoName} = 'script-assigned-value'");
        Assert.Equal("script-assigned-value", await EvalAsync(host, "$env:" + AutoName));
        Assert.Null(Environment.GetEnvironmentVariable(AutoName));

        _held.Value = [];
        Assert.Null(await EvalAsync(host, "$env:" + AutoName));
        Assert.False(host.HoldsShellSecrets);
    }

    [Fact]
    public async Task TheSecretDrive_IsReadOnly_AndSaysWhereToChangeIt()
    {
        _held.Value = Both();
        using var host = NewHost("secrets-readonly");
        var errors = new List<string>();
        await host.ExecuteAsync("& { Set-Item secret:AUTO_KEY 'x' }", _ => { }, _ => { }, errors.Add).WaitAsync(Bound);
        Assert.Contains(errors, e => e.Contains("Settings > Secrets"));
        Assert.Equal(RequestValue, await EvalAsync(host, "$secret:ONREQ_KEY"));
    }

    [Fact]
    public async Task SecretDrive_CompletesNames()
    {
        _held.Value = Both();
        using var host = NewHost("secrets-complete");
        var names = await EvalAsync(host,
            "$(& { $s = '$secret:ON'; (TabExpansion2 -inputScript $s -cursorColumn $s.Length).CompletionMatches | ForEach-Object CompletionText })");
        Assert.True((names ?? "").Contains("$secret:ONREQ_KEY"), $"completions: '{names}'");
    }
}
