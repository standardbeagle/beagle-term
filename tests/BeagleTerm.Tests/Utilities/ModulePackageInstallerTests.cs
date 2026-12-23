using System.IO.Compression;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.ModuleInstall;

public sealed class ModulePackageInstallerTests : IDisposable
{
    private readonly TestTempDir _rootTmp = TestTempDir.Create("modpkg");
    private string _root => _rootTmp.Path;

    public ModulePackageInstallerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _rootTmp.Dispose();
    }

    private static MemoryStream Zip(params (string name, string body)[] entries)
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
        return new MemoryStream(ms.ToArray());
    }

    [Fact]
    public void ReadDependencies_ReadsFlatAndGroupedEntries_FromTheRootNuspec()
    {
        var package = Zip(
            ("Mod.nuspec", """
                <?xml version="1.0"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2011/08/nuspec.xsd">
                  <metadata>
                    <id>Mod</id>
                    <dependencies>
                      <dependency id="Flat.Dep" version="1.2.0" />
                      <group targetFramework="net8.0">
                        <dependency id="Pinned.Dep" version="[2.0.1]" />
                        <dependency id="Flat.Dep" version="9.9" />
                      </group>
                    </dependencies>
                  </metadata>
                </package>
                """),
            ("content/Other.nuspec", """<package><dependency id="Not.Ours" /></package>"""),
            ("Mod.psd1", "@{}"));

        var dependencies = ModulePackageInstaller.ReadDependencies(package);

        Assert.Equal(["Flat.Dep", "Pinned.Dep"], dependencies.Select(d => d.Name));
        Assert.Null(dependencies[0].Range.Exact);
        Assert.Equal("2.0.1", dependencies[1].Range.Exact);
    }

    [Fact]
    public void ReadDependencies_NoNuspec_IsNoDependencies()
        => Assert.Empty(ModulePackageInstaller.ReadDependencies(Zip(("Mod.psd1", "@{}"))));

    [Theory]
    [InlineData("""<package><dependency id="../evil" /></package>""")]
    [InlineData("""<!DOCTYPE x [<!ENTITY e "v">]><package><dependency id="&e;" /></package>""")]
    [InlineData("<package>")]
    public void ReadDependencies_HostileManifest_IsRejected(string nuspec)
        => Assert.Throws<InvalidDataException>(
            () => ModulePackageInstaller.ReadDependencies(Zip(("Mod.nuspec", nuspec))));

    [Theory]
    [InlineData(null, "0.0.1", true)]
    [InlineData("1.2.0", "1.2", true)]            // a bare version is a minimum; 1.2 == 1.2.0
    [InlineData("1.2.0", "1.1.9", false)]
    [InlineData("1.2.0", "3.0.0-preview1", true)]
    [InlineData("[2.0.1]", "2.0.1", true)]
    [InlineData("[2.0.1]", "2.0.2", false)]
    [InlineData("[1.0,2.0)", "1.9.9", true)]
    [InlineData("[1.0,2.0)", "2.0", false)]
    [InlineData("(1.0,]", "1.0", false)]
    [InlineData("(,2.0]", "2.0.0", true)]
    [InlineData("not-a-range", "0.1", true)]      // unreadable: any version
    [InlineData("1.0", "not-a-version", false)]
    public void VersionRange_DecidesWhetherAnInstalledVersionWillDo(string? range, string installed, bool expected)
        => Assert.Equal(expected, ModuleVersionRange.Parse(range).IsSatisfiedBy(installed));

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

    [Fact]
    public void APackageOverTheInstallLimits_IsRefusedInPlainWords_BeforeAnythingIsExtracted()
    {
        var staging = Path.Combine(_root, "limits");
        Directory.CreateDirectory(staging);
        var many = Zip([.. Enumerable.Range(0, ModulePackageInstaller.MaxEntries + 1).Select(i => ($"f{i}", ""))]);

        // Also where the window reads the dependencies, which is before the package is sent to a host.
        Assert.Contains("20,000 files", Assert.Throws<InvalidDataException>(() => ModulePackageInstaller.ReadDependencies(many)).Message);
        Assert.Contains("20,000 files", Assert.Throws<InvalidDataException>(() => ModulePackageInstaller.ExtractContained(many, staging)).Message);
        Assert.Contains("unpacks to more than", Assert.Throws<InvalidDataException>(() =>
            ModulePackageInstaller.ExtractContained(Zip(("a", "12"), ("b", "34")), staging, maxExtractedBytes: 3)).Message);
        Assert.Empty(Directory.GetFileSystemEntries(staging));
    }

    [Fact]
    public void AListOfContentsTooLargeToHold_IsNotReadWhole()
    {
        // 600 names of 60,000 characters: few entries, but more than is read of any list.
        var package = Zip([.. Enumerable.Range(0, 600).Select(i => ($"{i}".PadRight(60_000, 'n'), ""))]);
        Assert.Throws<InvalidDataException>(() => ModulePackageInstaller.ReadDependencies(package));
    }
}
