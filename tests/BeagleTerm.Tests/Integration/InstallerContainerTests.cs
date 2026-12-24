using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// The installer against stock distribution images: the scripts an SSH connect runs, the real
/// self-contained payload, and the same <c>--attach</c> relay, with <c>docker exec</c> in place of
/// the SSH channel. Nothing is installed in the container first, which is the point: a host is
/// deployed to as it comes.
/// <para>
/// Needs Docker and a payload (<c>scripts/build-session-server-payloads.sh</c>, or
/// <c>BEAGLE_TEST_PAYLOAD</c>); skips with a reason without either.
/// <c>scripts/test-installer-containers.sh</c> builds one and runs this.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class InstallerContainerTests(ITestOutputHelper output) : IDisposable
{
    private const string Token = "container-test";
    private readonly RemoteHostLayout _layout = RemoteHostLayout.For(null);
    private string? _container;

    public void Dispose()
    {
        if (_container is not null) Docker(null, "rm", "-f", _container);
    }

    /// <summary>The reported host: a stock Ubuntu 26.04 has every library but ICU.</summary>
    [SkippableFact]
    public Task Ubuntu2604_WithoutIcu_GetsAWorkingSession() => DeploysAndWorksAsync("ubuntu:26.04", hasIcu: false);

    [SkippableFact]
    public Task DebianSlim_WithoutIcu_GetsAWorkingSession() => DeploysAndWorksAsync("debian:13-slim", hasIcu: false);

    [SkippableFact]
    public Task Fedora_WithoutIcu_GetsAWorkingSession() => DeploysAndWorksAsync("fedora:43", hasIcu: false);

    /// <summary>
    /// Hosts that cannot run the server, asked before anything is sent: each gets its own reason and, where a
    /// package fixes it, its own command.
    /// </summary>
    [SkippableTheory]
    [InlineData("alpine:3.22", "true", HostSetupKind.Musl, null)]
    [InlineData("ubuntu:26.04", "rm -f /usr/bin/tar", HostSetupKind.MissingTool, "sudo apt-get update && sudo apt-get install -y tar")]
    [InlineData("ubuntu:26.04", "rm -f /usr/lib/x86_64-linux-gnu/libssl.so*", HostSetupKind.MissingLibrary, "sudo apt-get update && sudo apt-get install -y openssl")]
    [InlineData("fedora:43", "rm -f /usr/bin/tar /usr/lib64/libssl.so*", HostSetupKind.MissingLibrary, "sudo dnf install -y tar openssl-libs")]
    [InlineData("centos:7", "true", HostSetupKind.GlibcTooOld, null)]
    public async Task AHostThatCannotRunIt_IsToldWhy_BeforeTheUpload(string image, string damage, HostSetupKind kind, string? command)
    {
        await StartAsync(image);
        Sh(damage);

        var report = Sh(HostPreflight.Script(_layout, readOnly: false));

        output.WriteLine(report);
        var problem = HostPreflight.Judge(report).Problem;
        Assert.Equal(kind, problem?.Kind);
        Assert.Equal(command, problem!.Command);
    }

    [SkippableTheory]
    [InlineData("ubuntu:26.04")]
    [InlineData("debian:13-slim")]
    [InlineData("fedora:43")]
    public async Task AStockHost_PassesThePreflight(string image)
    {
        await StartAsync(image);
        var report = Sh(HostPreflight.Script(_layout, readOnly: false));
        output.WriteLine(report);
        var verdict = HostPreflight.Judge(report);
        Assert.NotSame(HostPreflight.Verdict.Unknown, verdict);
        Assert.Null(verdict.Problem);
        Assert.Contains(verdict.Limits, l => l.Token == "icu");
    }

    /// <summary>Past the preflight (an older install, a probe that misses): the server's own crash names the same thing.</summary>
    [SkippableFact]
    public async Task AMissingLibrary_IsNamedFromTheCrashToo()
    {
        await StartAsync("ubuntu:26.04");
        Sh("rm -f /usr/lib/x86_64-linux-gnu/libstdc++.so.6*");

        var report = StagedDeploy.Parse(Sh(PrepareScript()));

        output.WriteLine(report.FailedDetail ?? "");
        Assert.Equal("libstdc++ is not installed", report.Setup?.Reason);
        Assert.Equal("sudo apt-get update && sudo apt-get install -y libstdc++6", report.Setup!.Command);
    }

    private async Task DeploysAndWorksAsync(string image, bool hasIcu)
    {
        await StartAsync(image);
        var packages = Sh("dpkg-query -W 2>/dev/null | sort | md5sum");

        var prepared = Sh(PrepareScript());
        output.WriteLine(prepared);
        Assert.True(StagedDeploy.Parse(prepared).Staged, prepared);

        var start = RemoteConnectionBase.DaemonStartScript($"~/{_layout.ServerDirName}/workspace-server", "workspace-server", 30);
        var started = Sh(WorkspaceConnection.BuildSwapAndStartScript(_layout, Token, Tar, useFd: false, start));
        output.WriteLine(started);
        Assert.True(RemoteConnectionBase.DaemonStartReportedRunning(started), started);

        var doctor = ConnectionDoctor.InterpretHost(Sh(HostPreflight.Script(_layout, readOnly: true)), config: null);
        foreach (var r in doctor) output.WriteLine($"{r.Status} {r.Message} / {r.Fix} {r.Command}");
        Assert.Equal(DiagnosticStatus.Ok, doctor.Single(r => r.Stage == "host").Status);
        Assert.Equal(!hasIcu, doctor.Any(r => r.Stage == "icu" && r.Command is not null));

        // The relay exactly as an SSH connect starts it.
        using var relay = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("docker"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { "exec", "-i", _container!, "sh", "-c",
                _layout.WithInstance($"~/{_layout.ServerDirName}/workspace-server") + " --attach" },
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
        })!;
        try
        {
            relay.StandardInput.AutoFlush = true;
            using var bridge = new SessionBridge(relay.StandardOutput, relay.StandardInput, image);
            bridge.StartReading();
            var shell = await Shell.ConnectAsync(bridge, output);

            Assert.Contains("hello 42", await shell.RunAsync("\"hello $(40 + 2)\""));
            Assert.Contains("a B c", await shell.RunAsync("('c','B','a' | Sort-Object) -join ' '"));
            // A script may name a culture; invariant mode alone throws for every one.
            Assert.Contains("True", await shell.RunAsync("[cultureinfo]::new('de-DE').Name -eq 'de-DE'"));
            Assert.Contains("True", await shell.RunAsync("'É' -ieq 'é'"));
            Assert.Contains("etc", await shell.RunAsync("ls / | Select-Object -ExpandProperty Name"));
            // The mode is the server's own: what the user runs does not inherit it.
            Assert.Contains("leaked=0", await shell.RunAsync(
                "\"leaked=$((/usr/bin/env | Where-Object { $_ -match 'GLOBALIZATION|BEAGLE_ICU' }).Count)\""));
        }
        finally
        {
            relay.Kill(entireProcessTree: true);
        }
        Assert.Equal(packages, Sh("dpkg-query -W 2>/dev/null | sort | md5sum"));
    }

    // ---- the host --------------------------------------------------------------------------------

    private string Tar => $"\"$HOME/{_layout.UploadFileName(Token)}\"";

    private string PrepareScript() =>
        WorkspaceConnection.BuildPrepareScript(_layout, Token, Tar, useFd: false, "test-hash", requiredKb: 1, dotnetPath: null);

    private async Task StartAsync(string image)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "runs Linux containers from a Linux host");
        var payload = FindPayload();
        Skip.If(payload is null, "no self-contained payload: run scripts/build-session-server-payloads.sh");
        Skip.If(Docker(null, "version", "--format", "{{.Server.Version}}").Exit != 0, "docker is not usable here");

        var run = Docker(null, "run", "-d", "--init", "-e", "LANG=C.UTF-8", image, "sleep", "900");
        Skip.If(run.Exit != 0, $"{image} could not be started: {run.Output}");
        _container = run.Output.Trim().Split('\n')[^1];

        using var temp = TestTempDir.Create("installer");
        var tar = temp.File("payload.tar.gz");
        await ServerDeployment.CreateTarGzAsync(payload!, tar, CancellationToken.None);
        var copied = Docker(null, "cp", tar, $"{_container}:/root/{_layout.UploadFileName(Token)}");
        Assert.True(copied.Exit == 0, copied.Output);
    }

    private static string? FindPayload()
    {
        if (Environment.GetEnvironmentVariable("BEAGLE_TEST_PAYLOAD") is { Length: > 0 } given) return given;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "publish", "session-server", "linux-x64");
            if (File.Exists(Path.Combine(candidate, "BeagleTerm.SessionServer"))) return candidate;
        }
        return null;
    }

    /// <summary>Runs a script as the SSH transport does, through stdin-free <c>sh -c</c>; stdout only.</summary>
    private string Sh(string script) => Docker(null, "exec", _container!, "sh", "-c", script).Output;

    private static (int Exit, string Output) Docker(string? stdin, params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("docker"))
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
            if (stdin is not null) process.StandardInput.Write(stdin);
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            var read = process.StandardOutput.ReadToEndAsync();
            // A first run pulls the image.
            if (!process.WaitForExit(TimeSpan.FromMinutes(5))) { process.Kill(); return (124, "docker did not finish"); }
            var text = read.WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult();
            return (process.ExitCode, process.ExitCode == 0 ? text : text + error.WaitAsync(TestTimeouts.Hang).GetAwaiter().GetResult());
        }
    }

    /// <summary>A PowerShell session on the host, run a command at a time.</summary>
    private sealed class Shell
    {
        private readonly SessionBridge _bridge;
        private readonly ITestOutputHelper _log;
        private string _id = "";
        private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _done = new();
        private readonly ConcurrentDictionary<string, StringBuilder> _text = new();

        private Shell(SessionBridge bridge, ITestOutputHelper log)
        {
            (_bridge, _log) = (bridge, log);
            bridge.NotificationReceived += (_, e) =>
            {
                if (e.Params is not { } p || !p.TryGetProperty("executionId", out var x) || x.GetString() is not { } id) return;
                var text = _text.GetOrAdd(id, _ => new StringBuilder());
                lock (text) text.AppendLine(p.GetRawText());
                if (e.Method == "sm.complete") Done(id).TrySetResult(text.ToString());
            };
        }

        private TaskCompletionSource<string> Done(string id) =>
            _done.GetOrAdd(id, _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));

        public static async Task<Shell> ConnectAsync(SessionBridge bridge, ITestOutputHelper log)
        {
            var shell = new Shell(bridge, log);
            var connect = await bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "installer-test" });
            Assert.False(connect.IsError, connect.Error?.Message);
            shell._id = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
            return shell;
        }

        /// <summary>Everything the command sent back, as the JSON it came in with its escapes undone.</summary>
        public async Task<string> RunAsync(string command)
        {
            var exec = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = _id, bashMode = false });
            Assert.False(exec.IsError, exec.Error?.Message);
            var said = await Done(exec.Result!.Value.GetProperty("executionId").GetString()!).Task.WaitAsync(TestTimeouts.Hang);
            _log.WriteLine($"> {command}\n{said}");
            return said;
        }
    }
}
