using System.Diagnostics;
using System.Text.RegularExpressions;
using BeagleTerm.App;
using BeagleTerm.App.RemoteAccess;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The order a deploy brings things back in, and where. PR #88 had the installer start the web host add-on right after
/// the swap — before the window was relaunched — through <c>Win32_Process.Create</c>: over ssh that is session 0 with
/// the installer's elevated token, and the add-on, finding no daemon, started one there. The window, relaunched into
/// the user's session, could neither use nor replace it. Now: the install only RECORDS the add-on; push-windows-apply
/// starts it through an Interactive-logon task (never elevated) after the window it relaunched has its daemon; anything
/// else is left to the window, which starts it once its own daemon is up.
/// <para>
/// The script checks read the scripts as text, so they run on every platform's gate; what they pin is structural (which
/// helper launches, in which order), and the Windows CI runs the scripts themselves (InstallWindowsScriptTests).
/// </para>
/// </summary>
public sealed class WebRestartOrderTests : IDisposable
{
    private readonly TestTempDir _dirTmp = TestTempDir.Create("webrestart");
    private string _dir => _dirTmp.Path;

    public void Dispose()
    {
        _dirTmp.Dispose();
    }

    private static string Script(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "scripts", name);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        throw new FileNotFoundException($"scripts/{name} not found above the test directory");
    }

    /// <summary>Code only: PowerShell comments (whole-line and trailing) removed, so prose that names a thing is not a use of it.</summary>
    private static string Code(string script) =>
        string.Join('\n', script.Split('\n').Select(l => Regex.Replace(l, @"(^|\s)#.*$", "")));

    private static readonly string[] DeployScripts = ["install-windows.ps1", "push-windows-apply.ps1", "windows-appdir-processes.ps1"];

    [Fact]
    public void NoDeployScriptStartsAProcessThroughWmi()
    {
        foreach (var name in DeployScripts)
        {
            var code = Code(Script(name));
            Assert.DoesNotMatch(@"(?i)Invoke-CimMethod[^\n]*-MethodName\s+Create", code);
            Assert.DoesNotContain("Win32_ProcessStartup", code, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Start-DetachedCommandLine", code, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void EveryScheduledTaskRunsLimited_NeverHighest()
    {
        foreach (var name in DeployScripts)
        {
            var code = Code(Script(name));
            Assert.DoesNotMatch(@"(?i)RunLevel\s+Highest", code);
            foreach (Match m in Regex.Matches(code, @"New-ScheduledTaskPrincipal[^\n]*"))
                Assert.Matches(@"-LogonType Interactive -RunLevel Limited", m.Value);
        }
    }

    [Fact]
    public void TheInstallRecordsTheWebHost_AndStartsNothing()
    {
        var code = Code(Script("install-windows.ps1"));
        Assert.Contains("Save-WebRestartRecord", code);
        Assert.DoesNotContain("Start-InteractiveTask", code);
        Assert.DoesNotMatch(@"(?i)Start-Process", code);
        Assert.DoesNotMatch(@"(?i)\[Diagnostics\.Process\]::Start", code);
    }

    /// <summary>The web host starts after the window's relaunch, after the wait for its daemon, through the interactive task helper.</summary>
    [Fact]
    public void TheDeployStartsTheWebHostAfterTheWindowAndItsDaemon_ThroughTheInteractiveTask()
    {
        var code = Code(Script("push-windows-apply.ps1"));
        var relaunch = code.IndexOf("-TaskName 'BeagleTermRelaunch'", StringComparison.Ordinal);
        var daemonWait = code.IndexOf("Get-AppDaemons $appDir", StringComparison.Ordinal);
        var webStart = code.IndexOf("-TaskName 'BeagleTermWebRestart'", StringComparison.Ordinal);
        Assert.True(relaunch > 0, "the window is relaunched through Start-InteractiveTask");
        Assert.True(daemonWait > relaunch, "the daemon wait follows the relaunch");
        Assert.True(webStart > daemonWait, "the web host starts only after the daemon wait");
        Assert.Contains("Start-InteractiveTask -TaskName 'BeagleTermWebRestart'", code);
        // The install is told where to record, so the window does not ALSO start what the deploy starts.
        Assert.Contains("-WebLaunchesFile", code);
    }

    [Fact]
    public void TheRecordNameIsTheOneTheWindowReads()
    {
        Assert.Contains($"Join-Path $AppDir '{WebHostRestart.InstallRecordName}'", Script("windows-appdir-processes.ps1"));
    }

    /// <summary>The script's command-line conversion, run for real where pwsh is installed.</summary>
    [SkippableFact]
    public void EveryWayAWebHostRunsBecomesTheHiddenLauncher()
    {
        string? pwsh = null;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var name in new[] { "pwsh", "pwsh.exe" })
                if (dir.Length > 0 && File.Exists(Path.Combine(dir, name))) pwsh ??= Path.Combine(dir, name);
        Skip.If(pwsh is null, "pwsh is not installed");

        string? scriptPath = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null && scriptPath is null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "scripts", "windows-appdir-processes.ps1")))
                scriptPath = Path.Combine(d.FullName, "scripts", "windows-appdir-processes.ps1");
        var body = Path.Combine(_dir, "convert.ps1");
        File.WriteAllLines(body,
        [
            $". '{scriptPath}'",
            @"ConvertTo-WebServeArguments '""C:\Users\u\.local\opt\beagle-term\beagle-web.exe"" --port 5290 --instance work'",
            @"ConvertTo-WebServeArguments '""C:\Program Files\dotnet\dotnet.exe"" ""C:\x y\beagle-web.dll"" --port 5291'",
            @"ConvertTo-WebServeArguments 'C:\a\BeagleTerm.exe --serve --port 5292'",
            @"$r = ConvertTo-WebServeArguments 'C:\a\BeagleTerm.exe'; if ($null -eq $r) { 'null' }",
        ]);
        var psi = new ProcessStartInfo(pwsh!) { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-NoProfile", "-File", body }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "pwsh did not finish");
        var lines = stdout.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(lines.Length == 4, stdout.Result + stderr.Result);
        Assert.Equal("--serve --port 5290 --instance work", lines[0]);
        Assert.Equal("--serve --port 5291", lines[1]);
        Assert.Equal("--serve --port 5292", lines[2]);
        Assert.Equal("null", lines[3]);
    }

    /// <summary>The window's side: the install's record is taken (deleted) and only <c>--serve</c> command lines survive it.</summary>
    [Fact]
    public void TheWindowTakesTheInstallRecord_AndHonoursOnlyServeCommandLines()
    {
        File.WriteAllText(Path.Combine(_dir, WebHostRestart.InstallRecordName),
            """{"launches":[{"arguments":"--serve --port 5299 --instance work"},{"arguments":"/c calc.exe"},{"arguments":"--serveX"}]}""");
        var log = new List<string>();

        var launches = WebHostRestart.TakeInstallRecord(_dir, log.Add);

        Assert.Equal(["--serve --port 5299 --instance work"], launches);
        Assert.False(File.Exists(Path.Combine(_dir, WebHostRestart.InstallRecordName)));
        Assert.Equal(2, log.Count(l => l.Contains("not a --serve command line", StringComparison.Ordinal)));
        Assert.Empty(WebHostRestart.TakeInstallRecord(_dir, log.Add));
    }

    [Fact]
    public void AnUnreadableRecord_IsDroppedOnce()
    {
        File.WriteAllText(Path.Combine(_dir, WebHostRestart.InstallRecordName), "{not json");
        Assert.Empty(WebHostRestart.TakeInstallRecord(_dir, _ => { }));
        Assert.False(File.Exists(Path.Combine(_dir, WebHostRestart.InstallRecordName)));
    }

    /// <summary>Only the desktop window resumes the add-on, and only the web host may be attach-only.</summary>
    [Fact]
    public void OnlyTheWindowResumesTheWebHost()
    {
        Assert.False(MessageRouterOptions.DesktopWindow.ResumesWebHost); // AppHost sets it; DevServer and tests do not
        Assert.True(MessageRouterOptions.DesktopWindow.StartsLocalDaemon);
        Assert.False(BeagleTerm.Web.WebHost.RouterOptions.ResumesWebHost);
    }
}
