using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The rewritten SSH config copies live under a per-user root that must be this user's own. It
/// was one shared <c>/tmp/beagle-term-ssh-config</c>, made 0700 only when absent: a root someone
/// else made first (or a symlink by that name) was adopted as it stood.
/// </summary>
public sealed class SshConfigPrivateDirTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("sshcfg-private-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [SkippableFact]
    public void AnExistingWorldWritableRoot_IsNarrowedTo0700()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix modes");
        var dir = SshConfigPreprocessor.CreatePrivateOutputDir(_temp);
        var root = Path.GetDirectoryName(dir)!;
        File.SetUnixFileMode(root, (UnixFileMode)0b111_111_111);

        var again = SshConfigPreprocessor.CreatePrivateOutputDir(_temp);

        Assert.Equal(dir, again);
        Assert.Equal(PrivateDirectory.OwnerOnly, File.GetUnixFileMode(root));
        Assert.Equal(PrivateDirectory.OwnerOnly, File.GetUnixFileMode(dir));
    }

    [SkippableFact]
    public void ARootThatIsASymlink_IsNeverFollowed()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix symlinks");
        var probe = SshConfigPreprocessor.CreatePrivateOutputDir(_temp);
        var root = Path.GetDirectoryName(probe)!;
        Directory.Delete(root, recursive: true);
        var elsewhere = Path.Combine(_temp, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.SetUnixFileMode(elsewhere, (UnixFileMode)0b111_111_111);
        File.CreateSymbolicLink(root, elsewhere);

        var dir = SshConfigPreprocessor.CreatePrivateOutputDir(_temp);
        try
        {
            Assert.False(dir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal), dir);
            Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
            Assert.Equal((UnixFileMode)0b111_111_111, File.GetUnixFileMode(elsewhere));
            Assert.Equal(PrivateDirectory.OwnerOnly, File.GetUnixFileMode(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
