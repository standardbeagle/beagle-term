using Xunit;
using BeagleTerm.Utilities;

namespace BeagleTerm.Tests.ServerImages;

/// <summary>
/// The installed daemon's server image (<see cref="ServerImage"/>): the copy it runs from on Windows so the install
/// directory can be swapped under it. Found by the install test on a real box: run from the install, the daemon
/// pinned the directory and every install fell back to stopping it.
/// </summary>
public sealed class ServerImageTests : IDisposable
{
    private readonly TestTempDir _rootTmp = TestTempDir.Create("server-image");
    private string _root => _rootTmp.Path;
    private string Install => Path.Combine(_root, "install");
    private string Images => Path.Combine(_root, "images");

    public ServerImageTests()
    {
        Write("BeagleTerm.exe", "gui");
        Write("BeagleTerm.SessionServer.dll", "daemon v1");
        Write("System.Management.Automation.dll", "ps");
        Write("Modules/Microsoft.PowerShell.Utility/x.psd1", "module");
        Write("ptyhost/BeagleTerm.PtyHost.dll", "host");
        Write("session-server/linux-x64/payload.bin", new string('x', 1000));
        Write("wwwroot/index.html", "<html>");
        Write("BeagleTerm.SessionServer.pdb", "symbols");
    }

    public void Dispose()
    {
        _rootTmp.Dispose();
    }

    private void Write(string rel, string text)
    {
        var path = Path.Combine(Install, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void Prepare_CopiesTheDaemonsPartOfTheInstall_AndNamesItsSource()
    {
        var image = ServerImage.Prepare(Install, Images);

        Assert.Equal(Images, Path.GetDirectoryName(image));
        Assert.Equal("daemon v1", File.ReadAllText(Path.Combine(image, "BeagleTerm.SessionServer.dll")));
        Assert.True(File.Exists(Path.Combine(image, "Modules", "Microsoft.PowerShell.Utility", "x.psd1")));
        Assert.True(File.Exists(Path.Combine(image, "ptyhost", "BeagleTerm.PtyHost.dll")));
        Assert.False(Directory.Exists(Path.Combine(image, "session-server")), "the remote-host payloads are the GUI's");
        Assert.False(Directory.Exists(Path.Combine(image, "wwwroot")), "the window's web assets are the GUI's");
        Assert.False(File.Exists(Path.Combine(image, "BeagleTerm.SessionServer.pdb")));
        Assert.Equal(Path.GetFullPath(Install), ServerImage.SourceOf(image));
        Assert.Empty(Directory.EnumerateDirectories(Images).Where(d => Path.GetFileName(d).StartsWith('.')));
    }

    [Fact]
    public void Prepare_ReusesTheImageOfTheSameBuild_AndMakesANewOneForANewBuild()
    {
        var first = ServerImage.Prepare(Install, Images);
        Assert.Equal(first, ServerImage.Prepare(Install, Images));

        Write("BeagleTerm.SessionServer.dll", "daemon v2 (a longer file)");
        var second = ServerImage.Prepare(Install, Images);

        Assert.NotEqual(first, second);
        Assert.Equal("daemon v2 (a longer file)", File.ReadAllText(Path.Combine(second, "BeagleTerm.SessionServer.dll")));
        // Nothing runs from the first one, so making the second swept it.
        Assert.False(Directory.Exists(first));
        Assert.Equal([second], Directory.EnumerateDirectories(Images).ToArray());
    }

    [Fact]
    public void Sweep_RemovesAStagingCopyWhoseProcessIsGone_AndKeepsTheCurrentImage()
    {
        var image = ServerImage.Prepare(Install, Images);
        var leftover = Path.Combine(Images, ".staging-2147483646-deadbeef");
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "half.dll"), "x");

        ServerImage.Sweep(Images, keep: Path.GetFileName(image));

        Assert.False(Directory.Exists(leftover));
        Assert.True(Directory.Exists(image));
    }

    [Fact]
    public void Sweep_LeavesAnImageSomethingHasOpen_Whole()
    {
        if (!OperatingSystem.IsWindows()) return; // the rename refusal this relies on is Windows behaviour
        var old = ServerImage.Prepare(Install, Images);
        using (File.Open(Path.Combine(old, "System.Management.Automation.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            ServerImage.Sweep(Images, keep: "someotherbuild");

            Assert.True(Directory.Exists(old));
            // Never a partial delete under a running daemon: every file is still there.
            Assert.True(File.Exists(Path.Combine(old, "BeagleTerm.SessionServer.dll")));
            Assert.True(File.Exists(Path.Combine(old, "Modules", "Microsoft.PowerShell.Utility", "x.psd1")));
        }
        ServerImage.Sweep(Images, keep: "someotherbuild");
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public void SweepFormer_ClearsTheFolderTheCopiesWereIn_AndLeavesWhatIsNotACopy()
    {
        var former = Path.Combine(_root, "former");
        ServerImage.Prepare(Install, former);
        var current = ServerImage.Prepare(Install, Images);

        ServerImage.SweepFormer(former, Images);
        Assert.False(Directory.Exists(former));
        Assert.True(Directory.Exists(current));

        // The PTY host's lock and log share their folder with its copies.
        ServerImage.Prepare(Install, former);
        File.WriteAllText(Path.Combine(former, "host.lock"), "");
        ServerImage.SweepFormer(former, Images);
        Assert.Equal([Path.Combine(former, "host.lock")], Directory.EnumerateFileSystemEntries(former).ToArray());
    }

    [Fact]
    public void SweepFormer_WhereNothingMoved_RemovesNothing()
    {
        var image = ServerImage.Prepare(Install, Images);
        ServerImage.SweepFormer(Images, Images + Path.DirectorySeparatorChar + ".");
        Assert.True(Directory.Exists(image));
    }

    [Fact]
    public void DaemonPathFor_ABuildOutputThatIsNotAnInstall_RunsInPlace()
    {
        File.Delete(Path.Combine(Install, "BeagleTerm.exe"));
        Assert.False(ServerImage.IsInstall(Install));
        Assert.Equal(Path.Combine(Install, "BeagleTerm.SessionServer.dll"), ServerImage.DaemonPathFor(Install));
    }

    /// <summary>
    /// A package with the runtime inside: <c>dotnet exec</c> refuses its dll, and the machine may have no dotnet. The image
    /// has the runtime too, so the daemon starts from there as its own program.
    /// </summary>
    [Fact]
    public void ProgramIn_WithTheRuntimeBesideIt_IsTheServersOwnProgram_AlsoInTheImage()
    {
        Write("BeagleTerm.SessionServer.exe", "apphost");
        Assert.Equal(Path.Combine(Install, "BeagleTerm.SessionServer.dll"), ServerImage.ProgramIn(Install));

        Write("coreclr.dll", "runtime");
        Assert.Equal(Path.Combine(Install, "BeagleTerm.SessionServer.exe"), ServerImage.ProgramIn(Install));

        var image = ServerImage.Prepare(Install, Images);
        Assert.Equal(Path.Combine(image, "BeagleTerm.SessionServer.exe"), ServerImage.ProgramIn(image));
    }

    [Fact]
    public void SourceOf_ADirectoryThatIsNotAnImage_IsNull()
    {
        Assert.Null(ServerImage.SourceOf(Install));
    }
}
