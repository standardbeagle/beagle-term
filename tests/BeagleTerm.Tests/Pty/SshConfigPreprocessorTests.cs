using System.Net;
using System.Net.Sockets;
using BeagleTerm.Pty.Transport;
using Tmds.Ssh;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// <c>Match exec</c> in an SSH config. Tmds.Ssh throws "Unsupported attribute: exec" on it, so a
/// single such line anywhere in <c>~/.ssh/config</c> failed every SSH connect — reported as "the
/// host could not be reached". <see cref="SshConfigPreprocessor"/> decides the criterion the way
/// ssh does and hands Tmds.Ssh a copy it can read. Every config here is a temp file; nothing
/// under the user's <c>~/.ssh</c> is read or written.
/// </summary>
public sealed class SshConfigPreprocessorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("beagle-sshcfg-").FullName;
    private readonly string _out;

    public SshConfigPreprocessorTests() => _out = Path.Combine(_dir, "out");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static readonly SshConfigPreprocessor.MatchContext Box =
        new("basebox", "beagle", 22, "jdoe");

    private string Config(string text, string name = "config")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text.Replace("\r\n", "\n"));
        return path;
    }

    private (string Text, List<string> Ran) Prepare(string config, Func<string, bool> exec,
        SshConfigPreprocessor.MatchContext? context = null)
    {
        var ran = new List<string>();
        var paths = SshConfigPreprocessor.Prepare([config], context ?? Box,
            cmd => { ran.Add(cmd); return exec(cmd); }, _out);
        return (File.ReadAllText(Assert.Single(paths)), ran);
    }

    [Fact]
    public void AConfigWithoutExec_IsHandedOverUntouched()
    {
        var config = Config("Host basebox\n  HostName 10.0.0.1\nMatch originalhost basebox\n  User x\n");
        IReadOnlyList<string> paths = [config];

        Assert.Same(paths, SshConfigPreprocessor.Prepare(paths, Box, _ => throw new InvalidOperationException("ran"), _out));
        Assert.False(Directory.Exists(_out));
    }

    /// <summary>
    /// Tmds.Ssh 0.19 let these through unread; since 0.20 it throws on them, so one in a
    /// <c>Host *</c> block would have failed every connect after the upgrade.
    /// </summary>
    [Theory]
    [InlineData("CheckHostIP yes")]
    [InlineData("CanonicalizeHostname always")]
    [InlineData("PermitLocalCommand=yes")]
    [InlineData("ClearAllForwardings yes")]
    [InlineData("KbdInteractiveAuthentication no")]
    public async Task ADirectiveTmdsSshRefusesAtThisValue_IsLeftOut_AndTheConnectIsAttempted(string line)
    {
        var config = Config($"Host *\n  {line}\n  User someone\n");

        Assert.Contains("Unsupported", (await ConnectErrorAsync([config])).ToString()); // why this exists

        var prepared = SshConfigPreprocessor.Prepare([config], Box, _ => true, _out);
        Assert.Equal("Host *\n  User someone\n", File.ReadAllText(Assert.Single(prepared)));
        Assert.DoesNotContain("Unsupported", (await ConnectErrorAsync(prepared)).ToString());
    }

    [Fact]
    public void ADirectiveAtTheValueTmdsSshAccepts_LeavesTheConfigUntouched()
    {
        IReadOnlyList<string> paths = [Config("Host *\n  CheckHostIP no\n  KbdInteractiveAuthentication yes\n")];

        Assert.Same(paths, SshConfigPreprocessor.Prepare(paths, Box, _ => true, _out));
    }

    /// <summary>What a real Tmds.Ssh client says, given this config and a port that resets the connection.</summary>
    private static async Task<Exception> ConnectErrorAsync(IReadOnlyList<string> configPaths)
    {
        using var rejecting = new RejectingLoopbackPort();
        using var client = new SshClient($"me@127.0.0.1:{rejecting.Port}",
            new SshConfigSettings { ConfigFilePaths = configPaths.ToList(), ConnectTimeout = TimeSpan.FromSeconds(30) });
        return (await Record.ExceptionAsync(() => client.ConnectAsync()))!;
    }

    [Fact]
    public void AnExecThatSucceeds_LeavesTheBlockApplying()
    {
        var (text, ran) = Prepare(Config(
            "Match originalhost basebox,100.64.0.10 exec \"tailscale ip -4 | findstr /l /b 100.64.0.11 >NUL\"\n" +
            "    HostName 127.0.0.1\n" +
            "Host basebox\n    HostName 100.64.0.10\n"), _ => true);

        Assert.Equal(["tailscale ip -4 | findstr /l /b 100.64.0.11 >NUL"], ran);
        Assert.Contains("Match all\n    HostName 127.0.0.1\n", text);
        Assert.Contains("Host basebox\n    HostName 100.64.0.10\n", text); // the rest, verbatim
        Assert.DoesNotContain("exec", text);
    }

    [Fact]
    public void AnExecThatFails_MakesTheBlockNeverApply()
    {
        var (text, _) = Prepare(Config("Match exec \"exit 1\"\n    HostName 127.0.0.1\n"), _ => false);

        Assert.StartsWith("Match " + SshConfigPreprocessor.NeverMatches + "\n    HostName 127.0.0.1\n", text);
    }

    [Fact]
    public void ANegatedExec_IsInverted()
    {
        Assert.StartsWith("Match all", Prepare(Config("Match !exec \"x\"\n"), _ => false).Text);
        Assert.StartsWith("Match " + SshConfigPreprocessor.NeverMatches, Prepare(Config("Match !exec \"x\"\n"), _ => true).Text);
    }

    [Theory]
    [InlineData("Match localuser someoneelse exec \"cmd\"")]          // the config's own guard
    [InlineData("Match originalhost other-box,10.9.9.9 exec \"cmd\"")]
    [InlineData("Match !originalhost basebox exec \"cmd\"")]
    public void ACriterionThatAlreadyFailed_StopsTheLine_BeforeItsCommandRuns(string line)
    {
        // ssh evaluates left to right and stops at the first false criterion. The user's config
        // relies on it: a cmd.exe-only command is guarded by the Windows user name so a WSL ssh
        // never runs it.
        var (text, ran) = Prepare(Config(line + "\n  HostName 127.0.0.1\n"), _ => true);

        Assert.Empty(ran);
        Assert.StartsWith("Match " + SshConfigPreprocessor.NeverMatches, text);
    }

    [Fact]
    public void CriteriaThatDependOnTheConfigsOwnState_AreLeftForTmdsSsh()
    {
        var (text, ran) = Prepare(Config("Match host *.internal exec \"cmd\" user beagle\n"), _ => true);

        Assert.Single(ran);
        Assert.StartsWith("Match host *.internal user beagle\n", text);
    }

    [Fact]
    public void ExecTokens_AreExpandedAsSshExpandsThem()
    {
        var (_, ran) = Prepare(Config("Match exec \"probe %h %n %p %r %u 100%%\"\n"), _ => true,
            new SshConfigPreprocessor.MatchContext("box", null, 2222, "me"));

        Assert.Equal(["probe box box 2222 me me 100%"], ran);
    }

    [Fact]
    public void AnIncludedFileUsingExec_IsRewrittenToo_AndTheUsersFilesAreNeverWritten()
    {
        var included = Config("Match exec \"inner\"\n  Port 2200\n", "conf.d-fleet");
        var top = Config("Include conf.d-*\nHost *\n  ServerAliveInterval 5\n");
        var before = (File.ReadAllText(top), File.ReadAllText(included));

        var (text, ran) = Prepare(top, _ => true);

        Assert.Equal(["inner"], ran);
        var include = Assert.Single(text.Split('\n'), l => l.StartsWith("Include ", StringComparison.Ordinal));
        var copy = include["Include ".Length..].Trim('"');
        Assert.StartsWith(_out, copy);
        Assert.StartsWith("Match all\n  Port 2200\n", File.ReadAllText(copy));
        Assert.Equal(before, (File.ReadAllText(top), File.ReadAllText(included)));
    }

    [Fact]
    public void AMatchCriterionNobodyKnows_IsReportedWithItsFile()
    {
        var config = Config("Match exec \"x\" frobnicate y\n");

        var ex = Assert.Throws<SshConfigException>(() => Prepare(config, _ => true));
        Assert.Equal("frobnicate", ex.Directive);
        Assert.Equal(config, ex.File);
    }

    [Fact]
    public void LocateDirective_NamesTheFileThatUsesIt()
    {
        var included = Config("Match localnetwork 10.0.0.0/8\n", "extra");
        var top = Config("Include extra\nHost a\n  HostName b\n");

        Assert.Equal(included, SshConfigPreprocessor.LocateDirective([top], "localnetwork"));
        Assert.Null(SshConfigPreprocessor.LocateDirective([top], "exec"));
    }

    [Fact]
    public void RunExec_UsesThePlatformShell_ExitZeroMatches()
    {
        Assert.True(SshConfigPreprocessor.RunExec("exit 0"));
        Assert.False(SshConfigPreprocessor.RunExec("exit 3"));
        // The shell's own syntax: a pipe and a redirect, as a real Match exec line has.
        Assert.True(SshConfigPreprocessor.RunExec(OperatingSystem.IsWindows()
            ? "echo 100.64.0.11| findstr /l /b 100.64.0 >NUL"
            : "echo 100.64.0.11 | grep -q ^100.64.0"));
    }

    [Fact]
    public void AnUnsupportedConfigError_IsAConfigFailure_NotAnUnreachableHost()
    {
        // The shape the installed app logged: a connect failure wrapping the parser's refusal.
        var tmds = new IOException("An exception occurred: Unsupported attribute: exec.",
            new NotImplementedException("Unsupported attribute: exec"));

        Assert.True(WorkspaceConnection.WrapWithPhaseContext(tmds, "ssh:connect", out var wrapped, "beagle@100.64.0.10"));
        var failure = Assert.IsType<ConnectionFailedException>(wrapped);
        Assert.Equal(ConnectionFailureReason.ConfigInvalid, failure.Reason);
        Assert.Contains("the SSH config uses 'exec'", failure.Message);
        Assert.DoesNotContain("could not be reached", failure.Message);
    }

    [Theory]
    [InlineData("exec", "C:\\Users\\me\\.ssh\\config", "'exec' in C:\\Users\\me\\.ssh\\config")]
    [InlineData("ex ec; rm", null, "a directive")]
    [InlineData("exec", "relative\\path", "'exec' that")]
    public void TheConfigFailureMessage_CarriesOnlyACheckedDirectiveAndFile(string directive, string? file, string expected)
    {
        if (!OperatingSystem.IsWindows() && file is not null) file = file.Replace('\\', '/').Replace("C:", "");
        if (!OperatingSystem.IsWindows()) expected = expected.Replace('\\', '/').Replace("C:", "");

        var message = ConnectionFailedException.SshConfigUnsupported(directive, file, host: "h").Message;

        Assert.Contains(expected, message);
        Assert.DoesNotContain("; rm", message);
        Assert.DoesNotContain("relative", message);
    }
}

/// <summary>
/// The same, through Tmds.Ssh itself: a connect resolves a config that uses <c>Match exec</c>
/// instead of throwing on it, and the block applies exactly when the command exits 0. Driven
/// against loopback ports that reset every connection (<see cref="RejectingLoopbackPort"/>), so the
/// error says which port the config chose.
/// </summary>
[Collection("ProcessEnvironment")] // sets BEAGLETERM_SSH_CONFIG
public sealed class SshConfigMatchExecConnectTests : IDisposable
{
    private readonly string? _oldConfig = Environment.GetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable);
    private readonly string _dir = Directory.CreateTempSubdirectory("beagle-sshcfg-connect-").FullName;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, _oldConfig);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        foreach (var port in _ports) port.Dispose();
    }

    private readonly List<RejectingLoopbackPort> _ports = [];

    private int ClosedPort()
    {
        var port = new RejectingLoopbackPort();
        _ports.Add(port);
        return port.Port;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConnect_AppliesAMatchExecBlock_ExactlyWhenItsCommandSucceeds(bool commandSucceeds)
    {
        var matchPort = ClosedPort();
        var hostPort = ClosedPort();
        var config = Path.Combine(_dir, "config");
        File.WriteAllText(config,
            $"Match localuser {Environment.UserName} originalhost exec-fixture exec \"exit {(commandSucceeds ? 0 : 1)}\"\n" +
            $"    Port {matchPort}\n" +
            "Host exec-fixture\n" +
            "    HostName 127.0.0.1\n" +
            $"    Port {hostPort}\n" +
            "    User nobody\n");
        Environment.SetEnvironmentVariable(SshSettingsBuilder.TestConfigEnvironmentVariable, config);

        var settings = SshSettingsBuilder.Build(
            new WorkspaceTransportConfig { Hostname = "exec-fixture", Port = 22, Username = "nobody" }, null);
        settings.ConnectTimeout = TimeSpan.FromSeconds(10);
        using var client = new SshClient("nobody@exec-fixture", settings);

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => client.ConnectAsync().WaitAsync(TestTimeouts.Hang));

        // Not the config parser's refusal: the connect got as far as the network, on the port the
        // config chose — ssh's first-value-wins puts a matching Match block's Port first.
        Assert.Null(WorkspaceConnection.DescribeUnsupportedConfig(ex));
        Assert.Equal(commandSucceeds ? matchPort : hostPort, AttemptedPort(ex));
    }

    /// <summary>The port Tmds.Ssh's connect failure names (its ConnectionInfo), read reflectively.</summary>
    private static int AttemptedPort(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var info = e.GetType().GetProperty("ConnectionInfo")?.GetValue(e);
            if (info?.GetType().GetProperty("Port")?.GetValue(info) is int port) return port;
        }
        Assert.Fail($"no connection info on {ex}");
        return -1;
    }
}
