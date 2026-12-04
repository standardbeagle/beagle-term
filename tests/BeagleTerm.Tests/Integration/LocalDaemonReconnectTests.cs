using System.Text;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Verifies the tmux contract for LOCAL connections: the local SessionServer is a persistent,
/// detached daemon, so a fresh client (a "restarted GUI") reconnects to the SURVIVING daemon
/// and resumes its session state instead of getting a clean-slate server. This is the local
/// analogue of the WSL/SSH attach-after-restart behaviour.
///
/// <para>
/// Spawns a real local SessionServer child process, in an instance of this test's own — see
/// <see cref="LocalDaemonInstanceScope"/>. Surviving a client's dispose is precisely the feature
/// under test, so this class CANNOT rely on disposing the bridge to clean up: the daemon it
/// leaves behind is deliberate, and it is stopped by the scope's teardown instead. The previous
/// version reasoned that "subsequent runs reconnect to it, so at most one daemon persists per
/// user" — true, and the problem: that one persistent daemon was the DEVELOPER'S, serving their
/// default socket namespace and their real <c>~/.config/beagleterm/sessions.db</c>, and it went on
/// running after the suite finished.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("LocalDaemon")]
public class LocalDaemonReconnectTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private LocalDaemonInstanceScope _instance = null!;

    public LocalDaemonReconnectTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public Task InitializeAsync()
    {
        _instance = LocalDaemonInstanceScope.Enter(_output);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs on every outcome, including a throw out of the middle of the test — which is the case
    /// that used to leak, since the daemon is spawned before the first assertion.
    /// </summary>
    public Task DisposeAsync()
    {
        _instance.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task LocalSession_SurvivesClientRestart_ViaPersistentDaemon()
    {
        // A stable per-desktop session key — exactly what the GUI generates and reuses across
        // restarts so a local desktop reattaches to its OWN runspace (cwd/vars/history).
        var sessionKey = $"local-restart-{Guid.NewGuid():N}";

        // Client A ("first GUI run"): open a reattachable local session and set a variable.
        var clientA = await LocalSessionBridge.TryCreateAsync();
        Skip.If(clientA is null, "Local SessionServer binary not available on this host");
        try
        {
            var (smId, reattached) = await ConnectLocalAsync(clientA!, sessionKey);
            Assert.False(reattached, "First connect should create a fresh session, not reattach");
            await ExecAsync(clientA!, smId, "$BeagleLocalPersist = 'local-survived-restart'");
        }
        finally
        {
            // Detach (simulate the GUI exiting). MUST NOT kill the daemon, and the server must
            // keep this reattachable session alive (not dispose it on client disconnect).
            clientA!.Dispose();
        }

        // Client B ("restarted GUI"): a brand-new client must reconnect to the surviving daemon
        // AND reattach to the same session (by sessionKey), recovering the variable.
        var clientB = await LocalSessionBridge.TryCreateAsync();
        Assert.NotNull(clientB);
        try
        {
            var (smId, reattached) = await ConnectLocalAsync(clientB!, sessionKey);
            Assert.True(reattached, "Second connect with the same sessionKey must REATTACH to the surviving session");

            var value = await ExecAndCaptureAsync(clientB!, smId, "$BeagleLocalPersist");
            Assert.Equal("local-survived-restart", value);
        }
        finally
        {
            clientB!.Dispose();
        }
    }

    /// <summary>
    /// Opens (or reattaches to) a reattachable LOCAL session via sm.connect — the same path the
    /// GUI uses. Returns the server session id and whether it reattached to an existing session.
    /// </summary>
    private static async Task<(string SessionManagerId, bool Reattached)> ConnectLocalAsync(
        ISessionBridge bridge, string sessionKey)
    {
        var response = await bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey });
        Assert.False(response.IsError, $"sm.connect failed: {response.Error?.Message}");

        var result = response.Result!.Value;
        var smId = result.GetProperty("sessionManagerId").GetString();
        Assert.False(string.IsNullOrEmpty(smId), "sm.connect returned no sessionManagerId");
        var reattached = result.TryGetProperty("reattached", out var r) && r.GetBoolean();
        return (smId!, reattached);
    }

    private static Task ExecAsync(ISessionBridge bridge, string sessionId, string command) =>
        ExecAndCaptureAsync(bridge, sessionId, command);

    /// <summary>Runs a command on a specific session over the bridge and returns its trimmed stdout.</summary>
    private static async Task<string> ExecAndCaptureAsync(ISessionBridge bridge, string sessionId, string command)
    {
        var sb = new StringBuilder();
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotif(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            // Only observe OUR session's notifications.
            if (p.TryGetProperty("sessionId", out var sidEl) && sidEl.GetString() != sessionId) return;

            switch (e.Method)
            {
                case "ps.output":
                    if (p.TryGetProperty("output", out var outEl) &&
                        outEl.TryGetProperty("content", out var contentEl))
                        sb.Append(contentEl.GetString());
                    break;
                case "ps.complete":
                    completeTcs.TrySetResult();
                    break;
            }
        }

        bridge.NotificationReceived += OnNotif;
        try
        {
            var response = await bridge.SendRequestAsync("ps.execute", new { sessionId, command });
            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");
            await completeTcs.Task.WaitAsync(TestTimeouts.Hang);
        }
        finally
        {
            bridge.NotificationReceived -= OnNotif;
        }

        return sb.ToString().Trim();
    }
}
