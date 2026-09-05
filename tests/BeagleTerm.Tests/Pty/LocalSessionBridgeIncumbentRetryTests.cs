using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The retry the GUI runs after LOSING the local spawn race.
///
/// <para>
/// A daemon that finds the socket already bound exits 3 and does not steal it, so the loser's
/// stdout carries no socket path. That used to surface as "SessionServer did not report a socket
/// path" → "Initialization failed" → "Local SessionServer bridge is not available" — a broken
/// bridge reported while a perfectly healthy daemon was serving. The winner binds its socket
/// before it writes the discovery file, so a single re-probe can also lose to that window: the
/// policy has to retry, tolerate a throwing attempt (a busy daemon that did not answer in time is
/// exactly the transient), and still give up rather than hang.
/// </para>
/// </summary>
public class LocalSessionBridgeIncumbentRetryTests
{
    [Fact]
    public async Task RetryAsync_ReturnsTheFirstResultWithoutFurtherAttempts()
    {
        var attempts = 0;

        var result = await LocalSessionBridge.RetryAsync<string>(
            _ => { attempts++; return Task.FromResult<string?>("incumbent"); },
            attempts: 5, delayMs: 1, CancellationToken.None);

        Assert.Equal("incumbent", result);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RetryAsync_KeepsTryingUntilTheIncumbentPublishesItself()
    {
        var attempts = 0;

        var result = await LocalSessionBridge.RetryAsync<string>(
            _ =>
            {
                attempts++;
                // Discovery is empty for the first two tries — the winner has bound its socket
                // but has not written the file yet.
                return Task.FromResult(attempts < 3 ? null : "incumbent");
            },
            attempts: 5, delayMs: 1, CancellationToken.None);

        Assert.Equal("incumbent", result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task RetryAsync_TreatsAThrowingAttemptAsAMiss()
    {
        var attempts = 0;

        var result = await LocalSessionBridge.RetryAsync<string>(
            _ =>
            {
                attempts++;
                if (attempts == 1)
                    throw new InvalidOperationException("daemon is alive but did not respond in time");
                return Task.FromResult<string?>("incumbent");
            },
            attempts: 5, delayMs: 1, CancellationToken.None);

        Assert.Equal("incumbent", result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task RetryAsync_GivesUpAfterTheBudgetSoAFailureIsStillReported()
    {
        var attempts = 0;

        var result = await LocalSessionBridge.RetryAsync<string>(
            _ => { attempts++; return Task.FromResult<string?>(null); },
            attempts: 4, delayMs: 1, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(4, attempts);
    }

    /// <summary>
    /// A cancelled caller is not waiting for anything any more, so cancellation must escape the
    /// loop rather than being swallowed as one more miss.
    /// </summary>
    [Fact]
    public async Task RetryAsync_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalSessionBridge.RetryAsync<string>(
                _ => Task.FromResult<string?>(null),
                attempts: 3, delayMs: 1, cts.Token));
    }
}
