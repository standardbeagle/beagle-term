using BeagleTerm.App.RemoteAccess;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A web host is stopped through its own stop and started again with the arguments it had: an install or an
/// update used to leave it dead (or, on the tablet, fail because it held the install directory open). These pin
/// the exit event's name, which bctl and scripts/windows-appdir-processes.ps1 mirror, the update path's
/// record, and the log-in entries the uninstaller removes.
/// </summary>
public sealed class WebHostStopAndResumeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-webresume-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void TheExitEventIsNamedByPid_AndReachedFromAnotherSessionThroughItsSessionDirectory()
    {
        Assert.Equal(@"Local\beagle-web.4242.Exit", WebHostExitEvent.EventName(4242));
        Assert.Equal(@"Session\1\beagle-web.4242.Exit", WebHostExitEvent.SessionEventName(1, 4242));
    }

    [SkippableFact]
    public void ARequestSetsTheEventTheHostListensOn()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the exit event is the Windows stop; Unix has SIGTERM");
        using var asked = new ManualResetEventSlim();
        using var listening = WebHostExitEvent.Listen(asked.Set);
        Assert.NotNull(listening);

        Assert.True(WebHostExitEvent.Request(Environment.ProcessId));
        Assert.True(asked.Wait(TestTimeouts.Hang), "the host never heard the request");
    }

    [Fact]
    public void ARequestToAProcessWithNoEventIsRefused_SoTheCallerKillsInstead()
    {
        // No listener in this process now (or not Windows): there is nothing to set.
        Assert.False(WebHostExitEvent.Request(Environment.ProcessId));
    }

    [Fact]
    public void TheUpdateRecordGivesBackTheArgumentsOnce()
    {
        var path = Path.Combine(_dir, WebHostResume.FileName);
        Assert.Null(WebHostResume.Take(path));

        File.WriteAllText(path, """{"args":["--port","5290","--allow-host","box.tail1.ts.net:8443"]}""");
        Assert.Equal(new[] { "--port", "5290", "--allow-host", "box.tail1.ts.net:8443" }, WebHostResume.Take(path)!);
        // Taken before the start, so a host that cannot start is not retried at every launch.
        Assert.False(File.Exists(path));
        Assert.Null(WebHostResume.Take(path));

        File.WriteAllText(path, "not json");
        Assert.Null(WebHostResume.Take(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void RecordAndStopDoesNothingWhenNoHostRuns()
    {
        var path = Path.Combine(_dir, WebHostResume.FileName);
        var control = new WebHostControl(Path.Combine(_dir, "web.json"), Path.Combine(_dir, "web.sock"));
        var log = new List<string>();
        WebHostResume.RecordAndStop(control, path, TimeSpan.FromSeconds(1), log.Add);
        Assert.False(File.Exists(path));
        Assert.Empty(log);
    }

    private WebHostControl ControlFor(int pid, DateTimeOffset startedAt, string args = ""","args":["--port","5290","--allow-host","box.tail1.ts.net:8443"]""")
    {
        var info = Path.Combine(_dir, "web.json");
        File.WriteAllText(info, $"{{\"pid\":{pid},\"port\":5290,\"startedAt\":\"{startedAt:o}\"{args}}}");
        return new WebHostControl(info, Path.Combine(_dir, "web.sock"));
    }

    [Fact]
    public void AHostThatEndedWithoutBeingStoppedIsFoundWithItsArguments()
    {
        var control = ControlFor(int.MaxValue, DateTimeOffset.UtcNow);   // no such process
        Assert.Null(control.Running());
        Assert.Equal(new[] { "--port", "5290", "--allow-host", "box.tail1.ts.net:8443" }, control.Died()!.Args);
        Assert.Null(control.Died()!.Ended);
        // Still there for the next try, should this start fail.
        Assert.NotNull(control.Died());
    }

    [Fact]
    public void ARunningHostDidNotDie()
    {
        var control = ControlFor(Environment.ProcessId, DateTimeOffset.UtcNow);
        Assert.NotNull(control.Running());
        Assert.Null(control.Died());
    }

    [Fact]
    public void AReusedPidIsNotTheHost()
    {
        // This process started long after that web.json was published: it only has the same pid.
        var control = ControlFor(Environment.ProcessId, DateTimeOffset.UtcNow.AddDays(-30));
        Assert.Null(control.Running());
        Assert.NotNull(control.Died());
    }

    [Fact]
    public void AStoppedHostOrOneWithNoRecordedArgumentsIsNotStartedAgain()
    {
        Assert.Null(new WebHostControl(Path.Combine(_dir, "web.json"), Path.Combine(_dir, "web.sock")).Died());
        Assert.Null(ControlFor(int.MaxValue, DateTimeOffset.UtcNow, args: "").Died());
        File.WriteAllText(Path.Combine(_dir, "web.json"), "not json");
        Assert.Null(new WebHostControl(Path.Combine(_dir, "web.json"), Path.Combine(_dir, "web.sock")).Died());
    }

    [Fact]
    public void TheLogInEntryIsNamedPerInstance_AndOnlyThoseNamesAreOurs()
    {
        Assert.Equal("BeagleTermWeb", WebAutostart.NameFor("default"));
        Assert.Equal("BeagleTermWeb-work", WebAutostart.NameFor("work"));
        Assert.True(WebAutostart.IsOurs("BeagleTermWeb"));
        Assert.True(WebAutostart.IsOurs("BeagleTermWeb-work"));
        Assert.False(WebAutostart.IsOurs("BeagleTermWebX"));
        Assert.False(WebAutostart.IsOurs("OneDrive"));
    }

    [SkippableFact]
    public void TheUninstallerRemovesEveryLogInEntryAndNothingElse()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the Run key is Windows'");
        if (!OperatingSystem.IsWindows()) return;
        // A key of the test's own, never the user's real Run key.
        var key = $@"Software\BeagleTermTests\Run-{Guid.NewGuid():N}";
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key))
            {
                k.SetValue("BeagleTermWeb", @"""C:\bt\BeagleTerm.exe"" --serve --port 5290");
                k.SetValue("BeagleTermWeb-work", @"""C:\bt\BeagleTerm.exe"" --serve --port 5291 --instance work");
                k.SetValue("OtherApp", @"C:\other.exe");
            }

            var removed = WebAutostart.RemoveAll(key);

            Assert.Equal(new[] { "BeagleTermWeb", "BeagleTermWeb-work" }, removed.Order());
            using var after = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key)!;
            Assert.Equal(new[] { "OtherApp" }, after.GetValueNames());
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }
}
