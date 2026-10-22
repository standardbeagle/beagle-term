using System.Security.AccessControl;
using System.Security.Principal;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.OwnerOnlyFiles;

/// <summary>
/// The daemon's key and discovery files must be private from creation, on every platform.
/// Windows used to skip the narrowing entirely and inherit the ACL of %TEMP%.
/// </summary>
public class OwnerOnlyFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("beagle-owner-only-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void WriteAllText_WritesTheContent()
    {
        var path = Path.Combine(_dir, "key");
        OwnerOnlyFile.WriteAllText(path, "secret");
        Assert.Equal("secret", File.ReadAllText(path));
    }

    [Fact]
    public void WriteAllText_ReplacesAnExistingFile()
    {
        var path = Path.Combine(_dir, "key");
        File.WriteAllText(path, "old-and-longer-content");
        OwnerOnlyFile.WriteAllText(path, "new");
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void WriteAllText_OnWindows_GrantsOnlyTheCurrentUser()
    {
        if (!OperatingSystem.IsWindows()) return; // covered by the Unix test below on that platform

        var path = Path.Combine(_dir, "key");
        OwnerOnlyFile.WriteAllText(path, "secret");

        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected, "inherited entries from the parent must be dropped");

        var me = WindowsIdentity.GetCurrent().User!;
        var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToList();
        Assert.NotEmpty(rules);
        Assert.All(rules, r => Assert.Equal(me, r.IdentityReference));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void WriteAllText_OnUnix_IsOwnerReadWriteOnly()
    {
        if (OperatingSystem.IsWindows()) return;

        var path = Path.Combine(_dir, "key");
        File.WriteAllText(path, "old");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        OwnerOnlyFile.WriteAllText(path, "secret");

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }
}
