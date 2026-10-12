using System.Text;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Shared helpers for driving an <see cref="ISessionContext"/> and capturing its text output.
/// </summary>
internal static class MultiSessionTestHelpers
{
    /// <summary>
    /// Runs <paramref name="command"/> on <paramref name="ctx"/>, waits for completion, and
    /// returns the concatenated trimmed stdout. Fails the test if the command emitted errors.
    /// </summary>
    public static async Task<string> RunAsync(ISessionContext ctx, string command)
    {
        var sb = new StringBuilder();
        var errors = new List<string>();
        await ctx.ExecuteAsync(
            command,
            block => sb.Append(block.Content),
            _ => { },
            err => errors.Add(err));
        Assert.True(errors.Count == 0,
            $"Command '{command}' on session '{ctx.Id}' produced errors: {string.Join(" | ", errors)}");
        return sb.ToString().Trim();
    }

    /// <summary>Normalises a path for cross-session comparison (trailing-separator + case insensitive).</summary>
    public static string NormPath(string p) => p.TrimEnd('/', '\\');

    /// <summary>
    /// A context bound to a session manager the daemon actually holds, opened (or reattached, for
    /// a <paramref name="sessionKey"/> seen before) through <c>sm.connect</c> — the way the GUI
    /// gets one. <c>ps.*</c> used to create a manager for any id it was handed; it now requires
    /// one that exists, so a context that names an id nobody connected is answered "Session
    /// manager not found", which is what these tests did until they connected first.
    /// </summary>
    public static async Task<BridgeSessionContext> ConnectAsync(
        ISessionBridgeManager manager, TransportConfig config, string sessionKey)
    {
        var bridge = await manager.GetOrCreateBridgeAsync(config);
        var response = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
        Assert.False(response.IsError, $"sm.connect failed: {response.Error?.Message}");
        var smId = response.Result!.Value.GetProperty("sessionManagerId").GetString();
        Assert.False(string.IsNullOrEmpty(smId), "sm.connect returned no sessionManagerId");

        return new BridgeSessionContext(manager, config, sessionKey) { SessionManagerId = smId! };
    }

    /// <summary>Ends a manager's work on its daemon. Best effort: cleanup must not fail a test.</summary>
    public static async Task StopAsync(ISessionBridgeManager manager, TransportConfig config, BridgeSessionContext ctx)
    {
        try
        {
            var bridge = await manager.GetOrCreateBridgeAsync(config);
            await bridge.SendRequestAsync("sm.disconnect", new { sessionManagerId = ctx.SessionManagerId });
        }
        catch (Exception) { }
    }
}

/// <summary>
/// tmux-contract tests: multiple sessions on one session server are fully independent
/// (separate runspaces ⇒ separate variables, working directory, and command output), and
/// a single server happily hosts a "local" and a "remote" session side by side. State lives
/// on the server keyed by sessionId, so it survives a client detach/reattach.
///
/// These run against the shared in-process session server — real PowerShell
/// runspaces over the real JSON-RPC bridge (the SAME BridgeSessionContext path that WSL/SSH
/// use). No external infrastructure, so they ALWAYS run rather than skip. The true cross-host
/// WSL variant lives in <see cref="WslMultiSessionIsolationTests"/>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class MultiSessionIsolationTests(SharedSessionServerFixture fixture)
{
    private Task<BridgeSessionContext> NewSession(TransportConfig config) =>
        MultiSessionTestHelpers.ConnectAsync(fixture.BridgeManager, config, $"iso-{Guid.NewGuid():N}");

    private Task<BridgeSessionContext> NewRemote() => NewSession(new WslTransportConfig { Distro = "iso-remote" });
    private Task<BridgeSessionContext> NewLocal() => NewSession(new LocalTransportConfig());

    [Fact]
    public async Task TwoRemoteSessions_HaveIsolatedVariables()
    {
        var a = await NewRemote();
        var b = await NewRemote();
        try
        {
            await MultiSessionTestHelpers.RunAsync(a, "$BeagleMarker = 'alpha'");
            await MultiSessionTestHelpers.RunAsync(b, "$BeagleMarker = 'bravo'");

            // Each session sees only its OWN variable — no leakage across runspaces.
            Assert.Equal("alpha", await MultiSessionTestHelpers.RunAsync(a, "$BeagleMarker"));
            Assert.Equal("bravo", await MultiSessionTestHelpers.RunAsync(b, "$BeagleMarker"));
        }
        finally
        {
            a.Dispose();
            b.Dispose();
        }
    }

    [Fact]
    public async Task TwoRemoteSessions_HaveIsolatedWorkingDirectory()
    {
        var dirA = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"beagle-iso-a-{Guid.NewGuid():N}")).FullName;
        var dirB = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"beagle-iso-b-{Guid.NewGuid():N}")).FullName;

        var a = await NewRemote();
        var b = await NewRemote();
        try
        {
            await MultiSessionTestHelpers.RunAsync(a, $"Set-Location '{dirA}'");
            await MultiSessionTestHelpers.RunAsync(b, $"Set-Location '{dirB}'");

            var cwdA = await MultiSessionTestHelpers.RunAsync(a, "(Get-Location).Path");
            var cwdB = await MultiSessionTestHelpers.RunAsync(b, "(Get-Location).Path");

            Assert.Equal(MultiSessionTestHelpers.NormPath(dirA), MultiSessionTestHelpers.NormPath(cwdA),
                ignoreCase: true);
            Assert.Equal(MultiSessionTestHelpers.NormPath(dirB), MultiSessionTestHelpers.NormPath(cwdB),
                ignoreCase: true);
            Assert.NotEqual(MultiSessionTestHelpers.NormPath(cwdA), MultiSessionTestHelpers.NormPath(cwdB));
        }
        finally
        {
            a.Dispose();
            b.Dispose();
            try { Directory.Delete(dirA, true); } catch { /* best effort */ }
            try { Directory.Delete(dirB, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task LocalAndRemoteSession_CoexistWithIsolatedState()
    {
        // A desktop hosts a local terminal and a remote connection at the same time.
        var local = await NewLocal();
        var remote = await NewRemote();
        try
        {
            await MultiSessionTestHelpers.RunAsync(local, "$BeagleWhere = 'local-pane'");
            await MultiSessionTestHelpers.RunAsync(remote, "$BeagleWhere = 'remote-pane'");

            Assert.Equal("local-pane", await MultiSessionTestHelpers.RunAsync(local, "$BeagleWhere"));
            Assert.Equal("remote-pane", await MultiSessionTestHelpers.RunAsync(remote, "$BeagleWhere"));

            // Different connection kinds, different sessionIds ⇒ genuinely independent state.
            Assert.NotEqual(local.ConnectionKey, remote.ConnectionKey);
            Assert.NotEqual(local.Id, remote.Id);
        }
        finally
        {
            local.Dispose();
            remote.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentExecution_RoutesOutputToCorrectSession()
    {
        var a = await NewRemote();
        var b = await NewRemote();
        try
        {
            await MultiSessionTestHelpers.RunAsync(a, "$BeagleId = 'AAA'");
            await MultiSessionTestHelpers.RunAsync(b, "$BeagleId = 'BBB'");

            // Run both at once; A is delayed so its completion interleaves with B. The
            // bridge filters notifications by sessionId, so neither must see the other's output.
            var taskA = MultiSessionTestHelpers.RunAsync(a, "Start-Sleep -Milliseconds 150; \"$BeagleId\"");
            var taskB = MultiSessionTestHelpers.RunAsync(b, "\"$BeagleId\"");
            await Task.WhenAll(taskA, taskB);

            Assert.Equal("AAA", await taskA);
            Assert.Equal("BBB", await taskB);
        }
        finally
        {
            a.Dispose();
            b.Dispose();
        }
    }

    [Fact]
    public async Task SessionState_SurvivesClientDetachAndReattach()
    {
        // The tmux contract: the GUI is a thin client. When it detaches (context disposed),
        // the server keeps the session's RUNSPACE alive; reattaching with the SAME sessionId
        // resumes the same runspace state (variables, functions, loaded modules). Working
        // directory is intentionally NOT asserted here — cwd is client-synced (each
        // BridgeSessionContext pushes its own _cwd on every execute), so a fresh reattach
        // client re-homes the server; cwd restoration is a separate GUI-persistence concern.
        var sessionId = $"reattach-{Guid.NewGuid():N}";
        var config = new WslTransportConfig { Distro = "iso-reattach" };

        var first = await MultiSessionTestHelpers.ConnectAsync(fixture.BridgeManager, config, sessionId);
        try
        {
            await MultiSessionTestHelpers.RunAsync(first, "$BeaglePersist = 'survived-detach'");
            await MultiSessionTestHelpers.RunAsync(first, "function Get-BeagleProof { 'proof-fn' }");
        }
        finally
        {
            first.Dispose(); // detach — must NOT destroy server-side session state
        }

        // Reattach: a brand-new client object, and sm.connect under the same key hands back the
        // same server session rather than a new one.
        var second = await MultiSessionTestHelpers.ConnectAsync(fixture.BridgeManager, config, sessionId);
        Assert.Equal(first.SessionManagerId, second.SessionManagerId);
        try
        {
            Assert.Equal("survived-detach", await MultiSessionTestHelpers.RunAsync(second, "$BeaglePersist"));
            // A function defined before detach is still callable after reattach.
            Assert.Equal("proof-fn", await MultiSessionTestHelpers.RunAsync(second, "Get-BeagleProof"));
        }
        finally
        {
            second.Dispose();
        }
    }

    [Fact]
    public async Task ClosingOneSession_DoesNotAffectAnother()
    {
        var a = await NewRemote();
        var b = await NewRemote();
        try
        {
            await MultiSessionTestHelpers.RunAsync(a, "$BeagleKeep = 'still-here'");
            await MultiSessionTestHelpers.RunAsync(b, "$BeagleKeep = 'also-here'");

            // Detach A entirely; B's runspace and state are untouched.
            a.Dispose();

            Assert.Equal("also-here", await MultiSessionTestHelpers.RunAsync(b, "$BeagleKeep"));
        }
        finally
        {
            a.Dispose();
            b.Dispose();
        }
    }
}

/// <summary>
/// True cross-host variant of <see cref="MultiSessionIsolationTests"/>: two independent session
/// managers on a REAL WSL daemon, verifying the same tmux isolation + reattach contract over the
/// actual wsl.exe bridge. Skips VISIBLY (never silently) when WSL is unavailable — WSL/SSH/remoting
/// are key features that must not be quietly excluded from the suite.
/// </summary>
[Trait("Category", "WslIntegration")]
[Collection("WslIntegration")]
public class WslMultiSessionIsolationTests
{
    private static readonly WslTransportConfig Config = new();

    private static Task<BridgeSessionContext> NewWslSession(string sessionId) =>
        MultiSessionTestHelpers.ConnectAsync(WslConnectionManager.Default, Config, sessionId);

    [SkippableFact]
    public async Task TwoWslSessions_HaveIsolatedVariablesAndSurviveReattach()
    {
        Skip.IfNot(WslConnectionIntegrationTests.IsWindowsWithWslDistro, "WSL with a responding distro not available on this host");

        var idA = $"wsl-iso-a-{Guid.NewGuid():N}";
        var idB = $"wsl-iso-b-{Guid.NewGuid():N}";

        var a = await NewWslSession(idA);
        var b = await NewWslSession(idB);
        try
        {
            // Two distinct runspaces on the same WSL daemon ⇒ isolated variables.
            await MultiSessionTestHelpers.RunAsync(a, "$BeagleMarker = 'wsl-alpha'");
            await MultiSessionTestHelpers.RunAsync(b, "$BeagleMarker = 'wsl-bravo'");
            Assert.Equal("wsl-alpha", await MultiSessionTestHelpers.RunAsync(a, "$BeagleMarker"));
            Assert.Equal("wsl-bravo", await MultiSessionTestHelpers.RunAsync(b, "$BeagleMarker"));
        }
        finally
        {
            a.Dispose(); // detach session A's client
            b.Dispose();
        }

        // Reattach to session A — the WSL daemon kept its runspace alive across detach.
        var aReattached = await NewWslSession(idA);
        try
        {
            Assert.Equal("wsl-alpha", await MultiSessionTestHelpers.RunAsync(aReattached, "$BeagleMarker"));
        }
        finally
        {
            // This is the user's real WSL daemon: end both managers rather than leave two idle
            // runspaces on it after every run.
            await MultiSessionTestHelpers.StopAsync(WslConnectionManager.Default, Config, aReattached);
            await MultiSessionTestHelpers.StopAsync(WslConnectionManager.Default, Config, b);
            aReattached.Dispose();
        }
    }
}
