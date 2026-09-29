using Xunit;

// Namespace follows the folder's convention (see DaemonRestoreContractTests): BeagleTerm.Tests.SessionServer
// would shadow the real BeagleTerm.SessionServer namespace. Not Category=Integration — nothing here
// spawns a runspace or a PTY, so it runs in the fast gate.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// An in-process test daemon (the seeded constructor) must not share per-user state with the real
/// daemon, with other test daemons, or with a test run in another checkout.
///
/// <para>
/// Every constructor used <c>new SessionRegistry()</c> — the developer's REAL
/// <c>~/.config/beagleterm/sessions.kdl</c> — so every in-process daemon's <c>SaveState</c> raced
/// every other one's (and the real daemon's) on one file. The <c>SessionStore()</c> trap again, with
/// a crash attached: Windows reports a racing replace as <c>UnauthorizedAccessException</c>, the
/// save was the first unguarded step of <c>DisposeAsync</c>, and the listener was never closed —
/// the next test failed with <c>SocketInUseException</c> on <c>local-server-9110.sock</c>.
/// </para>
/// </summary>
[Collection("IntegrationServer")]
public class InProcessDaemonIsolationTests
{
    private static int Seed() => Random.Shared.Next(40000, 60000);

    [Fact]
    public async Task ASeededDaemonKeepsItsRegistryOutOfTheUsersConfig()
    {
        var server = new BeagleTerm.SessionServer.SessionServer(Seed());
        var registry = server.RegistryPathForTest;
        try
        {
            var realConfig = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "beagleterm");
            Assert.False(registry.StartsWith(realConfig, StringComparison.OrdinalIgnoreCase),
                $"a test daemon saves into the user's real config: {registry}");
            Assert.StartsWith(Path.GetTempPath(), registry, StringComparison.OrdinalIgnoreCase);

            server.SaveState();
            Assert.True(File.Exists(registry));
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Removed with the daemon, like its transcripts: a test leaves nothing behind.
        Assert.False(File.Exists(registry), "the test daemon's registry outlived it");
    }

    [Fact]
    public async Task TwoSeededDaemonsInOneProcessDoNotShareState()
    {
        var seed = Seed();
        var a = new BeagleTerm.SessionServer.SessionServer(seed);
        var b = new BeagleTerm.SessionServer.SessionServer(seed);
        try
        {
            // The same seed is allowed (the live-socket refusal test depends on it); sharing the
            // persisted state is not — one disposing would delete the other's live directory.
            Assert.NotEqual(a.RegistryPathForTest, b.RegistryPathForTest);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    /// <summary>
    /// The seeded socket lives in the per-USER socket directory, so the same seed in two test
    /// processes — another worktree's run, say — named the same socket, and whichever started
    /// second failed with <c>SocketInUseException</c>. The production name (port 0,
    /// <c>local-server</c>) is what discovery reconnects to and is untouched.
    /// </summary>
    [Fact]
    public async Task ASeededDaemonsSocketNameIsPrivateToThisProcess()
    {
        var seed = Seed();
        var server = new BeagleTerm.SessionServer.SessionServer(seed);
        try
        {
            // Compared through the builder, so a long socket directory (which hashes the name to
            // fit sun_path) is judged by the same rule rather than by string shape.
            Assert.Equal(
                BeagleTerm.Utilities.SocketPathBuilder.Build($"local-server-{seed}-{Environment.ProcessId}"),
                server.SocketPath);
            Assert.NotEqual(BeagleTerm.Utilities.SocketPathBuilder.Build("local-server"), server.SocketPath);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
