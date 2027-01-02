using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.InstallerScript;

/// <summary>
/// The Windows installer is transactional (production-readiness R4): it used to clear the working
/// install before copying the replacement, so a copy that failed part-way left nothing to run.
/// Runs the real script against a throwaway USERPROFILE with a stand-in package (-SkipVerify), in
/// a child process, so no test-process environment is touched.
///
/// <para>
/// The GUI cases use a stand-in GUI: a copy of cmd.exe named BeagleTerm.exe in the install directory,
/// waiting on a stdin that never closes. It is a BeagleTerm.exe running from the install directory, as
/// the real GUI is, but has no window and no exit event, so the close falls
/// through to the kill — the polite routes are exercised against the real app on a Windows box.
/// </para>
///
/// <para>
/// The tests are six classes over this base, grouped by what they exercise. A class is one xUnit collection, so
/// its tests run one after another: as one class, these 21 tests (about 14 s each, mostly waiting on stand-in
/// processes, retries and relaunches) were a 5-minute serial chain under the rest of the suite. The installer
/// finds processes by install directory and each test has its own temp root, so the classes run side by side.
/// </para>
/// </summary>
public abstract class InstallWindowsScriptTestBase : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("install");
    private protected string _root => _temp.Path;
    private protected readonly List<Process> _guis = [];

    public void Dispose()
    {
        KillRelaunched();
        lock (_guis)
        {
            foreach (var p in _guis)
            {
                try { if (!p.HasExited) p.Kill(); p.WaitForExit(5000); } catch (InvalidOperationException) { }
                p.Dispose();
            }
        }
        _temp.Dispose();
    }

    private protected static string FindScript(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "scripts", name);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"scripts/{name} not found above the test directory");
    }

    private protected (string Home, string App, string Source) Lay()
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

    private protected static (int Code, string Output) Run(string shell, string script, string home, params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(shell))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script }.Concat(args))
            psi.ArgumentList.Add(arg);
        psi.Environment["USERPROFILE"] = home;
        psi.Environment["APPDATA"] = Path.Combine(home, "AppData");

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(180_000), $"{Path.GetFileName(script)} did not finish");
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    private protected static (int Code, string Output) RunInstaller(string home, string source, params string[] extra) =>
        Run("pwsh", FindScript("install-windows.ps1"), home,
            new[] { "-Source", source, "-NoShortcut", "-SkipVerify" }.Concat(extra).ToArray());

    /// <summary>
    /// Makes the install directory's BeagleTerm.exe a runnable stand-in and starts <paramref name="copies"/> of it.
    /// </summary>
    private protected void StartStandInGui(string app, int copies = 1)
    {
        var exe = Path.Combine(app, "BeagleTerm.exe");
        if (!File.Exists(exe) || new FileInfo(exe).Length < 1024)
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe, overwrite: true);
        for (var i = 0; i < copies; i++) LaunchGui(exe);
    }

    private protected void LaunchGui(string exe)
    {
        var psi = new ProcessStartInfo(exe, "/k")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true, // never written: cmd /k waits on it for as long as it lives
            RedirectStandardOutput = true,
            WorkingDirectory = _root,
        };
        var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEndAsync();
        lock (_guis) _guis.Add(p);
    }

    /// <summary>
    /// A -BeforeSwapHook that starts the stand-in GUI again right before the install's swap, the first
    /// <paramref name="relaunches"/> times it runs: the shell relaunching the window after it vanished, as
    /// on the tablet (4-17s after each close), placed exactly where it hurts. Started by the install
    /// itself, so the swap always meets it: a relaunch the test timed raced the swap and lost.
    /// </summary>
    private protected string WriteRelaunchHook(string app, int relaunches)
    {
        var budget = Path.Combine(_root, "relaunch-budget.txt");
        File.WriteAllText(budget, relaunches.ToString());
        var hook = Path.Combine(_root, "relaunch-hook.ps1");
        var exe = Path.Combine(app, "BeagleTerm.exe");
        File.WriteAllLines(hook,
        [
            $"$budget = '{budget}'",
            "$n = [int](Get-Content -LiteralPath $budget)",
            "if ($n -le 0) { return }",
            "Set-Content -LiteralPath $budget ($n - 1)",
            // Started as LaunchGui starts one (Start-Process -WindowStyle Hidden gives cmd no console in a
            // service/ssh session, and it dies at once); its stdin pipe lives as long as the install.
            $"$psi = [Diagnostics.ProcessStartInfo]::new('{exe}', '/k')",
            "$psi.UseShellExecute = $false; $psi.CreateNoWindow = $true; $psi.RedirectStandardInput = $true",
            "$psi.WorkingDirectory = $env:TEMP",
            "$p = [Diagnostics.Process]::Start($psi)",
            "$global:relaunchedGuis = @($global:relaunchedGuis) + $p",
            $"Add-Content -LiteralPath '{RelaunchedPids}' $p.Id",
        ]);
        return hook;
    }

    private protected string RelaunchedPids => Path.Combine(_root, "relaunched-pids.txt");

    private protected void KillRelaunched()
    {
        if (!File.Exists(RelaunchedPids)) return;
        foreach (var line in File.ReadAllLines(RelaunchedPids))
        {
            if (!int.TryParse(line.Trim(), out var pid)) continue;
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.ProcessName.Equals("BeagleTerm", StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(5000); }
            }
            catch (ArgumentException) { } // already gone
            catch (InvalidOperationException) { }
        }
    }

    private protected bool AnyGuiAlive()
    {
        lock (_guis) return _guis.Any(p => !p.HasExited);
    }

    // ── The directory itself held ─────────────────────────────────────────────────────────────────────
    //
    // On a tablet the top-level move failed on four deploys in a row with every process of the install stopped, while
    // every subdirectory could be renamed and no file had a holder: a handle on the directory ITSELF, by something the
    // installing account cannot see. These tests hold one the same way — the directory opened with
    // FILE_FLAG_BACKUP_SEMANTICS, sharing read and write but not delete — which refuses the rename and nothing inside.

    private protected const uint GenericRead = 0x80000000;
    private protected const uint FileShareRead = 0x1, FileShareWrite = 0x2;
    private protected const uint OpenExisting = 3;
    private protected const uint FileFlagBackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private protected static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    private protected static SafeFileHandle HoldDirectory(string dir)
    {
        var handle = CreateFileW(dir, GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"could not open {dir}: error {Marshal.GetLastWin32Error()}");
        return handle;
    }

    private protected static string[] RollbackDirs(string app) =>
        Directory.GetDirectories(Path.GetDirectoryName(app)!, Path.GetFileName(app) + ".rollback-*");

    /// <summary>
    /// A stand-in session daemon running from one of the install's server images (ServerImage.cs): an exe named
    /// BeagleTerm.SessionServer.exe in <c>&lt;home&gt;\.config\beagleterm\server-images\&lt;id&gt;</c>, whose
    /// <c>.image-source</c> names <paramref name="app"/> — what the installer keeps for a live upgrade.
    /// </summary>
    private protected Process StartStandInImageDaemon(string home, string app)
    {
        var image = Path.Combine(home, ".config", "beagleterm", "server-images", "0123456789abcdef");
        Directory.CreateDirectory(image);
        File.WriteAllText(Path.Combine(image, ".image-source"), app);
        return StartStandIn(Path.Combine(image, "BeagleTerm.SessionServer.exe"), "--local");
    }

    /// <summary>
    /// Starts a stand-in at <paramref name="exe"/> (a copy of cmd.exe that waits on a stdin that never closes) with
    /// <paramref name="args"/> after <c>/k rem</c>, so its command line carries them and cmd ignores them.
    /// </summary>
    private protected Process StartStandIn(string exe, string args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        if (!File.Exists(exe) || new FileInfo(exe).Length < 1024)
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe, overwrite: true);
        var psi = new ProcessStartInfo(exe, "/k rem " + args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            WorkingDirectory = _root,
        };
        var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEndAsync();
        lock (_guis) _guis.Add(p);
        return p;
    }

    private protected static string? SafePath(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    /// <summary>What the <see cref="FakeInstall"/> recorded; when it never ran, the test fails with what the deploy said instead.</summary>
    private protected static string[] InstallCalls(string count, string output)
    {
        Assert.True(File.Exists(count), $"the install script never ran: {output}");
        return File.ReadAllLines(count);
    }

    /// <summary>An install script that records each call and exits 3 the first <paramref name="refusals"/> times.</summary>
    private protected (string Count, string Script) FakeInstall(int refusals, string? path = null)
    {
        var count = Path.Combine(_root, "install-calls.txt");
        var script = path ?? Path.Combine(_root, "fake-install.ps1");
        File.WriteAllText(script, $$"""
            param([string]$Source, [switch]$CloseGui, [string]$Instance, [string]$ExpectInstalled, [string]$ExpectSource, [string]$WebLaunchesFile)
            Add-Content -LiteralPath '{{count}}' -Value "call -Source $Source $(if ($CloseGui) { '-CloseGui' }) installed=$ExpectInstalled source=$ExpectSource web=$WebLaunchesFile"
            if (@(Get-Content -LiteralPath '{{count}}').Count -le {{refusals}}) { [Console]::Error.WriteLine('ERROR: BeagleTerm is running'); exit 3 }
            exit 0
            """);
        return (count, script);
    }
}

public sealed class InstallGuiRelaunchTests : InstallWindowsScriptTestBase
{
    [SkippableFact]
    public void AGuiRelaunchedDuringTheInstallIsClosedAgainAndTheInstallLands()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        StartStandInGui(app);
        var hook = WriteRelaunchHook(app, relaunches: 2);

        var (code, output) = RunInstaller(home, source, "-CloseGui", "-BeforeSwapHook", hook);

        Assert.True(code == 0, output);
        Assert.Contains("started again during the install", output);
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.False(Directory.Exists(app + ".new"));
        Assert.False(Directory.Exists(app + ".old"));
    }

    [SkippableFact]
    public void AGuiThatKeepsComingBackEndsTheInstallBoundedWithTheOldVersionIntact()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        StartStandInGui(app);
        var hook = WriteRelaunchHook(app, relaunches: 1000);

        var (code, output) = RunInstaller(home, source, "-CloseGui", "-GuiCloseAttempts", "2", "-BeforeSwapHook", hook);

        Assert.True(code == 3, output);
        Assert.True(File.Exists(Path.Combine(app, "old-sentinel.txt")), output);
        Assert.False(Directory.Exists(app + ".new"));
        Assert.False(Directory.Exists(app + ".old"));
    }
}


public sealed class InstallGuiCloseTests : InstallWindowsScriptTestBase
{
    [SkippableFact]
    public void ARunningGuiIsRefusedWithItsOwnExitCodeWhenTheCallerDidNotAskToCloseIt()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        StartStandInGui(app);

        var (code, output) = RunInstaller(home, source);

        // Says which it was when it fails: the stand-in died by itself, or the install did not see a live one.
        Assert.True(code == 3, $"exit {code}, stand-in {(AnyGuiAlive() ? "alive" : "gone")}\n{output}");
        Assert.True(AnyGuiAlive(), "the install closed a GUI it was not asked to close");
        Assert.True(File.Exists(Path.Combine(app, "old-sentinel.txt")));
        Assert.False(Directory.Exists(app + ".new"));
    }

    [SkippableFact]
    public void CloseGuiClosesTheRunningGuiRightBeforeTheSwapAndSaysHow()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        StartStandInGui(app);

        var (code, output) = RunInstaller(home, source, "-CloseGui");

        Assert.True(code == 0, output);
        Assert.False(AnyGuiAlive(), $"the install left the GUI running\n{output}");
        // The stand-in has neither an exit event nor a window, so the log must say it was killed.
        Assert.Contains("KILLED", output);
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.False(Directory.Exists(app + ".new"));
        Assert.False(Directory.Exists(app + ".old"));
    }
}


public sealed class InstallSwapRecoveryTests : InstallWindowsScriptTestBase
{
    [SkippableFact]
    public void AFailurePartWayThroughTheInPlaceReplacementPutsEveryTouchedFileBack()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        var hook = Path.Combine(_root, "fail-hook.ps1");
        // Files are written in sorted order: BeagleTerm.exe (replaced) and locked.dll (added) land before this one fails.
        File.WriteAllText(hook, "param($rel) if ($rel -like 'wwwroot*') { throw 'simulated failure writing ' + $rel }");

        int code; string output;
        using (HoldDirectory(app))
            (code, output) = RunInstaller(home, source, "-InPlaceFileHook", hook);

        Assert.True(code != 0, output);
        Assert.Contains("moving it aside failed (System.IO.IOException", output);
        Assert.Contains("simulated failure writing", output);
        Assert.Contains("Every file it touched was put back", output);
        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.True(File.Exists(Path.Combine(app, "old-sentinel.txt")));
        Assert.False(File.Exists(Path.Combine(app, "locked.dll")), "a file only the new version has was left behind");
        Assert.False(Directory.Exists(Path.Combine(app, "wwwroot")), "a directory only the new version has was left behind");
        Assert.Equal(2, Directory.GetFiles(app, "*", SearchOption.AllDirectories).Length);
        Assert.False(Directory.Exists(app + ".new"));
        Assert.Empty(RollbackDirs(app));
    }

    /// <summary>
    /// A replacement killed part-way leaves its rollback directory marked in progress and the install a mix of two
    /// versions. The next install restores it first, so a failure of its own would fall back to a working version.
    /// </summary>
    [SkippableFact]
    public void AnInterruptedInPlaceReplacementIsRestoredBeforeTheNextInstall()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        File.WriteAllText(Path.Combine(app, "BeagleTerm.exe"), "half-replaced");
        File.WriteAllText(Path.Combine(app, "added-by-the-new.dll"), "n");
        var interrupted = app + ".rollback-20260101-000000";
        Directory.CreateDirectory(Path.Combine(interrupted, "files"));
        File.WriteAllText(Path.Combine(interrupted, "files", "BeagleTerm.exe"), "old-version");
        File.WriteAllText(Path.Combine(interrupted, "journal.txt"), "saved\tBeagleTerm.exe\r\nadded\tadded-by-the-new.dll\r\n");
        File.WriteAllText(Path.Combine(interrupted, "in-progress"), app);
        // The install that follows fails before it changes anything, so what is left is what the restore made.
        var hook = Path.Combine(_root, "fail-hook.ps1");
        File.WriteAllText(hook, "param($rel) throw 'stop here'");

        int code; string output;
        using (HoldDirectory(app))
            (code, output) = RunInstaller(home, source, "-InPlaceFileHook", hook);

        Assert.True(code != 0, output);
        Assert.Contains("Restoring the files an interrupted in-place install replaced", output);
        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.False(File.Exists(Path.Combine(app, "added-by-the-new.dll")));
        Assert.True(File.Exists(Path.Combine(app, "old-sentinel.txt")));
        Assert.Empty(RollbackDirs(app));
    }

    [SkippableFact]
    public void AFailedCopyLeavesTheWorkingInstallationUntouched()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();

        // An exclusively-open source file makes the copy fail part-way through.
        using (new FileStream(Path.Combine(source, "locked.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.NotEqual(0, RunInstaller(home, source).Code);
        }

        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.True(File.Exists(Path.Combine(app, "old-sentinel.txt")));
        Assert.False(Directory.Exists(app + ".new"));
        Assert.False(Directory.Exists(app + ".old"));
    }

    /// <summary>
    /// The push's .incoming folder is staged as hard links: 460 MB is not copied, and the retired install is
    /// deleted without freeing it twice. Safe there because rsync replaces a changed file by renaming a new one
    /// over it, which leaves the installed link on the old content.
    /// </summary>
    [SkippableFact]
    public void LinkSourceStagesHardLinksAndAReplacedSourceFileLeavesTheInstallAlone()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();

        var (code, output) = RunInstaller(home, source, "-LinkSource");

        Assert.True(code == 0, output);
        var exe = Path.Combine(source, "BeagleTerm.exe");
        File.AppendAllText(exe, "+in-place"); // the same file under both names
        Assert.Equal("new-version+in-place", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
        File.WriteAllText(exe + ".next", "next-version");
        File.Move(exe + ".next", exe, overwrite: true); // how rsync replaces it
        Assert.Equal("new-version+in-place", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
    }

    [SkippableFact]
    public void ASuccessfulInstallReplacesTheOldVersionAndLeavesNoStagingDirectories()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();

        Assert.Equal(0, RunInstaller(home, source).Code);

        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.False(File.Exists(Path.Combine(app, "old-sentinel.txt")));
        Assert.True(File.Exists(Path.Combine(app, "locked.dll")));
        Assert.False(Directory.Exists(app + ".new"));
        Assert.False(Directory.Exists(app + ".old"));
    }
}

/// <summary>What an install does when another one ran, or runs, between a push's look at the machine and its swap.</summary>
public sealed class InstallWindowsAfterAnotherInstallTests : InstallWindowsScriptTestBase
{
    /// <summary>
    /// A push compares commits under a lock that ends with the push, while an install it started can go on. The install
    /// is told what the push saw and replaces nothing when another build is there by then (push-windows-order model).
    /// </summary>
    [SkippableTheory]
    [InlineData("none")]
    [InlineData("unmarked")]
    [InlineData("1111111111111111111111111111111111111111")]
    public void AnInstallThatFindsAnotherBuildThanItsPushSawReplacesNothing(string seen)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows installer");
        var (home, app, source) = Lay();
        File.WriteAllText(Path.Combine(app, "build-commit"), new string('2', 40) + "\n");

        var (code, output) = RunInstaller(home, source, "-ExpectInstalled", seen);

        Assert.True(code == 1, output);
        Assert.Contains("Another build was installed meanwhile", output);
        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
        Assert.False(Directory.Exists(app + ".new"));
    }

    [SkippableTheory]
    [InlineData(null, "unmarked")]
    [InlineData("2222222222222222222222222222222222222222", "2222222222222222222222222222222222222222")]
    [InlineData("2222222222222222222222222222222222222222 changed", "2222222222222222222222222222222222222222")]
    [InlineData("not a commit", "unreadable")]
    public void AnInstallThatFindsWhatItsPushSawGoesOn(string? installed, string seen)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows installer");
        var (home, app, source) = Lay();
        if (installed is not null) File.WriteAllText(Path.Combine(app, "build-commit"), installed + "\n");

        var (code, output) = RunInstaller(home, source, "-ExpectInstalled", seen);

        Assert.True(code == 0, output);
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
    }

    /// <summary>
    /// The web host record is read under the install lock and after an interrupted swap was put back: read any earlier,
    /// the one in the restored directory is missed, and the web host stays off.
    /// </summary>
    [SkippableFact]
    public void TheWebHostRecordOfAnInterruptedInstallIsCarriedOver()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows installer");
        var (home, app, source) = Lay();
        File.WriteAllText(Path.Combine(source, "beagle-web.exe"), "x");
        File.WriteAllText(Path.Combine(app, "web-restart.json"), """{"launches":[{"arguments":"--serve --port 5297"}]}""");
        Directory.Move(app, app + ".old");

        var (code, output) = RunInstaller(home, source);

        Assert.True(code == 0, output);
        Assert.Contains("--serve --port 5297", File.ReadAllText(Path.Combine(app, "web-restart.json")));
    }

    /// <summary>
    /// The next push replaces the package folder while an install that outlived its push still stages from it: the push
    /// mark is away during that sync and is the other push's after it.
    /// </summary>
    [SkippableTheory]
    [InlineData(null)]
    [InlineData("22222222222222222222222222222222")]
    public void AnInstallWhosePackageWasReplacedMeanwhileReplacesNothing(string? now)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows installer");
        var (home, app, source) = Lay();
        var mark = Path.Combine(source, "push-mark");
        if (now is not null) File.WriteAllText(mark, now + "\n");
        var sent = new string('1', 32);

        var (code, output) = RunInstaller(home, source, "-ExpectSource", sent);

        Assert.True(code == 1, output);
        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
        Assert.False(Directory.Exists(app + ".new"));

        File.WriteAllText(mark, sent + "\n");
        (code, output) = RunInstaller(home, source, "-ExpectSource", sent);
        Assert.True(code == 0, output);
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
        Assert.False(File.Exists(Path.Combine(app, "push-mark")));
        Assert.True(File.Exists(mark)); // a retry of this push's install needs it
    }

    /// <summary>
    /// Two builds with uncommitted changes name the same commit. The second one's push replaces the package once the first
    /// one's install has staged it; the files keep their sizes, so only the push mark tells the two packages apart.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInstallWhosePackageWasReplacedByAnotherOfTheSameCommitReplacesNothing(bool link)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows installer");
        var (home, app, source) = Lay();
        string sent = new('1', 32), next = new('2', 32);
        File.WriteAllText(Path.Combine(source, "build-commit"), new string('3', 40) + " changed\n");
        File.WriteAllText(Path.Combine(source, "push-mark"), sent + "\n");
        var hook = Path.Combine(_root, "next-push.ps1");
        // As a push does it: the mark away, the changed file renamed over the old one, its own mark last.
        File.WriteAllText(hook, $$"""
            Remove-Item -LiteralPath '{{source}}\push-mark'
            [IO.File]::WriteAllText('{{source}}\next', 'NEW-VERSION')
            [IO.File]::Move('{{source}}\next', '{{source}}\BeagleTerm.exe', $true)
            [IO.File]::WriteAllText('{{source}}\push-mark', "{{next}}`n")
            """);

        var (code, output) = RunInstaller(home, source,
            ["-ExpectSource", sent, "-AfterStageHook", hook, .. link ? new[] { "-LinkSource" } : []]);

        Assert.True(code == 1, output);
        Assert.Contains(next, output); // the refusal names the mark it found; PowerShell wraps the sentence around it
        Assert.Equal("NEW-VERSION", File.ReadAllText(Path.Combine(source, "BeagleTerm.exe"))); // the hook ran
        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
        Assert.False(Directory.Exists(app + ".new"));
    }

    /// <summary>The copy began with another push's package, although the folder has the expected mark by the end.</summary>
    [SkippableFact]
    public void AnInstallThatStagedAnotherPushsMarkReplacesNothing()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows installer");
        var (home, app, source) = Lay();
        string sent = new('1', 32), other = new('2', 32);
        var mark = Path.Combine(source, "push-mark");
        File.WriteAllText(mark, other + "\n");
        var hook = Path.Combine(_root, "mark.ps1");
        File.WriteAllText(hook, $"[IO.File]::WriteAllText('{mark}', \"{sent}`n\")");

        var (code, output) = RunInstaller(home, source, "-ExpectSource", sent, "-AfterStageHook", hook);

        Assert.True(code == 1, output);
        Assert.Contains(other, output);
        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
        Assert.False(Directory.Exists(app + ".new"));
    }

    [SkippableFact]
    public void ASecondInstallTouchesNothingWhileAnotherHoldsTheInstallLock()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows installer");
        var (home, app, source) = Lay();
        // What an install in the middle of its swap looks like: without the lock, this one would move .old back.
        Directory.Move(app, app + ".old");
        using (new FileStream(app + ".install-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var (code, output) = RunInstaller(home, source, "-InstallLockWaitSec", "1");
            Assert.True(code == 1, output);
            Assert.Contains("Another install of", output);
            Assert.False(Directory.Exists(app));
        }

        var (after, afterOutput) = RunInstaller(home, source);
        Assert.True(after == 0, afterOutput);
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")));
    }
}

public sealed class InstallHeldDirectoryTests : InstallWindowsScriptTestBase
{
    [SkippableFact]
    public void AHeldDirectoryWithAFileInUseIsNotReplacedInPlace()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();

        int code; string output;
        using (HoldDirectory(app))
        using (new FileStream(Path.Combine(app, "old-sentinel.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            (code, output) = RunInstaller(home, source);

        Assert.True(code != 0, output);
        Assert.Contains("open in another process (old-sentinel.txt)", output);
        Assert.Equal("old-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.False(Directory.Exists(app + ".new"));
        Assert.Empty(RollbackDirs(app));
    }

    [SkippableFact]
    public void ALeftoverRollbackDirectoryIsRemoved()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        var stale = app + ".rollback-20260101-000000";
        Directory.CreateDirectory(Path.Combine(stale, "files"));
        File.WriteAllText(Path.Combine(stale, "files", "BeagleTerm.exe"), "older-version");

        var (code, output) = RunInstaller(home, source);

        Assert.True(code == 0, output);
        Assert.Empty(RollbackDirs(app));
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
    }

    [SkippableFact]
    public void ADirectoryHeldByAnUnseenProcessIsReplacedInPlace_AndTheOutputNamesTheRealErrorAndThePath()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        Directory.CreateDirectory(Path.Combine(app, "only-old"));
        File.WriteAllText(Path.Combine(app, "only-old", "gone.txt"), "x");

        int code; string output;
        using (HoldDirectory(app))
        {
            (code, output) = RunInstaller(home, source);
            // Still held: the install did not get there by moving it.
            Assert.Throws<IOException>(() => Directory.Move(app, app + ".probe"));
        }

        Assert.True(code == 0, output);
        Assert.Contains("System.IO.IOException", output);
        Assert.Contains("Installed by replacing files in place: the directory itself is held by a process this account cannot see", output);
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.Equal("<html/>", File.ReadAllText(Path.Combine(app, "wwwroot", "index.html")));
        Assert.True(File.Exists(Path.Combine(app, "locked.dll")));
        Assert.False(File.Exists(Path.Combine(app, "old-sentinel.txt")));
        Assert.False(Directory.Exists(Path.Combine(app, "only-old")));
        Assert.False(Directory.Exists(app + ".new"));
        Assert.False(Directory.Exists(app + ".old"));
        Assert.Empty(RollbackDirs(app));
    }

    [SkippableFact]
    public void AnUnheldDirectoryIsStillSwapped()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, _, source) = Lay();

        var (code, output) = RunInstaller(home, source);

        Assert.True(code == 0, output);
        Assert.Contains("Installed by swapping the directory", output);
        Assert.DoesNotContain("in place", output);
    }
}


public sealed class InstallDaemonAndDeployTests : InstallWindowsScriptTestBase
{
    /// <summary>
    /// The daemons a live upgrade keeps are handed to the new build after EITHER way of installing. The in-place
    /// path used to skip it, so on the tablet (whose directory is always held) every deploy left the old daemon
    /// serving and the new window attached to it. A real kept daemon is too heavy for this suite; the order is the
    /// contract: the handover comes after the files are in place and before the install reports success.
    /// </summary>
    [Fact]
    public void BothInstallPathsHandTheKeptDaemonsToTheNewBuild()
    {
        var script = File.ReadAllText(FindScript("install-windows.ps1"));
        static int After(string text, string what, int from)
        {
            var i = text.IndexOf(what, from, StringComparison.Ordinal);
            Assert.True(i >= 0, $"'{what}' not found after offset {from}");
            return i;
        }

        var swap = After(script, "[System.IO.Directory]::Move($stageDir, $appDir)", 0);
        var swapDone = After(script, "Installed by swapping the directory", swap);
        var swapHandover = After(script, "Complete-LiveUpgrade", swap);
        Assert.True(swapHandover < swapDone, "the swap path reports success before handing the daemons over");

        var inPlace = After(script, "Install-InPlace $stageDir $appDir", 0);
        var inPlaceDone = After(script, "Installed by replacing files in place", inPlace);
        var inPlaceHandover = After(script, "Complete-LiveUpgrade", inPlace);
        Assert.True(inPlaceHandover < inPlaceDone, "the in-place path never hands the kept daemons over");
    }

    /// <summary>
    /// A daemon the install keeps for a live upgrade is never killed by it, handed over or not. On the tablet
    /// (2026-12-09) the new build's --stop-local --live-first did not find the kept daemon ("No running local session
    /// daemon"), and the install killed it 15s later as one that "neither handed over nor stopped" — with every terminal
    /// and agent in it, the outcome a live upgrade exists to prevent. Here the package has no daemon to hand over to
    /// at all, the bluntest case of "not handed over".
    /// </summary>
    [SkippableFact]
    public void AKeptDaemonThatWasNotHandedOver_IsLeftRunning_NotKilled()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        var daemon = StartStandInImageDaemon(home, app);

        var (code, output) = RunInstaller(home, source, "-LiveUpgradeExitWaitSec", "1");

        Assert.True(code == 0, output);
        Assert.Contains($"Leaving 1 session daemon(s) running for a live upgrade: BeagleTerm.SessionServer.exe (pid {daemon.Id})", output);
        Assert.Contains($"Left the session daemon BeagleTerm.SessionServer.exe (pid {daemon.Id}) running", output);
        Assert.DoesNotContain("killing", output);
        Assert.False(daemon.HasExited, "the install killed the daemon it kept for the live upgrade");
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
    }

    /// <summary>-NoLiveUpgrade still stops the daemons before the swap, image daemons included, as installs always did.</summary>
    [SkippableFact]
    public void NoLiveUpgrade_StillStopsTheImageDaemons()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        var daemon = StartStandInImageDaemon(home, app);

        var (code, output) = RunInstaller(home, source, "-NoLiveUpgrade");

        Assert.True(code == 0, output);
        Assert.DoesNotContain("Leaving", output);
        Assert.True(daemon.WaitForExit(TestTimeouts.Hang), "-NoLiveUpgrade left the daemon running");
    }

    /// <summary>
    /// The install used to stop a fixed list of names (the GUI and the daemon), and the web host add-on, which
    /// also runs from the install directory, held it open: the swap failed and rolled back. Any exe under the
    /// directory, whatever its name, is now stopped.
    /// </summary>
    [SkippableFact]
    public void AnyProgramRunningFromTheInstallDirectoryIsStopped_WhateverItIsCalled()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        var addon = StartStandIn(Path.Combine(app, "addons", "some-future-addon.exe"), "--serve-something");

        var (code, output) = RunInstaller(home, source);

        Assert.True(code == 0, output);
        Assert.True(addon.WaitForExit(TestTimeouts.Hang), "the add-on still runs from the retired install");
        Assert.Contains("some-future-addon.exe", output);
        Assert.Equal("new-version", File.ReadAllText(Path.Combine(app, "BeagleTerm.exe")).Trim());
        Assert.False(Directory.Exists(app + ".old"));
    }

    /// <summary>
    /// A web host running before the install is stopped and RECORDED, never started by the install: started there it ran
    /// in the installer's session and with its token (session 0 and elevated over ssh) and started a daemon the window
    /// could not use. The record is the `BeagleTerm.exe --serve` arguments, in the new version's directory, for the window
    /// to start once its daemon is up (WebHostRestart).
    /// </summary>
    [SkippableFact]
    public void ARunningWebHostIsRecordedForTheWindow_NotStartedByTheInstall()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        // The new version carries the add-on too, as a package built with it does.
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(source, "beagle-web.exe"));
        const string Args = "--port 5299 --allow-host box.example.ts.net:8443 --instance work";
        var web = StartStandIn(Path.Combine(app, "beagle-web.exe"), Args);

        var (code, output) = RunInstaller(home, source, "-WebStopTimeoutSec", "1");

        Assert.True(code == 0, output);
        Assert.True(web.WaitForExit(TestTimeouts.Hang), "the old web host still runs");
        Assert.Contains("Stopping the web host add-on", output);
        Assert.DoesNotContain("Restarted the web host add-on", output);
        Assert.Empty(Process.GetProcessesByName("beagle-web").Where(p => SafePath(p)?.StartsWith(app, StringComparison.OrdinalIgnoreCase) == true));
        var record = File.ReadAllText(Path.Combine(app, "web-restart.json"));
        Assert.Contains("--serve /k rem " + Args, record);
    }

    /// <summary>With -WebLaunchesFile (push-windows-apply) the record goes to the caller's file, and none is left for the window.</summary>
    [SkippableFact]
    public void AWebHostIsRecordedInTheCallersFileWhenOneIsNamed()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the installer is Windows-only");
        var (home, app, source) = Lay();
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(source, "beagle-web.exe"));
        var web = StartStandIn(Path.Combine(app, "beagle-web.exe"), "--port 5298");
        var file = Path.Combine(_root, "launches.json");

        var (code, output) = RunInstaller(home, source, "-WebStopTimeoutSec", "1", "-WebLaunchesFile", file);

        Assert.True(code == 0, output);
        Assert.True(web.WaitForExit(TestTimeouts.Hang), "the old web host still runs");
        Assert.Contains("--serve /k rem --port 5298", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(app, "web-restart.json")));
    }

    /// <summary>
    /// push-windows-apply.ps1's own retry: an install refused because a GUI is running (exit 3) is
    /// run again after another close, a bounded number of times. Runs under Windows PowerShell, as the
    /// deploy does, with a stand-in install script that refuses the first two times.
    /// </summary>
    [SkippableFact]
    public void TheDeployRetriesAnInstallRefusedForARunningGui()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (home, _, source) = Lay();
        var (count, fake) = FakeInstall(refusals: 2);

        var (code, output) = Run("powershell.exe", FindScript("push-windows-apply.ps1"), home,
            "-Source", source, "-InstallScript", fake, "-NoRelaunch");

        Assert.True(code == 0, output);
        Assert.Equal(3, InstallCalls(count, output).Length);
        Assert.Contains("retrying (attempt 3 of 3)", output);
        Assert.All(InstallCalls(count, output), line => Assert.Contains("-CloseGui", line));
    }

    /// <summary>
    /// Without these two the install would check nothing and still succeed. The record's name differs per run: an install
    /// that outlived its push shares no file with the next one.
    /// </summary>
    [SkippableFact]
    public void TheDeployTellsTheInstallWhatItsPushSawAndSent()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (home, _, source) = Lay();
        var (count, fake) = FakeInstall(refusals: 0);
        string seen = new('1', 40), sent = new('2', 32);

        var said = "";
        for (var push = 0; push < 2; push++)
        {
            var (code, output) = Run("powershell.exe", FindScript("push-windows-apply.ps1"), home,
                "-Source", source, "-InstallScript", fake, "-NoRelaunch", "-ExpectInstalled", seen, "-ExpectSource", sent);
            Assert.True(code == 0, output);
            said = output;
        }

        var calls = InstallCalls(count, said);
        Assert.Equal(2, calls.Length);
        Assert.All(calls, call => Assert.Contains($"installed={seen} source={sent} web=", call));
        Assert.NotEqual(calls[0], calls[1]);
    }

    [SkippableFact]
    public void TheDeployGivesUpAfterItsAttemptsAndFails()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (home, _, source) = Lay();
        var (count, fake) = FakeInstall(refusals: 10);

        var (code, output) = Run("powershell.exe", FindScript("push-windows-apply.ps1"), home,
            "-Source", source, "-InstallScript", fake, "-NoRelaunch", "-InstallAttempts", "2");

        Assert.True(code != 0, output);
        Assert.Equal(2, InstallCalls(count, output).Length);
        Assert.Contains("exit 3", output);
    }

    /// <summary>
    /// With no -InstallScript the deploy runs the install-windows.ps1 beside it. Windows PowerShell
    /// leaves $PSScriptRoot empty in a param default, so a default computed there failed every real
    /// deploy before it closed anything (found on the Windows box, not by the tests above, which all
    /// name their install script).
    /// </summary>
    [SkippableFact]
    public void TheDeployRunsTheInstallScriptBesideIt()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (home, _, source) = Lay();
        var tools = Directory.CreateDirectory(Path.Combine(_root, "tools")).FullName;
        File.Copy(FindScript("push-windows-apply.ps1"), Path.Combine(tools, "push-windows-apply.ps1"));
        File.Copy(FindScript("windows-gui-close.ps1"), Path.Combine(tools, "windows-gui-close.ps1"));
        File.Copy(FindScript("windows-appdir-processes.ps1"), Path.Combine(tools, "windows-appdir-processes.ps1"));
        var (count, _) = FakeInstall(refusals: 0, Path.Combine(tools, "install-windows.ps1"));

        var (code, output) = Run("powershell.exe", Path.Combine(tools, "push-windows-apply.ps1"), home,
            "-Source", source, "-NoRelaunch");

        Assert.True(code == 0, output);
        Assert.Single(InstallCalls(count, output));
    }
}

/// <summary>
/// The warning push-windows-apply.ps1 gives before it closes a running window, with its waits shortened. The window's side
/// is the real <see cref="BeagleTerm.App.Updates.UpdateNotice"/> on the same folder; what is closed is the stand-in GUI.
/// </summary>
public sealed class InstallUpdateNoticeTests : InstallWindowsScriptTestBase
{
    /// <summary>Runs the push against a running stand-in GUI. <paramref name="choices"/> are pressed one after another, each on the notice that took up the one before; null: no window shows the warning.</summary>
    private (string Output, string Dir, string[] Calls) Push(string[]? choices, params string[] waits)
    {
        var (home, app, source) = Lay();
        StartStandInGui(app);
        var (count, fake) = FakeInstall(refusals: 0);
        var dir = Path.Combine(home, ".config", "beagleterm");
        using var window = new BeagleTerm.App.Updates.UpdateNotice(dir);
        if (choices is not null)
        {
            var left = new Queue<string>(choices);
            string? last = null;
            window.Changed += (n, notSaved) =>
            {
                if (n is null || n.Choice != last || !left.TryDequeue(out var next)) return;
                last = next;
                // Not from inside the event: that is the look which found the notice.
                _ = Task.Run(() => window.Answer(n.Id, next));
            };
            window.PageAsks();
        }
        var (code, output) = Run("powershell.exe", FindScript("push-windows-apply.ps1"), home,
            new[] { "-Source", source, "-InstallScript", fake, "-NoRelaunch" }.Concat(waits).ToArray());
        Assert.True(code == 0, output);
        Assert.False(File.Exists(Path.Combine(dir, "update-notice.json")), "the notice was left behind");
        Assert.False(File.Exists(Path.Combine(dir, "update-answer.json")), "the answer was left behind");
        Assert.All(_guis, g => Assert.True(g.WaitForExit(TestTimeouts.Hang), "the window was not closed"));
        return (output, dir, InstallCalls(count, output));
    }

    [SkippableFact]
    public void AWindowThatDoesNotShowTheWarningIsClosedAsBefore()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (output, _, calls) = Push(null, "-NoticeSeenSec", "1", "-NoticeAnswerSec", "3600");
        Assert.Contains("goes ahead (not-shown)", output);
        Assert.Single(calls);
    }

    [SkippableFact]
    public void WithoutAnAnswerTheUpdateGoesAhead()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (output, _, calls) = Push([], "-NoticeSeenSec", "60", "-NoticeAnswerSec", "8");
        Assert.Contains("goes ahead (unanswered)", output);
        Assert.Single(calls);
    }

    [SkippableFact]
    public void ADelayHoldsTheUpdateForItsTime()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (output, _, _) = Push(["delay"], "-NoticeSeenSec", "60", "-NoticeAnswerSec", "60", "-NoticeDelaySec", "3");
        Assert.Contains("The user chose 'delay'", output);
        Assert.Contains("goes ahead (delay-over)", output);
    }

    [SkippableFact]
    public void WaitUntilDoneHoldsTheUpdateUntilTheUserSaysNow()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (output, _, _) = Push(["wait", "now"], "-NoticeSeenSec", "60", "-NoticeAnswerSec", "60");
        Assert.Contains("The user chose 'wait'", output);
        Assert.Contains("goes ahead (told)", output);
    }

    [SkippableTheory]
    [InlineData("wait")]
    [InlineData("delay")]
    public void TheLimitEndsTheWaitWhateverWasChosen(string choice)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (output, _, _) = Push([choice], "-NoticeSeenSec", "60", "-NoticeAnswerSec", "60", "-NoticeLimitSec", "12");
        Assert.Contains($"The user chose '{choice}'", output);
        Assert.Contains("goes ahead (limit)", output);
    }

    /// <summary>A push that lost its lock while it waited would be refused by the install, after the window was closed for nothing.</summary>
    [SkippableFact]
    public void APackageReplacedDuringTheWaitLeavesTheWindowOpen()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the deploy script is Windows-only");
        var (home, app, source) = Lay();
        StartStandInGui(app);
        var (count, fake) = FakeInstall(refusals: 0);
        File.WriteAllText(Path.Combine(source, "push-mark"), new string('3', 32));

        var (code, output) = Run("powershell.exe", FindScript("push-windows-apply.ps1"), home, "-Source", source,
            "-InstallScript", fake, "-NoRelaunch", "-NoticeSeenSec", "1", "-ExpectSource", new string('2', 32));

        Assert.NotEqual(0, code);
        Assert.Contains("Another push replaced the package", output);
        Assert.False(File.Exists(count));
        Assert.All(_guis, g => Assert.False(g.HasExited));
    }
}
