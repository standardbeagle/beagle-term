using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Tmds.Ssh;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// The <c>beagle-test-ssh-noserver</c> fixture (port 2225), put into a KNOWN state before a test
/// relies on it.
///
/// <para>
/// The container is declared "SSH, .NET, no session server", and the tests that use it assumed a
/// connect to it fails. It does not stay that way: a host without a server is DEPLOYED to (the
/// product's behaviour — see the "no workspace server" group in <c>ssh-pty.spec.ts</c>), so after
/// any E2E run the container holds a deployed server and a running daemon, and every one of those
/// tests connected successfully and failed. Their outcome was a function of what had run before.
/// </para>
///
/// <para>
/// So a test now says which host it needs, and gets it, over the same SSH client a connect builds
/// (<see cref="WorkspaceConnection.CreateSshClientForTestAsync"/>):
/// <list type="bullet">
///   <item><see cref="MakePristineAsync"/> — no daemon, no <c>~/.beagle-term</c>, no socket, no
///     deploy lock. With nothing embedded beside the test binary (see
///     <see cref="AssertNothingEmbeddedToDeploy"/>), a connect reaches
///     <c>RemoteConnectionBase.RunBootstrapSequenceAsync</c>'s <c>ServerNotFound</c> branch.</item>
///   <item><see cref="PlantFailingServerAsync"/> — a pristine host plus a <c>workspace-server</c>
///     that prints a marker and exits. The probe sees a binary and no socket, so the connect takes
///     the deploy lock and runs the shared <c>DaemonStartScript</c>, which reports <c>FAILED:</c>
///     with the marker as the log's head — the daemon-start failure path, end to end.</item>
/// </list>
/// Both are real code paths of the connect, reached by establishing their preconditions on a real
/// host — not by pointing at a closed port, which would fail in <c>ssh:connect</c> and exercise
/// nothing past it. <see cref="MakePristineAsync"/> again afterwards leaves the container in its
/// declared state. Every user of this host is in the serial <c>SshFixture</c> collection, so no
/// two of them reshape it at once.
/// </para>
/// </summary>
internal static class NoServerHost
{
    public const string Alias = "beagle-test-ssh-noserver";
    public const int Port = 2225;

    /// <summary>Null when the fixture is usable; otherwise why not, for <c>Skip.If</c>.</summary>
    public static string? Unavailable(out WorkspaceTransportConfig? config)
    {
        config = TransportConfig.Parse($"workspace://{Alias}") as WorkspaceTransportConfig;
        if (config is null)
            return $"Could not parse workspace://{Alias} -- run tests/playwright/fixtures/ssh/setup.sh";
        // The alias must resolve to the fixture: an ssh config with no Host block for it leaves the
        // alias as the host name and port 22, and a port-2225 listener that happens to be up on this
        // machine (another checkout's fixtures, another runner's) would pass the probe below while every
        // connect failed with "No such host is known".
        if (config.Port != Port || string.Equals(config.Hostname, Alias, StringComparison.OrdinalIgnoreCase))
            return $"workspace://{Alias} resolves to {config.Hostname}:{config.Port}, not the fixture on port {Port} " +
                "-- no ssh config Host block for it; run tests/playwright/fixtures/ssh/setup.sh";
        if (!SshFixture.IsReachable(Port, timeoutMs: 2_000))
            return $"SSH no-server fixture not reachable on port {Port} -- run tests/playwright/fixtures/ssh/setup.sh";
        return null;
    }

    /// <summary>
    /// The test binary carries no session-server payload (it is published into the app's output,
    /// never the test project's), so <c>SelectEmbeddedServer</c> finds nothing and a connect cannot
    /// deploy. Both host states above depend on that; if it ever changes, the connect would deploy
    /// a real server and these tests would be testing something else — fail, do not drift.
    /// </summary>
    public static void AssertNothingEmbeddedToDeploy()
    {
        foreach (var fd in new[] { false, true })
            Assert.True(ServerDeployment.FindEmbeddedServerDir("linux-x64", fd) is null,
                $"The test binary now carries an embedded linux-x64{(fd ? "-fd" : "")} payload; a connect to " +
                $"{Alias} would deploy it instead of failing. These tests need a different failure seam.");
    }

    // Bracket patterns: a pkill/pgrep pattern must not match the `sh -c` running it (AGENTS.md).
    private const string DaemonPattern = "[S]essionServer.dll --daemon|[w]orkspace-server --daemon";

    private static readonly string ResetScript =
        RemoteConnectionBase.RemoteSocketPathPrologue + "; " +
        RemoteConnectionBase.KillDaemonByPidFileScript + "; " +
        $"pkill -f '{DaemonPattern}' 2>/dev/null; " +
        $"_i=0; while [ $_i -lt 20 ] && pgrep -f '{DaemonPattern}' >/dev/null 2>&1; do sleep 0.25; _i=$((_i+1)); done; " +
        $"pkill -9 -f '{DaemonPattern}' 2>/dev/null; " +
        $"rm -rf \"$HOME/{RemoteConnectionBase.RemoteServerDirName}\" \"$HOME/.beagle-term.deploy.lock\"; " +
        "rm -f \"$SOCK\" \"${SOCK%.sock}.pid\" \"${SOCK%.sock}.sock.key\"; " +
        $"if [ -e \"$HOME/{RemoteConnectionBase.RemoteServerDirName}\" ] || [ -S \"$SOCK\" ] || " +
        $"pgrep -f '{DaemonPattern}' >/dev/null 2>&1; then echo DIRTY; else echo PRISTINE; fi";

    /// <summary>No daemon, no server directory, no socket, no deploy lock.</summary>
    public static async Task MakePristineAsync(WorkspaceTransportConfig config, ITestOutputHelper output)
    {
        var result = await RunAsync(config, ResetScript);
        output.WriteLine($"[{Alias}] reset: {result.Trim()}");
        Assert.Contains("PRISTINE", result);
    }

    /// <summary>
    /// A pristine host whose <c>~/.beagle-term/workspace-server</c> prints <paramref name="marker"/>
    /// and exits 3 — a server binary that is present and cannot start.
    /// </summary>
    public static async Task PlantFailingServerAsync(
        WorkspaceTransportConfig config, string marker, ITestOutputHelper output)
    {
        Assert.Matches("^[A-Za-z0-9-]+$", marker);
        await MakePristineAsync(config, output);
        var dir = $"\"$HOME/{RemoteConnectionBase.RemoteServerDirName}\"";
        var bin = $"\"$HOME/{RemoteConnectionBase.RemoteServerDirName}/workspace-server\"";
        var result = await RunAsync(config,
            $"mkdir -p {dir} && printf '%s\\n' '#!/bin/sh' 'echo {marker}' 'exit 3' > {bin} && chmod +x {bin} && echo PLANTED");
        output.WriteLine($"[{Alias}] plant failing server: {result.Trim()}");
        Assert.Contains("PLANTED", result);
    }

    private static async Task<string> RunAsync(WorkspaceTransportConfig config, string command)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var connection = new WorkspaceConnection(config);
        using var client = await connection.CreateSshClientForTestAsync(cts.Token);
        await client.ConnectAsync(cts.Token);
        using var process = await client.ExecuteAsync(command, cancellationToken: cts.Token);
        var (stdout, _) = await process.ReadToEndAsStringAsync(readStdout: true, readStderr: false, cts.Token)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        return stdout;
    }
}
