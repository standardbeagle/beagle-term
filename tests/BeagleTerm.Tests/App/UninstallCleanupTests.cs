using BeagleTerm.App;
using BeagleTerm.Utilities;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <see cref="UninstallCleanup"/> with fake steps: every instance's session server is stopped through the shared
/// stop, then strays, then the server images; a step that hangs or throws never stops the rest or overruns
/// Velopack's 30s; and the log always says user data was kept.
/// </summary>
public sealed class UninstallCleanupTests
{
    private static readonly IReadOnlyList<string> Kept = ["/home/u/.config/beagleterm", "/home/u/AppData/Local/Photino"];

    private sealed class Recorder
    {
        public readonly List<string> Order = [];
        public readonly List<string> Log = [];
        public void Add(string step) { lock (Order) Order.Add(step); }
        public void Write(string line) { lock (Log) Log.Add(line); }
    }

    private static UninstallCleanup.Steps Steps(Recorder r,
        Func<Action<string>, IReadOnlyList<LocalServerDiscovery.Stopped>>? daemons = null,
        Func<Action<string>, IReadOnlyList<string>>? strays = null,
        Action<Action<string>>? prune = null) => new(
            StopDaemons: daemons ?? (_ => { r.Add("daemons"); return [new("/run/beagle-term", 101, true), new("/run/beagle-term-e2e", 202, false)]; }),
            StopStrays: strays ?? (_ => { r.Add("strays"); return ["BeagleTerm.PtyHost pid 303 (/x/ptyhost/BeagleTerm.PtyHost.exe)"]; }),
            PruneCopies: prune ?? (_ => r.Add("prune")),
            KeptUserData: Kept);

    [Fact]
    public void StopsDaemons_ThenStrays_ThenPrunes_AndLogsEachStop()
    {
        var r = new Recorder();

        var outcome = UninstallCleanup.Run(Steps(r), r.Write, TimeSpan.FromSeconds(25));

        Assert.Equal(new[] { "daemons", "strays", "prune" }, r.Order);
        Assert.Equal(new[] { 101, 202 }, outcome.Daemons.Select(d => d.Pid));
        Assert.Contains(r.Log, l => l.Contains("pid 101") && l.Contains("/run/beagle-term") && !l.Contains("killed"));
        Assert.Contains(r.Log, l => l.Contains("pid 202") && l.Contains("killed after the grace period"));
        Assert.Contains(r.Log, l => l.Contains("ended BeagleTerm.PtyHost pid 303"));
        Assert.False(outcome.DaemonsTimedOut || outcome.StraysTimedOut || outcome.PruneTimedOut);
    }

    [Fact]
    public void Log_SaysUserDataIsKept_AndWhere()
    {
        var r = new Recorder();

        UninstallCleanup.Run(Steps(r), r.Write, TimeSpan.FromSeconds(25));

        var line = Assert.Single(r.Log, l => l.Contains("user data is kept"));
        Assert.Contains("transcripts", line);
        Assert.Contains("vault", line);
        foreach (var k in Kept) Assert.Contains(k, line);
    }

    [Fact]
    public void NoDaemonRunning_IsSaid()
    {
        var r = new Recorder();

        UninstallCleanup.Run(Steps(r, daemons: _ => []), r.Write, TimeSpan.FromSeconds(25));

        Assert.Contains(r.Log, l => l.Contains("no session server was running"));
    }

    [Fact]
    public void AHangingDaemonStop_IsBounded_AndTheImagesAreStillPruned()
    {
        var r = new Recorder();
        using var release = new ManualResetEventSlim();
        try
        {
            // The budget leaves the stop nothing beyond the other steps' shares, so it is abandoned at once.
            var budget = UninstallCleanup.StrayShare + UninstallCleanup.PruneShare;
            var outcome = UninstallCleanup.Run(Steps(r, daemons: _ =>
            {
                release.Wait(TestTimeouts.Hang);
                return [];
            }), r.Write, budget);

            Assert.True(outcome.DaemonsTimedOut);
            Assert.Contains("prune", r.Order);
            Assert.Contains(r.Log, l => l.Contains("still stopping the session servers"));
            Assert.Contains(r.Log, l => l.Contains("user data is kept"));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void AThrowingStep_IsLogged_AndTheRestStillRuns()
    {
        var r = new Recorder();

        var outcome = UninstallCleanup.Run(Steps(r,
            daemons: _ => throw new IOException("discovery broke"),
            strays: _ => throw new InvalidOperationException("no access")), r.Write, TimeSpan.FromSeconds(25));

        Assert.Equal(new[] { "prune" }, r.Order);
        Assert.Empty(outcome.Daemons);
        Assert.Contains(r.Log, l => l.Contains("stopping the session servers failed") && l.Contains("discovery broke"));
        Assert.Contains(r.Log, l => l.Contains("ending the PTY hosts failed"));
        Assert.Contains(r.Log, l => l.Contains("user data is kept"));
    }

    [Fact]
    public void TheRealSteps_StopEveryInstance_AndKeepTheDataRoot()
    {
        var steps = UninstallCleanup.ForThisUser();

        Assert.Contains(steps.KeptUserData, k => string.Equals(k, BeagleTermPaths.DataDirectoryFor(null), StringComparison.OrdinalIgnoreCase));
        // Wherever the daemon's image is now or was before, the roots the uninstall searches cover it.
        var roots = BeagleTermPaths.ProgramCopyRoots(PathSettings.Current, OperatingSystem.IsWindows(),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Assert.All(new[] { BeagleTermPaths.ServerImageDirectory, BeagleTermPaths.FormerServerImageDirectory, BeagleTermPaths.PromptTableDirectory },
            images => Assert.Contains(roots, root => UninstallCleanup.IsUnder(images, root)));
    }

    [Theory]
    [InlineData(@"C:\Users\u\.config\beagleterm\server-images\abc\BeagleTerm.SessionServer.exe", @"C:\Users\u\.config\beagleterm", true)]
    [InlineData(@"c:\users\u\.CONFIG\beagleterm\ptyhost\x\BeagleTerm.PtyHost.exe", @"C:\Users\u\.config\beagleterm\", true)]
    [InlineData(@"C:\Users\u\.config\beagleterm", @"C:\Users\u\.config\beagleterm", true)]
    [InlineData(@"C:\Users\u\.config\beagleterm-other\x.exe", @"C:\Users\u\.config\beagleterm", false)]
    [InlineData(@"C:\src\beagle-term\bin\BeagleTerm.SessionServer.exe", @"C:\Users\u\.config\beagleterm", false)]
    [InlineData("/home/u/.config/beagleterm/server-images/a/x", "/home/u/.config/beagleterm", true)]
    [InlineData("/x", "", false)]
    public void IsUnder_IsCaseAndSeparatorBlind_AndRespectsBoundaries(string path, string root, bool expected)
        => Assert.Equal(expected, UninstallCleanup.IsUnder(path, root));

    /// <summary>The cleanup's own deletions, over the folders as they are on Windows: only the program copies go, of every instance.</summary>
    [Fact]
    public void Uninstall_LeavesEveryFileOfTheUsers_InBothDataFolders()
    {
        using var tmp = TestTempDir.Create("uninstall");
        string Write(string relative)
        {
            var path = tmp.File(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, relative);
            return path;
        }
        var local = "AppData/Local/beagle-term";
        var data = ".config/beagleterm";
        string[] users =
        [
            .. new[] { local, data }.SelectMany(root => new[]
            {
                Write($"{root}/sessions.db"), Write($"{root}/desktops.db"), Write($"{root}/transcripts/pipes/a.jsonl"),
                Write($"{root}/secrets/vault"), Write($"{root}/instances/dev/sessions.db"),
            }),
            Write($"{local}/crash-1.log"), Write($"{data}/ptyhost/ptyhost.log"), Write($"{data}/instances/dev/ptyhost/ptyhost.lock"),
            Write($"{data}/ptyhost/mine/notes.txt"),
        ];
        foreach (var root in new[] { $"{local}/programs", $"{local}/programs/instances/dev", data, $"{data}/instances/dev" })
        {
            Write($"{root}/server-images/aaaa1111/BeagleTerm.SessionServer.dll");
            Write($"{root}/ptyhost/bbbb2222/BeagleTerm.PtyHost.dll");
            Write($"{root}/pshost/cccc3333/BeagleTerm.SessionServer.dll");
            Write($"{root}/tbl/dddd4444/BeagleTerm.Tbl.dll");
        }

        var r = new Recorder();
        UninstallCleanup.Run(Steps(r, prune: log =>
        {
            UninstallCleanup.PruneCopies(tmp.File($"{local}/programs"), log);
            UninstallCleanup.PruneCopies(tmp.File(data), log);
        }), r.Write, TimeSpan.FromSeconds(25));

        Assert.False(Directory.Exists(tmp.File($"{local}/programs")));
        Assert.Empty(Directory.GetFiles(tmp.Path, "*.dll", SearchOption.AllDirectories));
        Assert.All(users, path => Assert.Equal(Path.GetRelativePath(tmp.Path, path).Replace('\\', '/'), File.ReadAllText(path)));
    }

    /// <summary>
    /// The installer (Velopack, packId BeagleTerm) owns %LOCALAPPDATA%\BeagleTerm, and an uninstall deletes the whole folder
    /// after our cleanup. So nothing of the user's may ever be kept in it. The smoke test does a real uninstall.
    /// </summary>
    [Fact]
    public void NoLocationOfOurs_IsInTheInstallersFolder()
    {
        var installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BeagleTerm");
        var ours = BeagleTermPaths.Describe(PathSettings.Current).Select(l => l.Path).OfType<string>().Where(Path.IsPathRooted)
            .Concat(UninstallCleanup.ForThisUser().KeptUserData).ToList();
        Assert.NotEmpty(ours);
        Assert.All(ours, path => Assert.False(UninstallCleanup.IsUnder(path, installer), $"{path} is deleted by an uninstall"));
    }

    [Fact]
    public void WithTheDataSetting_TheCopiesFromBeforeItWasSet_AreStillFound()
    {
        var settings = PathSettings.Resolve(v => v == "BEAGLE_DATA_DIR" ? Path.GetFullPath("/d/bt") : null, null, null, "/home/u");
        Assert.Equal([Path.Combine("/local", "beagle-term", "programs"), Path.GetFullPath("/d/bt"), BeagleTermPaths.ConfigRoot],
            BeagleTermPaths.ProgramCopyRoots(settings, windows: true, "/local"));
        Assert.Equal([Path.GetFullPath("/d/bt"), BeagleTermPaths.ConfigRoot], BeagleTermPaths.ProgramCopyRoots(settings, windows: false, "/local"));
        var none = PathSettings.Resolve(_ => null, null, null, "/home/u");
        Assert.Equal([BeagleTermPaths.ConfigRoot], BeagleTermPaths.ProgramCopyRoots(none, windows: false, "/local"));
    }

    [SkippableFact]
    public void AFolderThatCannotBeRead_DoesNotKeepTheOthers_AndTheUsersFolderStays()
    {
        Skip.If(OperatingSystem.IsWindows(), "takes the right to read away with a Unix mode");
        using var tmp = TestTempDir.Create("uninstall-unreadable");
        string Copy(string folder)
        {
            var dir = Directory.CreateDirectory(Path.Combine(tmp.Path, folder, "abc")).FullName;
            File.WriteAllText(Path.Combine(dir, "BeagleTerm.X.dll"), "x");
            return dir;
        }
        var closed = Copy("server-images");
        var open = Copy("ptyhost");
        File.SetUnixFileMode(closed, UnixFileMode.None);
        try { UninstallCleanup.PruneCopies(tmp.Path, _ => { }, keepRoot: true); }
        finally { if (Directory.Exists(closed)) File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.False(Directory.Exists(open));
        Assert.True(Directory.Exists(tmp.Path));
    }
}
