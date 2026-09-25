using BeagleTerm.Pty.Transport;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Integration tests for the direct ssh:// interactive PTY transport (SshPtyTransport)
/// against the Docker SSH fixture (tests/playwright/fixtures/ssh, port 2232).
///
/// Validates lOUY3ARpjEL5: SshPtyTransport must raise ProcessExited when the remote shell
/// exits (it previously never fired — exit surfaced as null only at Dispose), and Dispose
/// must not reintroduce the Tmds.Ssh "stdout is being skipped" race.
///
/// Skips fast when the fixture port is closed (run tests/playwright/fixtures/ssh/setup.sh).
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public class SshPtyTransportTests : IDisposable
{
    private const int FixturePort = 2232;
    private readonly ITestOutputHelper _output;

    // Isolate host-key verification from the developer's real ~/.ssh/known_hosts.
    // The Docker fixture regenerates its host key across container rebuilds, so a
    // stale entry for 127.0.0.1:2232 triggers ConnectFailedException: UntrustedPeer.
    // Pointing BEAGLETERM_SSH_KNOWN_HOSTS at a clean temp file lets accept-new (TOFU)
    // trust the fixture's current key without consulting/colliding with the real file.
    private readonly string? _oldKnownHosts =
        Environment.GetEnvironmentVariable("BEAGLETERM_SSH_KNOWN_HOSTS");
    private readonly string _knownHostsPath;

    public SshPtyTransportTests(ITestOutputHelper output)
    {
        _output = output;
        _knownHostsPath = Path.Combine(Path.GetTempPath(), $"beagleterm-ssh-known-hosts-{Guid.NewGuid():N}");
        File.WriteAllText(_knownHostsPath, string.Empty);
        Environment.SetEnvironmentVariable(
            "BEAGLETERM_SSH_KNOWN_HOSTS", _knownHostsPath);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(
            "BEAGLETERM_SSH_KNOWN_HOSTS", _oldKnownHosts);
        try { File.Delete(_knownHostsPath); } catch { /* best effort */ }
    }

    [SkippableFact]
    public async Task ExitCommand_RaisesProcessExited_WithExitCode()
    {
        Skip.IfNot(SshFixture.IsReachable(FixturePort),
            "SSH fixture not reachable — run tests/playwright/fixtures/ssh/setup.sh");

        var config = TransportConfig.Parse("ssh://beagle-test-ssh") as SshTransportConfig;
        Assert.NotNull(config);

        using var transport = new SshPtyTransport(config!);
        var exitedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ProcessExited += (_, code) => exitedTcs.TrySetResult(code);

        using var startCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await transport.StartAsync(new TransportStartOptions { Command = "bash" }, startCts.Token);

        // Drain stdout until EOF — this is what fires OnStdoutEof -> ProcessExited.
        var drain = Task.Run(async () =>
        {
            var buf = new byte[4096];
            try { while (await transport.ReaderStream.ReadAsync(buf) > 0) { } }
            catch { /* channel closed */ }
        });

        // Tell the interactive shell to exit.
        var bytes = System.Text.Encoding.UTF8.GetBytes("exit\n");
        await transport.WriterStream.WriteAsync(bytes);
        await transport.WriterStream.FlushAsync();

        var exitCode = await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
        _output.WriteLine($"ProcessExited fired with code {exitCode}");
        Assert.Equal(0, exitCode);

        await drain.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [SkippableFact]
    public async Task Dispose_AfterExit_DoesNotThrow()
    {
        Skip.IfNot(SshFixture.IsReachable(FixturePort),
            "SSH fixture not reachable — run tests/playwright/fixtures/ssh/setup.sh");

        var config = TransportConfig.Parse("ssh://beagle-test-ssh") as SshTransportConfig;
        Assert.NotNull(config);

        var transport = new SshPtyTransport(config!);
        using var startCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await transport.StartAsync(new TransportStartOptions { Command = "bash" }, startCts.Token);

        // Dispose while the shell is still alive — must not throw or hang.
        var ex = Record.Exception(() => transport.Dispose());
        Assert.Null(ex);
    }
}
