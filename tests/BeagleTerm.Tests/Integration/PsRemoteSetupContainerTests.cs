using System.Diagnostics;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// PowerShell remoting over SSH to a stock Ubuntu 26.04, set up by following only what BeagleTerm says: each
/// failure names the next thing, its command is run on the host as shown, and the last connect works.
/// Needs Docker and an ssh client; its container is its own, on a port Docker picks.
/// </summary>
[Trait("Category", "Integration")]
[Collection("SshFixture")]
public sealed class PsRemoteSetupContainerTests : IDisposable
{
    /// <summary>What PowerShell <see cref="RecordedFrom"/> prints to stderr on Ubuntu 26.04 without libicu,
    /// before it exits 134. A new PowerShell version needs a new recording.</summary>
    private const string WordsWithoutIcu =
        "Process terminated.\n" +
        "Couldn't find a valid ICU package installed on the system. Please install libicu (or icu-libs) using your package manager and try again. Alternatively you can set the configuration flag System.Globalization.Invariant to true if you want to run with no globalization support. Please see https://aka.ms/dotnet-missing-libicu for more information.\n" +
        "   at System.Environment.FailFast(System.Runtime.CompilerServices.StackCrawlMarkHandle, System.String, System.Runtime.CompilerServices.ObjectHandleOnStack, System.String)\n" +
        "   at System.Environment.FailFast(System.Threading.StackCrawlMark ByRef, System.String, System.Exception, System.String)\n" +
        "   at System.Environment.FailFast(System.String)\n" +
        "   at System.Globalization.GlobalizationMode+Settings..cctor()\n" +
        "   at System.Runtime.CompilerServices.InitHelpers.CallClassConstructor(Void*, Void*, System.Exception*)\n" +
        "   at System.Globalization.CultureInfo.GetUserDefaultCulture()\n" +
        "   at System.Globalization.CultureInfo.InitializeUserDefaultCulture()\n" +
        "   at System.Globalization.CultureInfo.InitializeUserDefaultUICulture()\n" +
        "   at Microsoft.PowerShell.UnmanagedPSEntry.Start(System.String[], Int32)\n" +
        "   at Microsoft.PowerShell.ManagedPSEntry.Main(System.String[])\n";
    private const string RecordedFrom = "7.7.1";

    /// <summary>For the whole test: under the 4 minutes after which the hang guard ends the run with every test in it.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
    /// <summary>On top of the limit, for what comes after it: the look at why, and removing the container.</summary>
    private static readonly TimeSpan CleanUp = TimeSpan.FromSeconds(20);
    private const int TooSlow = 124;
    private readonly Stopwatch _running = Stopwatch.StartNew();
    private TimeSpan Left => Limit - _running.Elapsed is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    /// <summary>
    /// Takes the container away if the test is still at it well past its limit: closing a PowerShell session waits for the other
    /// side, and then there is none.
    /// </summary>
    private Timer? _end;

    private readonly ITestOutputHelper _output;
    private readonly string? _oldKnownHosts = Environment.GetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable);
    private readonly TestTempDir _temp = TestTempDir.Create("psremote-setup");
    private string _dir => _temp.Path;
    private string? _container;
    private PsRemoteTransportConfig _config = null!;

    public PsRemoteSetupContainerTests(ITestOutputHelper output)
    {
        _output = output;
        Environment.SetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable, Path.Combine(_dir, "known_hosts"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(PsRemoteConnector.KnownHostsEnvironmentVariable, _oldKnownHosts);
        _end?.Dispose();
        if (_container is not null && Run(CleanUp, "docker", "rm", "-f", _container) is { Exit: not 0 } left
            && !left.Output.Contains("No such container", StringComparison.OrdinalIgnoreCase))
            _output.WriteLine($"{_container} is still there, for half an hour at most: {left.Output}");
        _temp.Dispose();
    }

    [SkippableFact]
    public async Task FollowingEachAnswer_EndsInAWorkingSession()
    {
        Start();

        var setup = await FailureAsync();
        Assert.Equal(HostSetupKind.PowerShellMissing, setup.Kind);
        // It downloads 70 MB from GitHub, which can take longer than any test may. That says nothing about the command.
        var (exit, text) = Sh(setup.Command!);
        Skip.If(exit == TooSlow && Run(CleanUp, "docker", "exec", _container!, "sh", "-c", "cat /proc/[0-9]*/comm | grep -qx curl").Exit == 0,
            "PowerShell's download was too slow here");
        Assert.True(exit == 0, $"{setup.Command}\n{text}");

        setup = await FailureAsync();
        Assert.Equal(HostSetupKind.SshSubsystem, setup.Kind);
        Assert.Contains("Subsystem powershell /usr/bin/pwsh", setup.Command);

        // A config sshd refuses stays exactly as it was, and sshd goes on serving.
        Assert.Equal(0, Sh("cp /etc/ssh/sshd_config /root/good; echo NotAnOption yes >> /etc/ssh/sshd_config; cp /etc/ssh/sshd_config /root/broken").Exit);
        Assert.NotEqual(0, Sh(setup.Command!).Exit);
        Assert.Equal(0, Sh("cmp /etc/ssh/sshd_config /root/broken").Exit);
        Assert.Equal(HostSetupKind.SshSubsystem, (await FailureAsync()).Kind);
        Sh("cp /root/good /etc/ssh/sshd_config");
        Follow(setup);

        using (var runspace = await OpenAsync())
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = runspace;
            Assert.Equal("testuser", (await ps.AddScript("(whoami)").InvokeAsync().WaitAsync(Left)).Single().ToString());
        }

        // PowerShell is there, its subsystem is there, and it cannot start. A stand-in says what the real one
        // says without ICU: the real one aborts, and each abort is a crash record on the machine running this.
        Assert.Equal(RecordedFrom, PsRemoteSshProbe.PowerShellVersion);
        var standIn = Run("docker", "exec", "-e", $"WORDS={WordsWithoutIcu}", _container!, "sh", "-c",
            "printf '%s\n' \"$WORDS\" > /usr/local/share/pwsh-words && rm -f /usr/bin/pwsh"
            + " && printf '#!/bin/sh\ncat /usr/local/share/pwsh-words >&2\nexit 134\n' > /usr/bin/pwsh && chmod 755 /usr/bin/pwsh");
        Assert.True(standIn.Exit == 0, standIn.Output);
        setup = await FailureAsync();
        Assert.Equal("PowerShell there cannot start: libicu is not installed", setup.Reason);
        Assert.Contains("libicu78", setup.Command);
    }

    private async Task<System.Management.Automation.Runspaces.Runspace> OpenAsync()
    {
        using var hang = new CancellationTokenSource(Left);
        return await PsRemoteConnector.OpenAsync(_config, null, hang.Token);
    }

    private async Task<HostSetupProblem> FailureAsync()
    {
        var failure = await Assert.ThrowsAsync<PsRemoteException>(async () => (await OpenAsync()).Dispose());
        _output.WriteLine($"{failure.Reason}: {failure.Message}\n  log: {failure.Detail}");
        Assert.NotNull(failure.Setup);
        return failure.Setup!;
    }

    private void Follow(HostSetupProblem setup)
    {
        var (exit, text) = Sh(setup.Command!);
        Assert.True(exit == 0, $"{setup.Command}\n{text}");
    }

    private (int Exit, string Output) Sh(string command) => Run("docker", "exec", _container!, "sh", "-c", command);

    private void Start()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "runs Linux containers from a Linux host");
        Skip.If(Run("docker", "version").Exit != 0, "docker is not usable here");
        Skip.If(Run("ssh", "-V").Exit != 0, "no ssh client here");
        var fixtures = Path.Combine(RepoRoot(), "tests", "playwright", "fixtures", "ssh");
        var built = Run("docker", "build", "-q", "-t", "bt-psremote-setup", "-f", Path.Combine(fixtures, "Dockerfile.stock"), fixtures);
        Assert.True(built.Exit == 0, built.Output);
        // sshd as a service, so the restart the command asks for is a real one; sudo as a pass-through (docker exec is root).
        // Named before it starts, so it is removed also if this is given up on halfway.
        _container = "bt-psremote-setup-" + Guid.NewGuid().ToString("N");
        _end = new Timer(_ => Run(CleanUp, "docker", "rm", "-f", _container), null, Left + CleanUp, Timeout.InfiniteTimeSpan);
        var run = Run("docker", "run", "-d", "--name", _container, "--rm", "--init", "--label", "owner=beagleterm-tests", "--memory", "2g", "-p", "127.0.0.1::22", "--entrypoint", "sh", "bt-psremote-setup", "-c",
            "printf '#!/bin/sh\\nexec \"$@\"\\n' > /usr/local/bin/sudo; chmod +x /usr/local/bin/sudo; service ssh start; sleep 1800");
        Assert.True(run.Exit == 0, run.Output);
        var port = Run("docker", "port", _container, "22/tcp").Output.Trim().Split('\n')[0].Split(':')[^1];
        var key = Path.Combine(_dir, "key");
        OwnerOnlyFile.WriteAllText(key, File.ReadAllText(Path.Combine(fixtures, "test_key")));
        _config = (PsRemoteTransportConfig)TransportConfig.Parse(
            $"psremote://testuser@127.0.0.1:{port}?transport=ssh&keyfile={Uri.EscapeDataString(key)}")!;
        while (Sh("service ssh status").Exit != 0 && Left > TimeSpan.Zero) Thread.Sleep(200);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private (int Exit, string Output) Run(string program, params string[] args) => Run(Left, program, args);

    private static (int Exit, string Output) Run(TimeSpan limit, string program, params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(program))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process process;
        try { process = Process.Start(psi)!; }
        catch (System.ComponentModel.Win32Exception ex) { return (127, ex.Message); }
        using (process)
        {
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            var text = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(limit)) { process.Kill(); return (TooSlow, $"{program} did not finish"); }
            return (process.ExitCode, text.WaitAsync(CleanUp).GetAwaiter().GetResult() + error.WaitAsync(CleanUp).GetAwaiter().GetResult());
        }
    }
}
