using System.Text.Json;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>One web host per instance: web.lock is exclusive while held, and free again once released.</summary>
public sealed class WebHostLockTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bt-weblock-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ASecondHost_CannotTakeTheLock_UntilTheFirstReleasesIt()
    {
        var path = Path.Combine(_dir, "web.lock");
        using (var first = WebHostLock.TryAcquire(path))
        {
            Assert.NotNull(first);
            Assert.Null(WebHostLock.TryAcquire(path));
        }
        using var again = WebHostLock.TryAcquire(path);
        Assert.NotNull(again);
    }

    [Fact]
    public void TheInfoFile_SaysWhereTheHostListens_AndGoesWithIt()
    {
        var info = Path.Combine(_dir, "web.json");
        using (var held = WebHostLock.TryAcquire(Path.Combine(_dir, "web.lock")))
        {
            held!.PublishInfo(info, 5290);
            using var doc = JsonDocument.Parse(File.ReadAllText(info));
            Assert.Equal(Environment.ProcessId, doc.RootElement.GetProperty("pid").GetInt32());
            Assert.Equal(5290, doc.RootElement.GetProperty("port").GetInt32());
            Assert.Equal("http://127.0.0.1:5290/", doc.RootElement.GetProperty("url").GetString());
            Assert.False(File.Exists(info + ".tmp"));
        }
        Assert.False(File.Exists(info));
    }

    /// <summary>
    /// The app's update path starts a stopped host again from web.json's <c>args</c>
    /// (WebHostResume), so they are the host's own arguments, in order, and the app reads them back.
    /// </summary>
    [Fact]
    public void TheInfoFile_CarriesTheArgumentsTheHostWasStartedWith()
    {
        var info = Path.Combine(_dir, "web.json");
        string[] args = ["--port", "5290", "--allow-host", "box.tail1.ts.net:8443", "--instance", "work"];
        using var held = WebHostLock.TryAcquire(Path.Combine(_dir, "web.lock"));
        // This process stands in for the host: web.json names a live pid.
        held!.PublishInfo(info, 5290, args);

        var control = new BeagleTerm.App.RemoteAccess.WebHostControl(info, Path.Combine(_dir, "web.sock"));
        Assert.Equal(args, control.RunningArgs());

        held.PublishInfo(info, 5290);
        Assert.Empty(control.RunningArgs()!);
    }

    [Fact]
    public void TheLockPath_IsPerInstance_InTheStateDirectory()
    {
        var settings = BeagleTerm.Utilities.PathSettings.Current;
        var dev = BeagleTerm.Utilities.BeagleTermPaths.WebLockPathFor("dev", settings);
        var e2e = BeagleTerm.Utilities.BeagleTermPaths.WebLockPathFor("e2e", settings);
        Assert.NotEqual(dev, e2e);
        Assert.Equal("web.lock", Path.GetFileName(dev));
        Assert.Equal(BeagleTerm.Utilities.BeagleTermPaths.StateDirectoryFor("dev", settings), Path.GetDirectoryName(dev));
        Assert.Equal(Path.GetDirectoryName(dev),
            Path.GetDirectoryName(BeagleTerm.Utilities.BeagleTermPaths.WebInfoPathFor("dev", settings)));
    }
}
