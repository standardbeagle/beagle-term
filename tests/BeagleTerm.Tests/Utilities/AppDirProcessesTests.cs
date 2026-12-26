using System.Diagnostics;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.InstallerScript;

/// <summary>
/// Which processes the Windows installer finds in the install directory (<c>windows-appdir-processes.ps1</c>), over a made-up
/// process list: the script's own functions, run wherever pwsh is.
/// </summary>
public sealed class AppDirProcessesTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("appdir-processes");
    public void Dispose() => _temp.Dispose();

    /// <summary>
    /// The installer's grandparent has ended, and Windows gave its number to the window that was opened later. Taken for an
    /// ancestor, the window was not seen, and the install replaced the app under it.
    /// </summary>
    [SkippableFact]
    public void AWindowWithTheNumberOfAnEndedAncestor_IsFound() =>
        Assert.Equal("700000001", Found(windowStarted: "2026-01-01T10:00:00"));

    /// <summary>A real ancestor is left out, though its command line names the directory; so is one started in the same instant.</summary>
    [SkippableTheory]
    [InlineData("2026-01-01T07:00:00")]
    [InlineData("2026-01-01T08:00:00")]
    public void WhatStartedTheInstall_IsNotFound(string started) => Assert.Equal("", Found(windowStarted: started));

    /// <summary>
    /// The ids found where 700000001 is a BeagleTerm.exe, 800000001 names it as its parent, and 800000001 started this script:
    /// numbers that no real process has, this script included.
    /// </summary>
    private string Found(string windowStarted)
    {
        var pwsh = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(dir => dir.Length > 0)
            .SelectMany(dir => new[] { Path.Combine(dir, "pwsh"), Path.Combine(dir, "pwsh.exe") })
            .FirstOrDefault(File.Exists);
        Skip.If(pwsh is null, "pwsh is not installed");

        var script = "";
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && !File.Exists(script); dir = dir.Parent)
            script = Path.Combine(dir.FullName, "scripts", "windows-appdir-processes.ps1");
        var body = Path.Combine(_temp.Path, "find.ps1");
        File.WriteAllLines(body,
        [
            "$ErrorActionPreference = 'Stop'",
            $". '{script}'",
            "function Row($Id, $Parent, $Name, $Path, $Started) {",
            "    [pscustomobject]@{ ProcessId = $Id; ParentProcessId = $Parent; Name = $Name; ExecutablePath = $Path; CommandLine = $Path; CreationDate = [datetime]$Started }",
            "}",
            "function Get-AllProcesses {",
            $@"    Row 700000001 4 'BeagleTerm.exe' 'C:\u\beagle-term\BeagleTerm.exe' '{windowStarted}'",
            @"    Row 800000001 700000001 'cmd.exe' 'C:\Windows\cmd.exe' '2026-01-01T08:00:00'",
            @"    Row $PID 800000001 'pwsh.exe' 'C:\pwsh\pwsh.exe' '2026-01-01T11:00:00'",
            "}",
            @"'found:' + (@(Get-ProcessesUnderDir 'C:\u\beagle-term' | ForEach-Object { $_.ProcessId }) -join ',')",
        ]);
        var psi = new ProcessStartInfo(pwsh!)
        {
            WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", body }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "pwsh did not finish");
        var said = stdout.Result.Trim();
        Assert.True(p.ExitCode == 0 && said.StartsWith("found:", StringComparison.Ordinal), stdout.Result + stderr.Result);
        return said["found:".Length..];
    }
}
