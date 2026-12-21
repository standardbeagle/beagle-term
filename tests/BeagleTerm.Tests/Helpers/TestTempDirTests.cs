using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>The one way a .NET test gets disk (test-hygiene R9): its own random, private directory, gone on dispose.</summary>
public sealed class TestTempDirTests
{
    [Fact]
    public void EachDirectoryIsNew_PrivateToTheUser_AndUnderTheRunRoot()
    {
        using var a = TestTempDir.Create("same");
        using var b = TestTempDir.Create("same");

        Assert.NotEqual(a.Path, b.Path);
        Assert.True(Directory.Exists(a.Path));
        Assert.StartsWith(Path.GetFullPath(TestTemp.Root), Path.GetFullPath(a.Path), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(a.Path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(a.Path));
    }

    [Fact]
    public void Dispose_RemovesEverythingInside_AndIsSafeTwice()
    {
        var dir = TestTempDir.Create("dispose");
        File.WriteAllText(dir.File("a.txt"), "a");
        File.WriteAllText(Path.Combine(dir.Directory("sub", "deeper"), "b.txt"), "b");

        dir.Dispose();
        dir.Dispose();

        Assert.False(Directory.Exists(dir.Path));
    }

    [Fact]
    public void ANameLeavesRoomForASocketUnderIt()
    {
        using var dir = TestTempDir.Create("a-prefix-much-longer-than-sixteen-characters");
        // The name is the prefix (capped at 16) plus 13 characters, so a socket's room is decided by the run root.
        Assert.True(Path.GetFileName(dir.Path).Length <= 16 + 13, Path.GetFileName(dir.Path));
    }

    [Fact]
    public void AShortSocketDirectory_IsEmpty_Private_AndGoneWithItsOwnerFileOnDispose()
    {
        var dir = ShortSocketDir.Create("t");
        var owned = Path.GetDirectoryName(dir.Path)!;

        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir.Path));
            Assert.True(File.Exists(Path.Combine(owned, "owner.json")), "the sweep needs the owner beside the directory");
        }

        dir.Dispose();
        Assert.False(Directory.Exists(dir.Path));
        if (!OperatingSystem.IsWindows()) Assert.False(Directory.Exists(owned));
    }
}
