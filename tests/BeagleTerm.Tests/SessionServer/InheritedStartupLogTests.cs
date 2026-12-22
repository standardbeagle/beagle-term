using BeagleTerm.SessionServer.LiveUpgrade;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A live upgrade's successor inherits the donor's standard output. From a donor whose start kept its log in shared
/// <c>/tmp</c>, that is a file every local user can read, and the successor writes to it for as long as it runs.
/// </summary>
public sealed class InheritedStartupLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bt-isl-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    [SkippableTheory]
    [InlineData("beagle-term-daemon-1000-dev.log", true)]
    [InlineData("beagle-term-daemon-1000-dev.log.1", true)]
    [InlineData("the-users-own.log", false)] // someone started the daemon by hand with their own redirect
    public void AnOlderBuildsSharedLog_IsNarrowedToItsOwner_AndNothingElseIs(string name, bool narrowed)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "read through /proc/self/fd");
        const UnixFileMode Shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "");
        File.SetUnixFileMode(path, Shared);
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        InheritedStartupLog.Narrow((int)handle.DangerousGetHandle());

        Assert.Equal(narrowed ? UnixFileMode.UserRead | UnixFileMode.UserWrite : Shared, File.GetUnixFileMode(path));
    }
}
