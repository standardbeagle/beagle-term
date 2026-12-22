using System.Text;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Fault isolation on the client-disconnect path.
///
/// Disconnect cleanup runs ten steps in sequence (session detach, PowerShell, AI, ACP,
/// process, net, filetree, db, then deregister + dispose). They ran unguarded inside a
/// <c>finally</c>, so a throw in ANY step skipped every later one: the client was never removed
/// from the registry, the idle-shutdown clock was never restarted, and the socket was never
/// disposed — a leak on the single most failure-prone path in the app (VPN drop / GUI crash),
/// which is exactly when a cleanup step is most likely to throw.
///
/// <para>
/// These tests cover fault ISOLATION only, not what each step does. Whether a step releases a
/// session or destroys it is the tmux contract, and it is pinned elsewhere:
/// <c>AgentSessionJournalTests</c> and <c>AcpReconnectSurvivalTests</c> for the agent surfaces,
/// <c>SmReattachTests</c> for session managers. Do not read a green run here as evidence that a
/// disconnect leaves anything alive.
/// </para>
///
/// Acceptance coverage: a faulting step is contained, and the remaining steps still run.
/// </summary>
public class ClientDisconnectCleanupTests
{
    private static ServerClient MemoryClient() =>
        new(new StreamReader(new MemoryStream()),
            new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });

    [Fact]
    public async Task Cleanup_WhenAStepThrows_StillCompletesRemainingSteps()
    {
        await using var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var client = MemoryClient();

        server.ClientCleanupFaultHookForTest =
            () => throw new InvalidOperationException("cleanup step exploded");

        // Must not propagate: this runs in a finally, where a throw would also mask the original
        // disconnect exception.
        await server.CleanupDisconnectedClientAsync(client);

        // The tail of the sequence still ran — the client was disposed, not leaked.
        Assert.True(client.IsFaulted);
    }

    [Fact]
    public async Task Cleanup_WithoutFault_DisposesClient()
    {
        await using var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var client = MemoryClient();

        await server.CleanupDisconnectedClientAsync(client);

        Assert.True(client.IsFaulted);
    }
}
