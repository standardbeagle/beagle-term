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

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// <c>psremote://…?transport=ssh</c> against the Docker SSH fixture (port 2232, user testuser,
/// <c>tests/playwright/fixtures/ssh/test_key</c>; its sshd serves the <c>powershell</c> subsystem).
/// A real remote runspace, opened and owned by a daemon session manager: objects arrive as
/// objects, and a dropped link is reopened with the console saying what was lost.
///
/// Skips when the fixture is not up (run tests/playwright/fixtures/ssh/setup.sh). Host keys are
/// checked against a temp known_hosts only (security rule 4).
/// </summary>
[Trait("Category", "Integration")]
[Collection("SshFixture")]
public sealed class PsRemoteSshIntegrationTests : IDisposable
{
    // The shared fixture by default; a run may point these at a private container of the same
    // image (BEAGLE_PSREMOTE_SSH_PORT / BEAGLE_PSREMOTE_SSH_CONTAINER) so it does not touch the
    // fixtures another run owns.
    private static readonly int FixturePort =
        int.TryParse(Environment.GetEnvironmentVariable("BEAGLE_PSREMOTE_SSH_PORT"), out var p) ? p : 2232;
    private static readonly string FixtureContainer =
        Environment.GetEnvironmentVariable("BEAGLE_PSREMOTE_SSH_CONTAINER") is { Length: > 0 } c ? c : "beagleterm-ssh-fixture";
    private readonly ITestOutputHelper _output;
    private readonly string? _oldKnownHosts = Environment.GetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable);
    private readonly string _dir;
    private readonly string _keyFile;

    public PsRemoteSshIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "bt-psremote-ssh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "known_hosts"), "");
        Environment.SetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable, Path.Combine(_dir, "known_hosts"));
        // ssh refuses a private key others can read: a private copy, mode 600.
        _keyFile = Path.Combine(_dir, "test_key");
        File.Copy(Path.Combine(RepoRoot(), "tests", "playwright", "fixtures", "ssh", "test_key"), _keyFile);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable, _oldKnownHosts);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private PsRemoteTransportConfig Config() => (PsRemoteTransportConfig)TransportConfig.Parse(
        $"psremote://testuser@127.0.0.1:{FixturePort}?transport=ssh&keyfile={Uri.EscapeDataString(_keyFile)}")!;

    [SkippableFact]
    public async Task OpenChannel_GetProcess_ArrivesAsObjects()
    {
        Skip.IfNot(SshFixture.IsReachable(FixturePort), "SSH fixture not reachable — run tests/playwright/fixtures/ssh/setup.sh");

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
        Skip.IfNot(SshFixture.IsReachable(FixturePort), "SSH fixture not reachable — run tests/playwright/fixtures/ssh/setup.sh");
        Skip.IfNot(DockerCanReach(FixtureContainer), "docker cannot reach the fixture container to cut the link");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var channel = await PsRemoteChannel.OpenAsync(Config(), null, "it-drop", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, Config().Uri!);

        await sm.ExecuteAsync("$global:marker = 'before'; Set-Location /tmp", _ => { }, _ => { }, _ => { }, cts.Token);
        Assert.Equal("/tmp", sm.Cwd);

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
        Assert.Equal("/tmp", sm.Cwd);
    }

    private static bool DockerCanReach(string container)
    {
        try { return Docker($"inspect -f {{{{.State.Running}}}} {container}") == 0; }
        catch { return false; }
    }

    private static int Docker(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("docker", args)
        {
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
