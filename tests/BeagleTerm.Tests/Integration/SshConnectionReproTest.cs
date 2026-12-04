using System.Net.Sockets;
using BeagleTerm.Pty.Transport;
using Tmds.Ssh;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

[Trait("Category", "Live")]
public class SshConnectionReproTest
{
    private const string SshAlias = "basebox";

    private readonly ITestOutputHelper _output;

    public SshConnectionReproTest(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task TmdsSsh_ExactProbeCommand_ShouldWork()
    {
        var config = TransportConfig.Parse($"workspace://{SshAlias}") as WorkspaceTransportConfig;
        Assert.NotNull(config);

        var destination = SshDestinationBuilder.Build(config);
        var settings = SshSettingsBuilder.Build(config, null);
        using var client = new SshClient(destination, settings);
        await client.ConnectAsync();
        _output.WriteLine("SSH connected");

        // The exact probe command from WorkspaceConnection.ProbeSshAsync
        var probeCmd =
            "echo \"ARCH=$(uname -m)\"; " +
            "echo \"DOTNET_VERSION=$(dotnet --version 2>/dev/null || echo MISSING)\"; " +
            "echo \"HOME=$HOME\"; " +
            "echo \"VERSION_SC=$(cat ~/.beagle-term/.version 2>/dev/null || echo MISSING)\"; " +
            "echo \"VERSION_FD=$(cat ~/.beagle-term/.version-fd 2>/dev/null || echo MISSING)\"; " +
            "{ test -f ~/.beagle-term/workspace-server || test -f ~/.beagle-term/BeagleTerm.SessionServer.dll; } && echo \"BINARY=EXISTS\" || echo \"BINARY=MISSING\"; " +
            "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; _BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; SOCK=\"$_BD/session-server.sock\"; " +
            "_PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
            "if [ -S \"$SOCK\" ] && ! kill -0 \"$_PID\" 2>/dev/null; then rm -f \"$SOCK\"; fi; " +
            "[ -S \"$SOCK\" ] && echo \"SOCKET=RUNNING\" || echo \"SOCKET=STOPPED\"";

        _output.WriteLine($"Command length: {probeCmd.Length}");

        // Test with ReadAsStream (what the fix uses)
        _output.WriteLine("--- ReadAsStream ---");
        try
        {
            using var p = await client.ExecuteAsync(probeCmd);
            using var stream = p.ReadAsStream(StderrHandler.Ignore);
            using var reader = new StreamReader(stream);
            var output = await reader.ReadToEndAsync();
            _output.WriteLine($"stdout:\n{output.TrimEnd()}");
            var exitCode = await p.GetExitCodeAsync();
            _output.WriteLine($"exit code: {exitCode}");
        }
        catch (Exception ex)
        {
            _output.WriteLine($"FAILED: {ex.GetType().Name}: {ex.Message}");
            _output.WriteLine($"Stack: {ex.StackTrace}");
            throw;
        }

        // Test with ReadToEndAsStringAsync (the original code)
        _output.WriteLine("--- ReadToEndAsStringAsync ---");
        try
        {
            using var p2 = await client.ExecuteAsync(probeCmd);
            var (stdout2, stderr2) = await p2.ReadToEndAsStringAsync(readStdout: true, readStderr: true);
            _output.WriteLine($"stdout:\n{stdout2.TrimEnd()}");
            var exitCode2 = await p2.GetExitCodeAsync();
            _output.WriteLine($"exit code: {exitCode2}");
        }
        catch (Exception ex)
        {
            _output.WriteLine($"FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [SkippableFact]
    public async Task ConnectToBeagleAb_ShouldSucceed()
    {
        var config = TransportConfig.Parse($"workspace://{SshAlias}") as WorkspaceTransportConfig;
        Assert.NotNull(config);

        // Real-host test: skip (don't fail) when the aliased host is unreachable — e.g.
        // off-network/VPN — so an absent host yields a visible skip, not a timeout failure.
        Skip.IfNot(IsHostReachable(config.Hostname, config.Port),
            $"Host {config.Hostname}:{config.Port} (alias {SshAlias}) not reachable — skipping live connection test.");

        using var connection = new WorkspaceConnection(config);
        // Real remote bootstrap (daemon deploy + start + runspace warm-up) over the VPN
        // needs well past 10s cold; keep a generous budget so a reachable host gets a fair
        // chance to complete rather than tripping the stage timeout mid-bootstrap.
        using var cts = TestTimeouts.HangToken();

        var progress = new Progress<ConnectionProgress>(p =>
            _output.WriteLine($"[{p.Stage}] {p.Message}"));

        try
        {
            await connection.ConnectAsync(cts.Token, progress);
            _output.WriteLine($"State: {connection.State}");
            _output.WriteLine($"RemoteRid: {connection.RemoteRid}");

            var response = await connection.SendRequestAsync("session.list", ct: cts.Token);
            _output.WriteLine($"session.list: isError={response.IsError}");

            Assert.Equal(WorkspaceConnectionState.Connected, connection.State);
        }
        catch (Exception ex)
        {
            _output.WriteLine($"FAILED: {ex.GetType().Name}: {ex.Message}");
            _output.WriteLine($"Stack: {ex.StackTrace}");
            throw;
        }
    }

    /// <summary>Quick TCP-connect probe so an unreachable host skips fast instead of timing out.</summary>
    private static bool IsHostReachable(string host, int port, int timeoutMs = 2000)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(host, port);
            return connect.Wait(timeoutMs) && client.Connected;
        }
        catch
        {
            return false;
        }
    }
}
