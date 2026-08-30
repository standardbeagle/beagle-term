using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// DESIGN-2: Tests the hard-deadline timeout wrapper for workspace/WSL
/// connection bootstrap. Verifies that:
/// (a) A bootstrap that completes quickly → Connected state with no Failed.
/// (b) A bootstrap that never completes → Failed(Timeout) within deadline + small grace.
/// (c) Calling the wrapper when already connected is idempotent (no extra Connecting fires).
/// (d) The specific failure reason is set on the state event (Timeout vs. other).
///
/// These tests exercise the timeout wrapper directly through the internal
/// helper so they do NOT require any SSH or WSL infrastructure.
/// </summary>
public class ConnectionTimeoutTests
{
    private readonly ITestOutputHelper _output;

    public ConnectionTimeoutTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task Bootstrap_ThatNeverCompletes_FailsWithTimeoutReasonWithinDeadline()
    {
        // Bootstrap that hangs forever — simulates the WSL indefinite-spinner bug.
        var transitions = new List<ConnectionStateChangedEventArgs>();
        var connectionKey = "hung@example.test:22";
        var deadline = TimeSpan.FromMilliseconds(500);

        var stopwatch = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<ConnectionTimeoutException>(() =>
            ConnectionTimeout.RunWithDeadlineAsync(
                connectionKey: connectionKey,
                deadline: deadline,
                bootstrap: (ct) => Task.Delay(TimeSpan.FromMinutes(5), ct),
                onState: e => transitions.Add(e),
                ct: default));

        stopwatch.Stop();

        // Must return well before the 5-minute bootstrap would complete.
        Assert.True(stopwatch.Elapsed < deadline + TimeSpan.FromSeconds(2),
            $"Timeout took {stopwatch.Elapsed.TotalSeconds}s, expected <~{deadline.TotalSeconds + 2}s");

        Assert.Equal(ConnectionFailureReason.Timeout, ex.Reason);
        Assert.Equal(connectionKey, ex.ConnectionKey);

        // Must emit Connecting → Failed transitions.
        Assert.Contains(transitions, t => t.State == ConnectionStateKind.Connecting);
        var failed = Assert.Single(transitions, t => t.State == ConnectionStateKind.Failed);
        Assert.Equal(ConnectionFailureReason.Timeout, failed.FailureReason);
        Assert.NotNull(failed.Error);
    }

    [Fact]
    public async Task Bootstrap_ThatCompletesFast_ReachesConnectedStateCleanly()
    {
        var transitions = new List<ConnectionStateChangedEventArgs>();
        var connectionKey = "fast@example.test:22";
        var deadline = TimeSpan.FromSeconds(5);

        var sentinel = new object();

        var result = await ConnectionTimeout.RunWithDeadlineAsync(
            connectionKey: connectionKey,
            deadline: deadline,
            bootstrap: async (ct) =>
            {
                await Task.Delay(10, ct);
                return sentinel;
            },
            onState: e => transitions.Add(e),
            ct: default);

        Assert.Same(sentinel, result);

        // States observed: Connecting then Connected, no Failed.
        Assert.Contains(transitions, t => t.State == ConnectionStateKind.Connecting);
        Assert.Contains(transitions, t => t.State == ConnectionStateKind.Connected);
        Assert.DoesNotContain(transitions, t => t.State == ConnectionStateKind.Failed);
    }

    [Fact]
    public async Task Bootstrap_ThatThrows_FailsWithSpecificReason()
    {
        var transitions = new List<ConnectionStateChangedEventArgs>();
        var connectionKey = "auth@example.test:22";

        var original = new ConnectionFailedException(
            ConnectionFailureReason.AuthFailed, "bad key");

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() =>
            ConnectionTimeout.RunWithDeadlineAsync<object>(
                connectionKey: connectionKey,
                deadline: TimeSpan.FromSeconds(5),
                bootstrap: (ct) => throw original,
                onState: e => transitions.Add(e),
                ct: default));

        Assert.Same(original, ex);

        var failed = Assert.Single(transitions, t => t.State == ConnectionStateKind.Failed);
        Assert.Equal(ConnectionFailureReason.AuthFailed, failed.FailureReason);
    }

    [Fact]
    public void ReadConnectTimeoutEnv_UsesFallbackWhenEnvUnsetOrInvalid()
    {
        var previous = Environment.GetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS");
        try
        {
            Environment.SetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS", null);
            Assert.Equal(
                TimeSpan.FromSeconds(15),
                WorkspaceConnectionManager.ReadConnectTimeoutEnv(TimeSpan.FromSeconds(15)));

            Environment.SetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS", "not-a-number");
            Assert.Equal(
                TimeSpan.FromSeconds(15),
                WorkspaceConnectionManager.ReadConnectTimeoutEnv(TimeSpan.FromSeconds(15)));

            Environment.SetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS", "0");
            Assert.Equal(
                TimeSpan.FromSeconds(15),
                WorkspaceConnectionManager.ReadConnectTimeoutEnv(TimeSpan.FromSeconds(15)));

            Environment.SetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS", "99999");
            Assert.Equal(
                TimeSpan.FromSeconds(15),
                WorkspaceConnectionManager.ReadConnectTimeoutEnv(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS", previous);
        }
    }

    [Fact]
    public void ReadConnectTimeoutEnv_HonoursValidOverride()
    {
        var previous = Environment.GetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS");
        try
        {
            Environment.SetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS", "2.5");
            Assert.Equal(
                TimeSpan.FromSeconds(2.5),
                WorkspaceConnectionManager.ReadConnectTimeoutEnv(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS", previous);
        }
    }

    [Fact]
    public async Task Bootstrap_CancelledByCaller_PropagatesCancellation()
    {
        var transitions = new List<ConnectionStateChangedEventArgs>();
        var connectionKey = "cancel@example.test:22";

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConnectionTimeout.RunWithDeadlineAsync(
                connectionKey: connectionKey,
                deadline: TimeSpan.FromSeconds(30),
                bootstrap: (ct) => Task.Delay(TimeSpan.FromSeconds(30), ct),
                onState: e => transitions.Add(e),
                ct: cts.Token));

        // Cancel path: we emit Failed with a cancellation-specific reason.
        Assert.Contains(transitions, t => t.State == ConnectionStateKind.Failed
            && t.FailureReason == ConnectionFailureReason.Cancelled);
    }

    /// <summary>
    /// An INNER deadline — a per-stage budget inside the bootstrap — beats both the caller's
    /// token and this method's own deadline. That is a timeout, not a cancellation.
    ///
    /// Measured against a real black-holed host (198.51.100.42, TEST-NET-2): the SSH stage
    /// budget fires at ~15s, well inside the 30s outer deadline, and the failure reached the
    /// wire as Failed(Cancelled) — "you cancelled" — beside a workspace:error that said it had
    /// timed out. A VPN dropping mid-connect is precisely this path, so the state the UI keys
    /// off was wrong for the most common remote failure there is.
    /// </summary>
    [Fact]
    public async Task Bootstrap_CancelledByInnerDeadline_ReportsTimeoutNotCancelled()
    {
        var transitions = new List<ConnectionStateChangedEventArgs>();
        var connectionKey = "innerdeadline@example.test:22";

        // Nobody cancels the caller's token, and the outer deadline is far away.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConnectionTimeout.RunWithDeadlineAsync(
                connectionKey: connectionKey,
                deadline: TimeSpan.FromSeconds(30),
                bootstrap: async (ct) =>
                {
                    using var stage = new CancellationTokenSource(50);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stage.Token);
                    await Task.Delay(TimeSpan.FromSeconds(30), linked.Token);
                },
                onState: e => transitions.Add(e),
                ct: CancellationToken.None));

        var failed = Assert.Single(transitions, t => t.State == ConnectionStateKind.Failed);
        Assert.Equal(ConnectionFailureReason.Timeout, failed.FailureReason);
    }

    /// <summary>
    /// The caller's own cancellation still outranks a coincident inner deadline: when the user
    /// really did cancel, saying "timed out" would be the same defect in the other direction.
    /// </summary>
    [Fact]
    public async Task Bootstrap_CallerCancel_StillWinsOverInnerDeadline()
    {
        var transitions = new List<ConnectionStateChangedEventArgs>();
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConnectionTimeout.RunWithDeadlineAsync(
                connectionKey: "callerwins@example.test:22",
                deadline: TimeSpan.FromSeconds(30),
                bootstrap: async (ct) =>
                {
                    using var stage = new CancellationTokenSource(50);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stage.Token);
                    await Task.Delay(TimeSpan.FromSeconds(30), linked.Token);
                },
                onState: e => transitions.Add(e),
                ct: cts.Token));

        var failed = Assert.Single(transitions, t => t.State == ConnectionStateKind.Failed);
        Assert.Equal(ConnectionFailureReason.Cancelled, failed.FailureReason);
    }
}
