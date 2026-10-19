using System.Diagnostics;
using Xunit;

namespace BeagleTerm.Tests.InstallerScript;

/// <summary>
/// The Windows installer is transactional (production-readiness R4): it used to clear the working
/// install before copying the replacement, so a copy that failed part-way left nothing to run.
/// Runs the real script against a throwaway USERPROFILE with a stand-in package (-SkipVerify), in
/// a child process, so no test-process environment is touched.
/// </summary>
public class InstallWindowsScriptTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("beagle-install-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static string FindInstaller()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "scripts", "install-windows.ps1");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("scripts/install-windows.ps1 not found above the test directory");
    }

    private (string Home, string App, string Source) Lay()
    {
        var home = Path.Combine(_root, "home");
        var app = Path.Combine(home, ".local", "opt", "beagle-term");
        var source = Path.Combine(_root, "pkg");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(Path.Combine(source, "wwwroot"));
        File.WriteAllText(Path.Combine(app, "BeagleTerm.exe"), "old-version");
        File.WriteAllText(Path.Combine(app, "old-sentinel.txt"), "x");
        File.WriteAllText(Path.Combine(source, "BeagleTerm.exe"), "new-version");
        File.WriteAllText(Path.Combine(source, "wwwroot", "index.html"), "<html/>");
        File.WriteAllText(Path.Combine(source, "locked.dll"), "zz");
        return (home, app, source);
    }

    private static int RunInstaller(string home, string source)
    {
        var psi = new ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "-NoProfile", "-File", FindInstaller(), "-Source", source, "-NoShortcut", "-SkipVerify" })
            psi.ArgumentList.Add(arg);
        psi.Environment["USERPROFILE"] = home;
        psi.Environment["APPDATA"] = Path.Combine(home, "AppData");

        using var process = Process.Start(psi)!;
        process.StandardOutput.ReadToEndAsync();
        process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), "installer did not finish");
        return process.ExitCode;
    }

    [SkippableFact]
    public void AFailedCopyLeavesTheWorkingInstallationUntouched()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();

        // An exclusively-open source file makes the copy fail part-way through.
        using (new FileStream(Path.Combine(source, "locked.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.NotEqual(0, RunInstaller(home, source));
        }

        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.True(File.Exists(Path.Combine(app, "old-sentinel.txt")));
        Assert.False(Directory.Exists(app + ".new"));
        Assert.False(Directory.Exists(app + ".old"));
    }

    [SkippableFact]
    public void ASuccessfulInstallReplacesTheOldVersionAndLeavesNoStagingDirectories()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();

        Assert.Equal(0, RunInstaller(home, source));

        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.False(File.Exists(Path.Combine(app, "old-sentinel.txt")));
        Assert.True(File.Exists(Path.Combine(app, "locked.dll")));
        Assert.False(Directory.Exists(app + ".new"));
        Assert.False(Directory.Exists(app + ".old"));
    }
}
