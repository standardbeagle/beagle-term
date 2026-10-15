using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Wraps an InProcessSessionServer's bridge as an ISessionBridgeManager
/// so BridgeSessionContext can use it without SSH or WSL.
/// </summary>
internal sealed class TestSessionBridgeManager : ISessionBridgeManager
{
    private readonly ISessionBridge _bridge;

#pragma warning disable CS0067
    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;
#pragma warning restore CS0067

    public TestSessionBridgeManager(ISessionBridge bridge) => _bridge = bridge;

    public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null)
        => Task.FromResult(_bridge);

    public void RemoveBridge(TransportConfig config) { }
}

/// <summary>
/// Integration tests verifying every ISessionContext operation for both
/// BridgeSessionContext (via in-process server).
/// Parameterized by context type -- no duplicate test code per transport.
///
/// Uses <see cref="SharedSessionServerFixture"/> so the server starts once for the
/// entire collection rather than once per test class.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SessionContextIntegrationTests(SharedSessionServerFixture fixture)
{
    public static IEnumerable<object[]> ContextTypes =>
    [
        ["Local"],
        ["Remote"]
    ];

    private ISessionContext GetContext(string contextType) => fixture.GetContext(contextType);

    // --- Execute ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task Execute_SimpleCommand_ProducesOutput(string contextType)
    {
        var ctx = GetContext(contextType);
        var outputs = new List<string>();

        await ctx.ExecuteAsync(
            "Write-Output 'hello-integration'",
            o => outputs.Add(o.Content),
            _ => { },
            _ => { });

        Assert.Contains(outputs, o => o.Contains("hello-integration"));
    }

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task Execute_WithError_InvokesErrorCallback(string contextType)
    {
        var ctx = GetContext(contextType);
        var errors = new List<string>();

        await ctx.ExecuteAsync(
            "Write-Error 'boom-integration'",
            _ => { },
            _ => { },
            e => errors.Add(e));

        Assert.Contains(errors, e => e.Contains("boom-integration"));
    }

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task Execute_OutputBlock_HasCorrectStream(string contextType)
    {
        var ctx = GetContext(contextType);
        var blocks = new List<OutputBlock>();

        await ctx.ExecuteAsync(
            "Write-Output 'stream-test'",
            o => blocks.Add(o),
            _ => { },
            _ => { });

        Assert.Contains(blocks, b => b.Content.Contains("stream-test"));
    }

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task Execute_ProducesObjectData(string contextType)
    {
        var ctx = GetContext(contextType);
        var objects = new List<ObjectData>();

        await ctx.ExecuteAsync(
            "Get-Item /",
            _ => { },
            o => objects.Add(o),
            _ => { });

        Assert.NotEmpty(objects);
        Assert.All(objects, o => Assert.False(string.IsNullOrEmpty(o.TypeName)));
    }

    // --- CWD Tracking ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task CwdTracking_UpdatesAfterCd(string contextType)
    {
        var ctx = GetContext(contextType);
        var expectedPath = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        await ctx.ExecuteAsync(
            $"Set-Location '{expectedPath}'",
            _ => { },
            _ => { },
            _ => { });

        // Read the cache, not a fresh sm.get-env: what is under test is that the completion
        // notification carried the new directory, which is the whole invalidation contract.
        var cwd = Assert.IsType<BridgeSessionContext>(ctx).CachedLocation.Cwd;
        Assert.Equal(expectedPath, cwd);
    }

    // --- Tab Completion ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task GetCompletions_ReturnsResultsForKnownPrefix(string contextType)
    {
        var ctx = GetContext(contextType);

        // Remote context needs a prior execute to initialize the PS host
        if (contextType == "Remote")
        {
            await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });
        }

        var result = ctx.GetCompletions("Get-Chi", 7);

        // Should return at least Get-ChildItem
        Assert.NotNull(result);
        Assert.NotEmpty(result!.Completions);
        Assert.Contains(result.Completions, c => c.CompletionText.Contains("Get-ChildItem"));
    }

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task GetCompletions_ReturnsNullForGarbage(string contextType)
    {
        var ctx = GetContext(contextType);

        // Remote context needs a prior execute to initialize the PS host
        if (contextType == "Remote")
        {
            await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });
        }

        // Completions for gibberish -- may return null or empty
        var result = ctx.GetCompletions("xyzzy-nonexistent-cmdlet-zzz", 28);

        if (result != null)
            Assert.Empty(result.Completions);
    }

    // --- ResolvePtyAsync ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task ShouldUsePty_TrueForNativeCommand(string contextType)
    {
        var ctx = GetContext(contextType);

        // Remote context needs a prior execute to initialize the PS host
        if (contextType == "Remote")
        {
            await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });
        }

        // git is an external application -- should use PTY
        // (ls is aliased to Get-ChildItem in PowerShell, so it resolves as a cmdlet)
        var (result, _) = await ctx.ResolvePtyAsync("git status");
        Assert.True(result);
    }

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task ShouldUsePty_FalseForCmdlet(string contextType)
    {
        var ctx = GetContext(contextType);

        // Remote context needs a prior execute to initialize the PS host
        if (contextType == "Remote")
        {
            await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });
        }

        var (result, _) = await ctx.ResolvePtyAsync("Get-ChildItem");
        Assert.False(result);
    }

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task ShouldUsePty_FalseForNativeCommandOverride(string contextType)
    {
        var ctx = GetContext(contextType);

        // ls is a known PS alias — must resolve to PS-native without needing the runspace.
        // For Remote context this exercises the fast path in HandlePsResolveCommand that avoids
        // cold-start delays when the PS host isn't yet initialized.
        // NOTE: no prior Execute needed — the fast path bypasses PS initialization entirely.
        var (result, _) = await ctx.ResolvePtyAsync("ls");
        Assert.False(result, "ls must use PowerShell (Get-ChildItem), never PTY");
    }

    // --- ResolveEditor ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task ResolveEditor_ReturnsNonEmptyEditor(string contextType)
    {
        var ctx = GetContext(contextType);

        // Remote context needs a prior execute to initialize the PS host
        if (contextType == "Remote")
        {
            await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });
        }

        var (editor, args) = ctx.ResolveEditor();
        Assert.False(string.IsNullOrEmpty(editor));
        Assert.NotNull(args);
    }

    // --- GetHistory ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task GetHistory_ReturnsListWithoutError(string contextType)
    {
        var ctx = GetContext(contextType);
        var history = await ctx.GetHistoryAsync();
        Assert.NotNull(history);

        // Both local and remote now return real history from the PSReadLine file
        // (may be empty on a fresh machine, but should not throw)
    }

    // --- GetEnvironmentInfo ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task GetEnvironmentInfo_ReturnsPopulatedInfo(string contextType)
    {
        var ctx = GetContext(contextType);
        var info = await ctx.GetEnvironmentInfoAsync();

        Assert.False(string.IsNullOrEmpty(info.User));
        Assert.False(string.IsNullOrEmpty(info.Hostname));
        Assert.False(string.IsNullOrEmpty(info.Cwd));
        Assert.False(string.IsNullOrEmpty(info.Platform));
        Assert.False(string.IsNullOrEmpty(info.PowerShellVersion));

        Assert.False(string.IsNullOrEmpty(info.Home));

        // Both contexts use BridgeSessionContext via the bridge. The in-process
        // server returns the same user/hostname since it runs on the same machine.
        Assert.Equal(Environment.UserName, info.User);
        Assert.Equal(Environment.MachineName, info.Hostname);
    }

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task GetEnvironmentInfo_CwdReflectsNavigation(string contextType)
    {
        var ctx = GetContext(contextType);
        var expectedPath = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        await ctx.ExecuteAsync(
            $"Set-Location '{expectedPath}'",
            _ => { },
            _ => { },
            _ => { });

        var info = await ctx.GetEnvironmentInfoAsync();
        Assert.Equal(expectedPath, info.Cwd);
    }

    // --- Cancel ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public async Task Cancel_WhenNothingRunning_DoesNotThrow(string contextType)
    {
        var ctx = GetContext(contextType);
        ctx.Cancel();

        // BridgeSessionContext.Cancel() is fire-and-forget: the ps.cancel request is
        // sent on a background Task that is not awaited by the caller. Without a barrier,
        // the ps.cancel races with the next test's ps.execute on the shared bridge.
        // A no-op execute here acts as that barrier — it ensures the cancel completes
        // before the test method returns and the next test begins.
        if (contextType == "Remote")
            await ctx.ExecuteAsync("$null", _ => { }, _ => { }, _ => { });
    }

    // --- ClearScreen ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public Task ClearScreen_DoesNotThrow(string contextType)
    {
        var ctx = GetContext(contextType);
        ctx.ClearScreen();
        return Task.CompletedTask;
    }

    // --- Host ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public Task Host_ReturnsCorrectValue(string contextType)
    {
        var ctx = GetContext(contextType);

        if (contextType == "Local")
            Assert.Equal("remote", ctx.Host); // LocalTransportConfig yields "remote" host
        else
            Assert.Equal(SharedSessionServerFixture.RemoteDistro, ctx.Host);

        return Task.CompletedTask;
    }

    // --- Id ---

    [Theory]
    [MemberData(nameof(ContextTypes))]
    public Task Id_IsNonEmpty(string contextType)
    {
        var ctx = GetContext(contextType);
        Assert.False(string.IsNullOrEmpty(ctx.Id));
        return Task.CompletedTask;
    }
}
