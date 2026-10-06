using System.IO.Compression;
using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.ModuleInstall;

public sealed class ModulePackageInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"beagle-modpkg-{Guid.NewGuid():N}");

    public ModulePackageInstallerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static byte[] Zip(params (string name, string body)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, body) in entries)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(body);
            }
        }
        return ms.ToArray();
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/etc/evil.txt")]
    [InlineData(@"C:\evil.txt")]
    public void TraversalOrRootedEntry_IsRejected_AndNothingEscapes(string entryName)
    {
        var staging = Path.Combine(_root, "stage");
        Directory.CreateDirectory(staging);

        Assert.Throws<InvalidDataException>(() =>
            ModulePackageInstaller.ExtractContained(Zip(("ok.psm1", "x"), (entryName, "pwn")), staging));

        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
    }

    [Fact]
    public void NormalPackage_ExtractsAndSkipsNuGetMetadata()
    {
        var modules = Path.Combine(_root, "Modules");
        var pkg = Zip(("Mod.psd1", "d"), ("sub/Mod.psm1", "m"), ("Mod.nuspec", "n"), ("package/x", "p"));

        ModulePackageInstaller.InstallStaged(pkg, modules, "Mod", "1.0.0");

        var dir = Path.Combine(modules, "Mod", "1.0.0");
        Assert.True(File.Exists(Path.Combine(dir, "Mod.psd1")));
        Assert.True(File.Exists(Path.Combine(dir, "sub", "Mod.psm1")));
        Assert.False(File.Exists(Path.Combine(dir, "Mod.nuspec")));
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(modules, "Mod")));
    }

    [Fact]
    public void FailedInstall_KeepsPreviousVersionAndLeavesNoStaging()
    {
        var modules = Path.Combine(_root, "Modules");
        ModulePackageInstaller.InstallStaged(Zip(("Mod.psd1", "good")), modules, "Mod", "1.0.0");

        Assert.Throws<InvalidDataException>(() =>
            ModulePackageInstaller.InstallStaged(Zip(("Mod.psd1", "bad"), ("../x", "p")), modules, "Mod", "1.0.0"));

        Assert.Equal("good", File.ReadAllText(Path.Combine(modules, "Mod", "1.0.0", "Mod.psd1")));
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(modules, "Mod")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("")]
    [InlineData("1.0..0")]
    public void ComponentValidation_RejectsPathyValues(string value)
    {
        Assert.Throws<InvalidDataException>(() => ModulePackageInstaller.ValidateComponent(value, "name"));
    }

    [Theory]
    [InlineData("PSReadLine")]
    [InlineData("1.2.3-beta1")]
    public void ComponentValidation_AcceptsGalleryNames(string value) =>
        ModulePackageInstaller.ValidateComponent(value, "name");

    [Fact]
    public void ExtractedSizeBound_IsEnforced()
    {
        var staging = Path.Combine(_root, "stage");
        Directory.CreateDirectory(staging);

        Assert.Throws<InvalidDataException>(() =>
            ModulePackageInstaller.ExtractContained(Zip(("a.txt", new string('x', 5000))), staging, maxExtractedBytes: 1000));
    }

    [Fact]
    public void EntryCountBound_IsEnforced()
    {
        var staging = Path.Combine(_root, "stage");
        Directory.CreateDirectory(staging);

        Assert.Throws<InvalidDataException>(() =>
            ModulePackageInstaller.ExtractContained(Zip(("a", "1"), ("b", "2"), ("c", "3")), staging, maxEntries: 2));
    }
}
