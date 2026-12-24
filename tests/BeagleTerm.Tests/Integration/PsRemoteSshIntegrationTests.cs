using System.Diagnostics;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PsRemote;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// <c>psremote://…?transport=ssh</c> against the Docker SSH fixture (port 2232, user testuser,
/// <c>tests/playwright/fixtures/ssh/test_key</c>; its sshd serves the <c>powershell</c> subsystem).
/// A real remote runspace, opened and owned by a daemon session manager: objects arrive as
/// objects, and a dropped link is reopened with the console saying what was lost.
///
/// Skips when this run has no fixture (run tests/playwright/fixtures/ssh/setup.sh). "A listener on
/// 127.0.0.1:2232" is not that: on a CI runner that is also an E2E box, another account's fixture
/// answers there while this account has none of the fixture's state, and the connect failed with
/// "The SSH transport process has abruptly terminated". So the fixture is proven the way every other
/// SSH fixture test proves it (<see cref="SshFixture.Unavailable{TConfig}"/>: the
/// <c>beagle-test-ssh</c> alias resolves to the fixture's port through this process's ssh config),
/// unless the run named a private container with <c>BEAGLE_PSREMOTE_SSH_PORT</c>. Host keys are
/// checked against a temp known_hosts only (security rule 4).
/// </summary>
[Trait("Category", "Integration")]
[Collection("SshFixture")]
public sealed class PsRemoteSshIntegrationTests : IDisposable
{
    // The shared fixture by default; a run may point these at a private container of the same
    // image (BEAGLE_PSREMOTE_SSH_PORT / BEAGLE_PSREMOTE_SSH_CONTAINER) so it does not touch the
    // fixtures another run owns.
    private static readonly int? PrivatePort =
        int.TryParse(Environment.GetEnvironmentVariable("BEAGLE_PSREMOTE_SSH_PORT"), out var p) ? p : null;
    private static readonly int FixturePort = PrivatePort ?? 2232;
    private const string FixtureAlias = "beagle-test-ssh";
    private static readonly string FixtureContainer =
        Environment.GetEnvironmentVariable("BEAGLE_PSREMOTE_SSH_CONTAINER") is { Length: > 0 } c ? c : "beagleterm-ssh-fixture";
    private readonly ITestOutputHelper _output;
    private readonly string? _oldKnownHosts = Environment.GetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable);
    private readonly TestTempDir _temp = TestTempDir.Create("psremote-ssh");
    private string _dir => _temp.Path;
    private readonly string _keyFile;

    public PsRemoteSshIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        File.WriteAllText(Path.Combine(_dir, "known_hosts"), "");
        Environment.SetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable, Path.Combine(_dir, "known_hosts"));
        // ssh refuses a private key others can read: a private copy, owner-only from the moment it
        // exists (mode 600; on Windows an ACL of this user alone, not whatever %TEMP% grants).
        _keyFile = Path.Combine(_dir, "test_key");
        OwnerOnlyFile.WriteAllText(_keyFile,
            File.ReadAllText(Path.Combine(RepoRoot(), "tests", "playwright", "fixtures", "ssh", "test_key")));
    }

    /// <summary>Null when this run has the fixture; otherwise why not, for <c>Skip.If</c>.</summary>
    private static string? FixtureUnavailable() => PrivatePort is { } port
        ? (SshFixture.IsReachable(port) ? null : $"private SSH fixture not reachable at 127.0.0.1:{port}")
        : SshFixture.Unavailable("workspace", FixtureAlias, FixturePort, out WorkspaceTransportConfig? _);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable, _oldKnownHosts);
        _temp.Dispose();
    }

    private PsRemoteTransportConfig Config() => (PsRemoteTransportConfig)TransportConfig.Parse(
        $"psremote://testuser@127.0.0.1:{FixturePort}?transport=ssh&keyfile={Uri.EscapeDataString(_keyFile)}")!;

    [SkippableFact]
    public async Task OpenChannel_GetProcess_ArrivesAsObjects()
    {
        var unavailable = FixtureUnavailable();
        Skip.If(unavailable is not null, unavailable);

        using var cts = TestTimeouts.HangToken();
        var channel = await PsRemoteChannel.OpenAsync(Config(), null, "it-objects", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, Config().Uri!);

        Assert.Equal(ConnectionKind.PsRemote, sm.ConnectionKind);
        var info = sm.GetEnvironmentInfo();
        _output.WriteLine($"remote: {info.User}@{info.Hostname} {info.Platform} ps {info.PsVersion} cwd {sm.Cwd}");
        Assert.Equal("Unix", info.Platform);
        Assert.Equal("testuser", info.User);

        var objects = new List<ObjectData>();
        var text = new List<OutputBlock>();
        var errors = new List<string>();
        await sm.ExecuteAsync("Get-Process | Select-Object -First 3", text.Add, objects.Add, errors.Add, cts.Token)
            .WaitAsync(cts.Token);

        Assert.Empty(errors);
        Assert.Equal(3, objects.Count);
        // Objects, with their properties, not lines of text.
        Assert.All(objects, o => Assert.NotEmpty(o.Properties));
        Assert.All(objects, o => Assert.Contains(o.Properties!, p => p.Key is "Id" or "ProcessName"));
        Assert.Equal(0, sm.LastExitCode);

        // A program that needs a terminal is refused, naming SSH as the way to run it.
        var refused = await Assert.ThrowsAsync<PsRemoteException>(() =>
            sm.ExecuteAsync("vim notes.txt", _ => { }, _ => { }, _ => { }, cts.Token));
        Assert.Contains("workspace://127.0.0.1", refused.Message);
    }

    [SkippableFact]
    public async Task DroppedLink_IsReopened_AndTheConsoleSaysStateWasLost()
    {
        var unavailable = FixtureUnavailable();
        Skip.If(unavailable is not null, unavailable);
        Skip.IfNot(DockerCanReach(FixtureContainer), "docker cannot reach the fixture container to cut the link");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var channel = await PsRemoteChannel.OpenAsync(Config(), null, "it-drop", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, Config().Uri!);

        await sm.ExecuteAsync("$global:marker = 'before'; Set-Location /usr", _ => { }, _ => { }, _ => { }, cts.Token);
        Assert.Equal("/usr", sm.Cwd);

        // Cut the link from the server side: the remote pwsh serving this session dies.
        var killed = Docker($"exec {FixtureContainer} pkill -f \"[p]wsh -sshs\"");
        _output.WriteLine($"pkill exit {killed}");

        // The manager notices, reopens, and writes the System entry that says what was lost.
        HistoryEntryModel? entry = null;
        while (entry is null)
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(250, cts.Token);
            entry = sm.Console.GetHistory().FirstOrDefault(e =>
                e.Kind == HistoryEntryKind.System && System.Text.Json.JsonSerializer.Serialize(e.Data).Contains("psremote-reopened"));
        }
        Assert.Contains("NEW one", System.Text.Json.JsonSerializer.Serialize(entry.Data));

        // The new session works, starts where the old one was, and has none of its variables.
        var output = new List<ObjectData>();
        var lines = new List<OutputBlock>();
        await sm.ExecuteAsync("\"marker=[$global:marker]\"", lines.Add, output.Add, _ => { }, cts.Token);
        var said = string.Join("\n", lines.Select(l => l.Content)) + string.Join("\n", output.Select(o => o.DisplayName));
        _output.WriteLine(said);
        Assert.Contains("marker=[]", said);
        Assert.Equal("/usr", sm.Cwd);
    }

    private static bool DockerCanReach(string container)
    {
        try { return Docker($"inspect -f {{{{.State.Running}}}} {container}") == 0; }
        catch { return false; }
    }

    private static int Docker(string args)
    {
        using var p = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("docker"), args)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { } return -1; }
        return p.ExitCode;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
