using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// workspace:connect / workspace:openTab run a silence deadline around the connect. It used to
/// count time a PERSON spent answering — a 3-minute password prompt, the 60s replace-server
/// question — so the connect was cancelled at 30s with the dialog still on screen, although the
/// manager's own budget was suspended for exactly that wait.
/// </summary>
public class WorkspaceConnectSilenceDeadlineTests
{
    private static readonly TimeSpan Silence = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task WhileAPersonIsBeingAsked_TheSilenceDeadlineDoesNotFire()
    {
        var manager = new PromptingManager { AwaitingUser = true };
        using var cts = new CancellationTokenSource();

        var result = await WorkspaceMessageHandler.RunConnectWithSilenceDeadlineAsync(
            manager, new WslTransportConfig { Distro = "Ubuntu" }, cts, Silence, Poll,
            async token =>
            {
                // Four silence budgets of "the dialog is up".
                await Task.Delay(TimeSpan.FromMilliseconds(800), token);
                return "connected";
            }).WaitAsync(TestTimeouts.Hang);

        Assert.Equal("connected", result);
        Assert.False(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task StarvedPoll_WhileAPersonIsAnswering_DoesNotCancelTheConnect()
    {
        // The suspension is discovered by a poll, but a loaded full-suite run can delay that poll
        // past the entire silence budget. The old shape armed `silence` first and only re-armed it
        // once a poll returned, so the timer fired mid-dialog and cancelled the connect the prompt
        // was still waiting on. Reproduced deterministically with a poll far longer than the
        // budget: the answer takes 400ms, the budget is 200ms, the first poll is 30s away.
        var manager = new PromptingManager { AwaitingUser = true };
        using var cts = new CancellationTokenSource();

        var result = await WorkspaceMessageHandler.RunConnectWithSilenceDeadlineAsync(
            manager, new WslTransportConfig { Distro = "Ubuntu" }, cts,
            TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(30),
            async token =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400), token);
                return "connected";
            }).WaitAsync(TestTimeouts.Hang);

        Assert.Equal("connected", result);
        Assert.False(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task RealSilence_StillCancelsTheConnect()
    {
        var manager = new PromptingManager { AwaitingUser = false };
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WorkspaceMessageHandler.RunConnectWithSilenceDeadlineAsync<string>(
                manager, new WslTransportConfig { Distro = "Ubuntu" }, cts, Silence, Poll,
                async token =>
                {
                    await Task.Delay(Timeout.Infinite, token);
                    return "unreachable";
                }).WaitAsync(TestTimeouts.Hang));

        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task AnsweredPrompt_ResumesTheSilenceClock()
    {
        var manager = new PromptingManager { AwaitingUser = true };
        using var cts = new CancellationTokenSource();

        var connect = WorkspaceMessageHandler.RunConnectWithSilenceDeadlineAsync<string>(
            manager, new WslTransportConfig { Distro = "Ubuntu" }, cts, Silence, Poll,
            async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return "unreachable";
            });

        await Task.Delay(500);
        Assert.False(cts.IsCancellationRequested);

        manager.AwaitingUser = false; // answered; the host then goes quiet
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public void SilenceBudget_IsAboveTheLongestSilentWslStage()
    {
        // Each WSL stage reports progress only as it starts; the cold-boot and daemon-start stages
        // are 60s each. A silence budget under that cancelled cold connects that were succeeding.
        Assert.True(WorkspaceMessageHandler.ConnectionSilenceTimeout
                    > TimeSpan.FromMilliseconds(WslConnection.ColdBootTimeoutMs));
        Assert.True(WorkspaceMessageHandler.ConnectionSilenceTimeout
                    > TimeSpan.FromMilliseconds(WslConnection.DaemonStartTimeoutMs));
    }

    private sealed class PromptingManager : ISessionBridgeManager
    {
        public volatile bool AwaitingUser;

        public bool IsAwaitingUser(TransportConfig config) => AwaitingUser;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new NotSupportedException();

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }
}
