using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.Settings;
using BeagleTerm.SessionServer.Shutdown;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Settings;

/// <summary>
/// Every setting of <c>server.kdl</c> and <c>backlog.kdl</c>, changed under a session server that runs. In a collection of its own kind
/// because the server's settings hold for the whole process.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class LiveSettingsTests : IAsyncLifetime
{
    private readonly Daemon _daemon = Daemon.CreateIsolatedForTests();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _daemon.DisposeAsync();

    private void Put(string file, string text)
    {
        File.WriteAllText(Path.Combine(_daemon.IsolatedStateRootForTests!, file), text);
        _daemon.LookAtSettings();
        _daemon.LookAtSettings();
    }

    /// <summary>Each setting: a value that is not the default, and what the code that uses it then goes by.</summary>
    private Dictionary<string, (string Value, Func<object?> Used, object? Then)> Cases() => new()
    {
        ["max-clients"] = ("5", () => ClientPlaces.MaxCalls, 5),
        ["screen-scrollback"] = ("7", () => new PtyScreen("t", 80, 24).Scrollback, 7),
        ["shutdown-grace-seconds"] = ("12", () => ShutdownPlanner.DefaultGrace, TimeSpan.FromSeconds(12)),
        ["detached-shell-retention-hours"] = ("6", () => _daemon.HandlerForTests<SmRpcHandler>().ShellRetention.Limit, TimeSpan.FromHours(6)),
        ["backlog-source-poll-seconds"] = ("120", () => _daemon.HandlerForTests<BacklogRpcHandler>().Sources!.PullInterval, TimeSpan.FromSeconds(120)),
        ["fleet-gate"] = ("off", () => FleetAllocations.GateEnabled, false),
        ["fleet-wrap"] = ("off", () => FleetAllocations.WrapEnabled, false),
        ["fleet-overuse"] = ("off", () => FleetOveruse.TakesUp, false),
        ["min-free-disk-mb"] = ("1", () => new DiskSpaceGuard(_daemon.IsolatedStateRootForTests!, DiskSpaceGuard.HostFloor, "t", _ => 2 << 20).HasRoom(out _), true),
        ["prompt-cache-warn-tokens"] = ("5000", () => ServerSettings.Current.PromptCacheWarnTokens, 5000),
        ["compress-output"] = ("off", () => ServerSettings.Current.CompressOutput, false),
        ["host-psi-busy"] = ("41", () => ServerSettings.Current.Health.PsiBusy, 41.0),
        ["disk-low-percent"] = ("42", () => ServerSettings.Current.Health.DiskLowPercent, 42.0),
        ["disk-low-gb"] = ("43", () => ServerSettings.Current.Health.DiskLowGb, 43.0),
        ["disk-critical-percent"] = ("44", () => ServerSettings.Current.Health.DiskCriticalPercent, 44.0),
        ["disk-critical-gb"] = ("45", () => ServerSettings.Current.Health.DiskCriticalGb, 45.0),
    };

    [Fact]
    public void EveryServerSettingCountsWhileTheServerRuns_AndABrokenFileChangesNone()
    {
        var cases = Cases();
        Assert.Equal(ServerSettings.Names.Order(), cases.Keys.Order());
        foreach (var (name, (value, used, then)) in cases)
        {
            var before = used();
            Assert.NotEqual(then, before);
            Put(ServerSettings.FileName, $"{name} \"{value}\"\n");
            Assert.True(Equals(then, used()), $"{name} \"{value}\" does not count: {used()}");
            Put(ServerSettings.FileName, $"{name} \"nonsense\"\n");
            Assert.True(Equals(then, used()), $"{name}: a broken file counted: {used()}");
            Put(ServerSettings.FileName, "");
            Assert.True(Equals(before, used()), $"{name}: the default is not back: {used()}");
        }
    }

    [Fact]
    public void AScreenKeepsTheScrollbackItWasMadeWith()
    {
        static string Printed(PtyScreen screen)
        {
            screen.Feed(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 60).Select(i => $"line{i}.\r\n"))));
            return Encoding.UTF8.GetString(Convert.FromBase64String(screen.TrySerialize()!));
        }
        var old = new PtyScreen("old", 80, 10);
        Put(ServerSettings.FileName, "screen-scrollback \"5\"");
        Assert.Contains("line0.", Printed(old));
        var text = Printed(new PtyScreen("new", 80, 10));
        Assert.DoesNotContain("line30.", text);
        Assert.Contains("line59.", text);
    }

    [Fact]
    public void TheBacklogsSettingsCountWhileTheServerRuns()
    {
        var backlog = _daemon.BacklogForTests;
        Assert.Equal((false, false), (backlog.PlansFirst, backlog.IsLimitSet));
        Put(BacklogSettings.FileName, "plans \"on\"\nmax-running \"3\"");
        Assert.Equal((true, 3), (backlog.PlansFirst, backlog.MaxRunning));
        Put(BacklogSettings.FileName, "plans \"off\"\nmax-running \"many\"");
        Assert.Equal((true, 3), (backlog.PlansFirst, backlog.MaxRunning));
        Assert.Contains(BacklogSettings.FileName, backlog.SettingsFile!.Problem);
        Assert.True(backlog.IsLimitSet);
        Put(BacklogSettings.FileName, "");
        Assert.Equal((false, false), (backlog.PlansFirst, backlog.IsLimitSet));
    }
}
