using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.PrivateDirectories;

/// <summary>
/// Every directory that holds a socket, pid file, key, secret or ticket goes through
/// <see cref="PrivateDirectory.Ensure"/>. They used to be made 0700 only when absent, so a
/// directory left by an earlier run, made by another user, or planted as a symlink in a shared
/// place (<c>/tmp/beagle-term-&lt;user&gt;</c> is the socket fallback) was adopted as it stood.
/// </summary>
public sealed class PrivateDirectoryEnsureTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("private-ensure-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [SkippableFact]
    public void AnExistingOpenDirectory_IsNarrowedTo0700()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix modes");
        var dir = Path.Combine(_temp, "open");
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, (UnixFileMode)0b111_111_111);

        PrivateDirectory.Ensure(dir);

        Assert.Equal(PrivateDirectory.OwnerOnly, File.GetUnixFileMode(dir));
    }

    [SkippableFact]
    public void ASymlink_IsRefusedAndItsTargetUntouched()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix symlinks");
        var target = Path.Combine(_temp, "target");
        Directory.CreateDirectory(target);
        File.SetUnixFileMode(target, (UnixFileMode)0b111_111_111);
        var link = Path.Combine(_temp, "link");
        File.CreateSymbolicLink(link, target);

        var ex = Assert.Throws<UnauthorizedAccessException>(() => PrivateDirectory.Ensure(link));

        Assert.Contains(link, ex.Message);
        Assert.Equal((UnixFileMode)0b111_111_111, File.GetUnixFileMode(target));
    }

    [Fact]
    public void AMissingDirectory_IsCreated()
    {
        var dir = Path.Combine(_temp, "a", "b");

        PrivateDirectory.Ensure(dir);

        Assert.True(Directory.Exists(dir));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(PrivateDirectory.OwnerOnly, File.GetUnixFileMode(dir));
    }

    [SkippableFact]
    public async Task AControlSocketWhoseDirectoryIsASymlink_DoesNotListen()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix symlinks");
        var target = Path.Combine(_temp, "planted");
        Directory.CreateDirectory(target);
        var link = Path.Combine(_temp, "ctl");
        File.CreateSymbolicLink(link, target);

        await using var socket = new ControlSocket(Path.Combine(link, "control.sock"), paths: BeagleTerm.Tests.Helpers.PrivatePaths.Scratch());
        await socket.StartAsync();

        Assert.False(socket.IsListening);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    /// <summary>
    /// A runtime root the user configured is theirs: the default instance binds directly in it, so
    /// it is checked and never changed — a link they made is followed, a 0755 directory other tools
    /// share keeps its mode. It used to be chmodded to 0700, and a symlinked one stopped the daemon.
    /// </summary>
    [SkippableFact]
    public void AUserChosenDirectory_IsLeftAsItIs_AndItsLinkFollowed()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix modes");
        var target = Path.Combine(_temp, "shm-me");
        Directory.CreateDirectory(target);
        File.SetUnixFileMode(target, (UnixFileMode)0b111_101_101);
        var link = Path.Combine(_temp, "run");
        File.CreateSymbolicLink(link, target);

        PrivateDirectory.EnsureUserChosen(link);

        Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(target));
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
    }

    [SkippableFact]
    public void AUserChosenDirectory_OthersCanWriteIn_IsRefused_AndNotChanged()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix modes");
        var dir = Path.Combine(_temp, "shared");
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, (UnixFileMode)0b111_111_111);

        var ex = Assert.Throws<UnauthorizedAccessException>(() => PrivateDirectory.EnsureUserChosen(dir));

        Assert.Contains("chmod go-w", ex.Message);
        Assert.Equal((UnixFileMode)0b111_111_111, File.GetUnixFileMode(dir));
    }

    [SkippableFact]
    public void AUserChosenDirectory_ThatIsMissing_IsCreatedOwnerOnly()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix modes");
        var dir = Path.Combine(_temp, "fresh");

        PrivateDirectory.EnsureUserChosen(dir);

        Assert.Equal(PrivateDirectory.OwnerOnly, File.GetUnixFileMode(dir));
    }
}
