using BeagleTerm.Tests.Helpers;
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
/// Every constructor used one file in the developer's REAL <c>~/.config/beagleterm</c>, so every
/// in-process daemon's <c>SaveState</c> raced every other one's (and the real daemon's). The
/// <c>SessionStore()</c> trap again, with a crash attached: the save was the first unguarded step of
/// <c>DisposeAsync</c>, and the listener was never closed — the next test failed with
/// <c>SocketInUseException</c> on <c>local-server-9110.sock</c>.
/// </para>
/// </summary>
[Collection("IntegrationServer")]
public class InProcessDaemonIsolationTests
{
    private static int Seed() => Random.Shared.Next(40000, 60000);

    [Fact]
    public async Task ASeededDaemonKeepsItsStateOutOfTheUsersData()
    {
        var server = new BeagleTerm.SessionServer.SessionServer(Seed());
        var stateRoot = server.IsolatedStateRootForTests!;
        try
        {
            var realConfig = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "beagleterm");
            Assert.False(stateRoot.StartsWith(realConfig, StringComparison.OrdinalIgnoreCase),
                $"a test daemon saves into the user's real config: {stateRoot}");
            Assert.StartsWith(TestTemp.Root, stateRoot, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Path.Combine(stateRoot, "transcripts"), server.TranscriptsForTests!.Root);
            Assert.True(File.Exists(Path.Combine(stateRoot, "desktops.db")),
                "the test daemon's desktops.db is not in its private state directory");

            server.ProcessHandlerForTests.NameMemory.Remember("claude:isolation", "a title");
            server.SaveState();
            Assert.True(File.Exists(Path.Combine(stateRoot, "terminal-names.json")),
                "what SaveState lands is not in the private state directory");
        }
        finally
        {
            await server.DisposeAsync();
        }

        // Removed with the daemon: a test leaves nothing behind.
        Assert.False(Directory.Exists(stateRoot), "the test daemon's state directory outlived it");
    }

    /// <summary>
    /// The remote-mode test daemon (what <c>InProcessSessionServer</c> builds) keeps its
    /// state (desktops.db, the transcripts) in a temp dir that goes with it. The production constructor opened and migrated the user's real desktops.db, so
    /// a machine whose database a newer build had migrated failed every in-process suite.
    /// </summary>
    [Fact]
    public async Task TheIsolatedRemoteDaemonKeepsItsStateOutOfTheUsersData()
    {
        var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var stateRoot = server.IsolatedStateRootForTests!;
        try
        {
            Assert.StartsWith(TestTemp.Root, stateRoot, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(stateRoot, "desktops.db")),
                "the test daemon's desktops.db is not in its private state directory");
            Assert.False(string.IsNullOrEmpty(server.AuthKey), "remote mode must still require auth");
            Assert.NotEqual(BeagleTerm.Utilities.SocketPathBuilder.Build("session-server"), server.SocketPath);
        }
        finally
        {
            await server.DisposeAsync();
        }

        Assert.False(Directory.Exists(stateRoot), "the test daemon's state directory outlived it");
    }

    /// <summary>
    /// A test daemon's state root is its own randomly named directory directly in the temp root, as
    /// <c>mktemp -d</c> makes one — never a child of a fixed, shared parent. Every root used to sit
    /// under <c>$TMPDIR/beagleterm-test-daemon/</c>, one directory shared by every run on the machine,
    /// so each daemon a test forgot to dispose added ~560 KB there forever: a CI runner's RAM-backed
    /// <c>/tmp</c> held 2430 of them (1.3 GB) after two days, and no run could tell its own apart.
    /// </summary>
    [Fact]
    public async Task EachTestDaemonsStateRootIsItsOwnDirectoryInTheRunsTempRoot()
    {
        var seeded = new BeagleTerm.SessionServer.SessionServer(Seed());
        var remote = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var runRoot = Path.GetFullPath(TestTemp.Root).TrimEnd(Path.DirectorySeparatorChar);
        var roots = new[] { seeded.IsolatedStateRootForTests!, remote.IsolatedStateRootForTests! };
        try
        {
            foreach (var root in roots)
            {
                Assert.Equal(runRoot, Path.GetDirectoryName(Path.GetFullPath(root)));
                Assert.True(Directory.Exists(root), $"the state root is made with the daemon (mktemp -d): {root}");
            }
            Assert.NotEqual(roots[0], roots[1]);
        }
        finally
        {
            await seeded.DisposeAsync();
            await remote.DisposeAsync();
        }

        foreach (var root in roots)
            Assert.False(Directory.Exists(root), $"the test daemon's state root outlived it: {root}");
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
            Assert.NotEqual(a.IsolatedStateRootForTests, b.IsolatedStateRootForTests);
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    /// <summary>
    /// A save that fails must not cost the daemon its teardown. <c>SaveState</c> was the first,
    /// unguarded step of <c>DisposeAsync</c>, so the exception skipped closing and unlinking the
    /// listener: the daemon's socket stayed bound, and the next daemon on that path (the next test,
    /// in ClientDisconnectSurvivalTests' 2026-09-24 run) failed with <c>SocketInUseException</c>.
    /// See <see cref="MakeSavesFail"/>.
    /// </summary>
    [Fact]
    public async Task DisposeReleasesTheSocketEvenWhenSavingStateFails()
    {
        var seed = Seed();
        var server = new BeagleTerm.SessionServer.SessionServer(seed);
        MakeSavesFail(server);
        await server.StartLocalAsync();
        var socketPath = server.LocalSocketPath;

        var fault = await Record.ExceptionAsync(() => server.DisposeAsync().AsTask());

        Assert.Null(fault);
        Assert.False(File.Exists(socketPath), "the listener's socket outlived a dispose whose save failed");
        var next = new BeagleTerm.SessionServer.SessionServer(seed);
        try
        {
            await next.StartLocalAsync(); // SocketInUseException before the fix
        }
        finally
        {
            await next.DisposeAsync();
        }
    }

    /// <summary>
    /// The same fault on the <c>server.shutdown</c> path: the ack says <c>stopping: true</c> and is
    /// written before the save, so a save that threw left a daemon that had promised to stop and
    /// never ran the stop hook — the caller's kill fallback was never going to run either.
    /// </summary>
    [Fact]
    public async Task AShutdownRequestStillStopsWhenSavingStateFails()
    {
        var server = IsolatedDaemon.Create();
        MakeSavesFail(server);
        var hook = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.EnableRemoteShutdown(reason => hook.TrySetResult(reason));
        try
        {
            await using var client = await DaemonWireClient.ConnectAsync(server);
            var ack = await client.RequestAsync("server.shutdown", new { reason = "save-fails" });
            Assert.True(ack.GetProperty("result").GetProperty("stopping").GetBoolean());

            Assert.Equal("save-fails", await hook.Task.WaitAsync(TestTimeouts.Hang));
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// The seeded socket lived in the per-USER socket directory, so the same seed in two test
    /// processes — another worktree's run, say — named the same socket, and whichever started
    /// second failed with <c>SocketInUseException</c>. The name still carries the pid, for a host that
    /// sets no socket root. The production name (port 0, <c>local-server</c>) is what discovery
    /// reconnects to and is untouched.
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
                InRunsSocketRoot($"local-server-{seed}-{Environment.ProcessId}"),
                server.SocketPath);
            Assert.NotEqual(BeagleTerm.Utilities.SocketPathBuilder.Build("local-server"), server.SocketPath);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    /// <summary>
    /// A daemon leaves its bind lock (<c>&lt;socket&gt;.bind</c>) beside its socket, on purpose. Every test daemon has a
    /// socket name of its own, so in the user's shared socket directory each one left a file for good. Judged by these
    /// daemons' own names, not by a count: other runs on the machine use the shared directory too.
    /// </summary>
    [Fact]
    public async Task TestDaemonsLeaveNoBindLockInTheSharedSocketDirectory()
    {
        var shared = Path.GetDirectoryName(BeagleTerm.Utilities.SocketPathBuilder.Build("session-server"))!;
        var seeded = new BeagleTerm.SessionServer.SessionServer(Seed());
        var remote = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        try
        {
            await seeded.StartLocalAsync();
            await remote.StartAsync();

            foreach (var socket in new[] { seeded.SocketPath, remote.SocketPath })
            {
                Assert.Equal(Path.GetDirectoryName(InRunsSocketRoot("x")), Path.GetDirectoryName(socket));
                Assert.True(File.Exists(socket + ".bind"), $"no bind lock beside {socket}: this test checks the wrong file");
                Assert.False(File.Exists(Path.Combine(shared, Path.GetFileName(socket) + ".bind")),
                    $"a test daemon left its bind lock in the shared socket directory {shared}");
            }
        }
        finally
        {
            await seeded.DisposeAsync();
            await remote.DisposeAsync();
        }
    }

    /// <summary>
    /// A directory where the terminal names file goes, and a title still to be written there: the save
    /// that <c>SaveState</c> waits for fails, deterministically.
    /// </summary>
    private static void MakeSavesFail(BeagleTerm.SessionServer.SessionServer server)
    {
        Directory.CreateDirectory(Path.Combine(server.IsolatedStateRootForTests!, "terminal-names.json"));
        server.ProcessHandlerForTests.NameMemory.Remember("claude:save-fails", "a title");
    }

    /// <summary>The path the product's own rule gives a socket under this run's socket root.</summary>
    private static string InRunsSocketRoot(string name) => BeagleTerm.Utilities.SocketPathBuilder.Build(name,
        BeagleTerm.Utilities.SocketPathBuilder.CurrentInputs(BeagleTerm.Utilities.PathSettings.Current)
            with { RuntimeRoot = TestDaemonStateIsolation.SocketRoot });
}
