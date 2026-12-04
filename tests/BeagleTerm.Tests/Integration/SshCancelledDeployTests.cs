using BeagleTerm.Pty.Transport;
using Tmds.Ssh;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// A cancelled SSH deploy, against a real sshd (the Docker fixture). Cancelling a connect closes the
/// deploy exec's channel — and a non-PTY command gets no SIGHUP from that, so the extract went on
/// writing the server directory after the lock was released, under whatever deploy took it next.
/// The deploy records its process group in the held lock (<c>RecordDeployerScript</c>) and the
/// release ends it (<c>RemoveDeployLockScript</c>). Both halves are shown here on a real channel:
/// the survivor the bug left, and the release that now ends it.
///
/// Prerequisites: tests/playwright/fixtures/ssh/setup.sh (alias beagle-test-ssh → 127.0.0.1:2232).
/// </summary>
[Trait("Category", "SshIntegration")]
[Collection("SshFixture")]
public sealed class SshCancelledDeployTests
{
    private const string SshAlias = "beagle-test-ssh";
    private const int FixturePort = 2232;
    private readonly ITestOutputHelper _output;

    public SshCancelledDeployTests(ITestOutputHelper output) => _output = output;

    private static async Task<string> RunAsync(SshClient client, string command)
    {
        using var process = await client.ExecuteAsync(command);
        var (stdout, _) = await process.ReadToEndAsStringAsync(readStdout: true, readStderr: false)
            .AsTask().WaitAsync(TestTimeouts.Hang);
        return stdout;
    }

    [SkippableFact]
    public async Task ReleasingTheLock_EndsADeployWhoseChannelWasClosed()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "SSH fixture tests require Windows (Docker runs in WSL)");
        var unavailable = SshFixture.Unavailable("workspace", SshAlias, FixturePort, out WorkspaceTransportConfig? config);
        Skip.If(unavailable is not null, unavailable);

        using var connection = new WorkspaceConnection(config!);
        SshClient client;
        try
        {
            using var cts = TestTimeouts.HangToken();
            client = await connection.CreateSshClientForTestAsync(cts.Token);
            await client.ConnectAsync(cts.Token);
        }
        catch (Exception ex)
        {
            Skip.If(true, $"SSH fixture not reachable ({ex.GetType().Name}) — run tests/playwright/fixtures/ssh/setup.sh");
            return;
        }

        using (client)
        {
            var seconds = 700 + Random.Shared.Next(200);
            var marker = $"sleep {seconds}";
            // The bracket form: `pgrep -af 'sleep N'` matches its own `sh -c` command line (AGENTS.md).
            var probe = $"pgrep -af '[s]leep {seconds}' || true";
            var owner = DeployLockOwner.ForThisProcess();
            try
            {
                // Hold the lock as a connect does, then start the deploy exec: it records its group
                // and "extracts" (sleeps) the way the real deploy chain runs while holding the lock.
                var taken = await RunAsync(client, RemoteConnectionBase.AcquireDeployLockScript(owner, waitSeconds: 30));
                Assert.True(RemoteConnectionBase.ParseDeployLockAcquired(taken), taken);

                var deploy = await client.ExecuteAsync(RemoteConnectionBase.RecordDeployerScript + "; " + marker);
                // Wait for the deploy exec to be running (bounded only by the hang bound), rather
                // than sleep 1.5s and hope a loaded host had started it by then.
                var startedBy = DateTime.UtcNow + TestTimeouts.Hang;
                string running;
                while (!(running = await RunAsync(client, probe)).Contains(marker) && DateTime.UtcNow < startedBy)
                    await Task.Delay(250);
                Assert.Contains(marker, running);

                // The connect is cancelled: its channel closes. The deploy does NOT end with it.
                deploy.Dispose();
                await Task.Delay(1_500);
                var afterClose = await RunAsync(client, probe);
                _output.WriteLine($"after the channel closed: {afterClose.Trim()}");
                Assert.Contains(marker, afterClose);

                // The release — what the cancelled connect runs in its finally — ends it.
                await RunAsync(client, RemoteConnectionBase.RemoveDeployLockScript(owner.Token));
                var deadline = DateTime.UtcNow + TestTimeouts.Hang;
                string survivors;
                do
                {
                    await Task.Delay(250);
                    survivors = await RunAsync(client, probe);
                } while (survivors.Contains(marker) && DateTime.UtcNow < deadline);
                Assert.DoesNotContain(marker, survivors);
                Assert.Contains("gone", await RunAsync(client,
                    "[ -d \"$HOME/.beagle-term.deploy.lock\" ] && echo held || echo gone"));
            }
            finally
            {
                await RunAsync(client, $"pkill -f '[s]leep {seconds}' || true; " + RemoteConnectionBase.RemoveDeployLockScript(owner.Token));
            }
        }
    }
}
