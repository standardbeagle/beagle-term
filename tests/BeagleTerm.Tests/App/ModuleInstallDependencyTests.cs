using System.IO.Compression;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Installing a gallery module installs what it depends on. The panel used to extract the one
/// package it was asked for and report success, so any module with a RequiredModules entry was
/// "installed" and failed its first Import-Module.
/// </summary>
public class ModuleInstallDependencyTests
{
    private static byte[] Package(string id, params (string Id, string? Version)[] dependencies)
    {
        var deps = string.Concat(dependencies.Select(d =>
            d.Version is null ? $"<dependency id=\"{d.Id}\" />" : $"<dependency id=\"{d.Id}\" version=\"{d.Version}\" />"));
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var w = new StreamWriter(zip.CreateEntry($"{id}.nuspec").Open());
            w.Write($"<package><metadata><id>{id}</id><dependencies>{deps}</dependencies></metadata></package>");
        }
        return ms.ToArray();
    }

    /// <summary>A gallery of latest versions, and a host that records what was installed on it.</summary>
    private sealed class Fixture(Dictionary<string, (string Latest, byte[] Package)> gallery)
    {
        public List<string> Installed { get; } = [];
        public List<string> Requested { get; } = [];
        public string? FailInstallOf { get; init; }

        /// <summary>Versions the gallery also holds, newest-allowed-by-range wins over Latest.</summary>
        public Dictionary<string, string[]> Older { get; init; } = [];
        public string? StallDownloadOf { get; init; }

        public Task<(string, Stream)> Download(string name, string? version, ModuleVersionRange range)
        {
            if (name == StallDownloadOf) throw new TimeoutException("stalled");
            Requested.Add(version is null ? name : $"{name} {version}");
            var entry = gallery[name];
            var resolved = version ?? entry.Latest;
            if (version is null && !range.IsSatisfiedBy(resolved) && Older.TryGetValue(name, out var older))
                resolved = older.FirstOrDefault(range.IsSatisfiedBy) ?? resolved;
            return Task.FromResult<(string, Stream)>((resolved, new MemoryStream(entry.Package)));
        }

        public Task<string?> Install(string name, string version, Stream package)
        {
            if (name == FailInstallOf) return Task.FromResult<string?>("disk full");
            Installed.Add($"{name} {version}");
            return Task.FromResult<string?>(null);
        }
    }

    [Fact]
    public async Task DependenciesAreInstalledFirst_DepthFirst_EachOnce()
    {
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("Lib", "1.0"), ("Shared", null))),
            ["Lib"] = ("1.4.0", Package("Lib", ("Shared", null))),
            ["Shared"] = ("2.0.0", Package("Shared")),
        });

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install);

        Assert.Null(outcome.Error);
        Assert.Equal("3.0.0", outcome.Version);
        Assert.Equal(["Shared 2.0.0", "Lib 1.4.0", "App 3.0.0"], fixture.Installed);
        Assert.Equal(["Shared 2.0.0", "Lib 1.4.0"], outcome.Dependencies);
    }

    [Fact]
    public async Task ADependencyTheHostAlreadySatisfies_IsNotInstalledAgain()
    {
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("Lib", "1.0"), ("Old", "2.0"))),
            ["Old"] = ("2.5.0", Package("Old")),
        });
        var installed = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["lib"] = ["0.9.0", "1.2.0"],   // one version is new enough
            ["Old"] = ["1.0.0"],            // too old: installed beside it
        };

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, installed, fixture.Download, fixture.Install);

        Assert.Null(outcome.Error);
        Assert.Equal(["Old 2.5.0", "App 3.0.0"], fixture.Installed);
    }

    [Fact]
    public async Task AnExactlyPinnedDependency_IsRequestedAtThatVersion()
    {
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("Lib", "[1.1.0]"))),
            ["Lib"] = ("1.4.0", Package("Lib")),
        });

        await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install);

        Assert.Contains("Lib 1.1.0", fixture.Requested);
        Assert.Equal(["Lib 1.1.0", "App 3.0.0"], fixture.Installed);
    }

    [Fact]
    public async Task ADependencyCycle_Terminates()
    {
        var fixture = new Fixture(new()
        {
            ["A"] = ("1.0.0", Package("A", ("B", null))),
            ["B"] = ("1.0.0", Package("B", ("A", null))),
        });

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "A", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Null(outcome.Error);
        Assert.Equal(["B 1.0.0", "A 1.0.0"], fixture.Installed);
    }

    [Fact]
    public async Task AFailedDependency_StopsTheInstall_AndIsNamed()
    {
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("Lib", null))),
            ["Lib"] = ("1.4.0", Package("Lib", ("Deep", null))),
            ["Deep"] = ("1.0.0", Package("Deep")),
        }) { FailInstallOf = "Deep" };

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install);

        Assert.Equal("Dependency 'Deep' could not be installed: disk full", outcome.Error);
        Assert.Null(outcome.Version);
        Assert.Empty(fixture.Installed);
    }

    [Fact]
    public async Task ALatestVersionOutsideTheRequiredRange_IsRefusedRatherThanInstalled()
    {
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("Lib", "[1.0,2.0)"))),
            ["Lib"] = ("2.3.0", Package("Lib")),
        });

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install);

        Assert.Contains("'Lib'", outcome.Error);
        Assert.Empty(fixture.Installed);
    }

    [Fact]
    public async Task TwoDependenciesNeedingDifferentVersionsOfOneModule_GetBoth()
    {
        // "Seen already" used to settle the second edge: the install succeeded with Shared 1.0.0
        // alone, and Newer failed its first Import-Module.
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("Older", null), ("Newer", null))),
            ["Older"] = ("1.0.0", Package("Older", ("Shared", "[1.0.0]"))),
            ["Newer"] = ("1.0.0", Package("Newer", ("Shared", "[2.0.0]"))),
            ["Shared"] = ("2.0.0", Package("Shared")),
        });

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install);

        Assert.Null(outcome.Error);
        Assert.Equal(["Shared 1.0.0", "Older 1.0.0", "Shared 2.0.0", "Newer 1.0.0", "App 3.0.0"], fixture.Installed);
    }

    [Fact]
    public async Task ASharedDependencyBothEdgesAccept_IsInstalledOnce()
    {
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("One", null), ("Two", null))),
            ["One"] = ("1.0.0", Package("One", ("Shared", "1.0"))),
            ["Two"] = ("1.0.0", Package("Two", ("Shared", "[1.0,3.0)"))),
            ["Shared"] = ("2.0.0", Package("Shared")),
        });

        await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install);

        Assert.Single(fixture.Installed, i => i.StartsWith("Shared "));
    }

    [Fact]
    public async Task ACycleWhoseBackEdgeTheChosenVersionDoesNotSatisfy_IsAConflict_NotASuccess()
    {
        var fixture = new Fixture(new()
        {
            ["A"] = ("1.0.0", Package("A", ("B", null))),
            ["B"] = ("1.0.0", Package("B", ("A", "[2.0.0]"))),
        });

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "A", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Contains("'B' requires 'A' [2.0.0]", outcome.Error);
        Assert.Empty(fixture.Installed);
    }

    [Fact]
    public async Task ARangeTheLatestIsOutside_TakesTheNewestVersionInsideIt()
    {
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("Lib", "[1.0,2.0)"))),
            ["Lib"] = ("2.3.0", Package("Lib")),
        }) { Older = { ["Lib"] = ["1.9.0", "1.2.0"] } };

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install);

        Assert.Null(outcome.Error);
        Assert.Equal(["Lib 1.9.0", "App 3.0.0"], fixture.Installed);
    }

    [Fact]
    public async Task AStalledDownload_FailsTheInstall_NamingTheModule()
    {
        var fixture = new Fixture(new()
        {
            ["App"] = ("3.0.0", Package("App", ("Lib", null))),
            ["Lib"] = ("1.0.0", Package("Lib")),
        }) { StallDownloadOf = "Lib" };

        var outcome = await ModuleMessageHandler.InstallWithDependenciesAsync(
            "App", null, new(StringComparer.OrdinalIgnoreCase), fixture.Download, fixture.Install);

        Assert.Contains("download of 'Lib'", outcome.Error);
        Assert.Empty(fixture.Installed);
    }

    [Fact]
    public void GalleryVersions_SkipUnlistedAndPrerelease_AndTheNewestInRangeIsChosen()
    {
        static string Entry(string version, string published = "2024-01-01T00:00:00", bool prerelease = false) =>
            $"<entry><content type=\"application/zip\" src=\"https://www.powershellgallery.com/api/v2/package/Lib/{version}\" />" +
            $"<m:properties><d:Version>{version}</d:Version><d:IsPrerelease>{(prerelease ? "true" : "false")}</d:IsPrerelease>" +
            $"<d:Published>{published}</d:Published></m:properties></entry>";
        var feed = System.Xml.Linq.XDocument.Parse(
            "<feed xmlns=\"http://www.w3.org/2005/Atom\" xmlns:d=\"http://schemas.microsoft.com/ado/2007/08/dataservices\" " +
            "xmlns:m=\"http://schemas.microsoft.com/ado/2007/08/dataservices/metadata\">" +
            Entry("1.2.0") + Entry("1.10.0") + Entry("1.11.0", published: "1900-01-01T00:00:00") +
            Entry("1.12.0-beta", prerelease: true) + Entry("2.3.0") +
            "<link rel=\"next\" href=\"https://www.powershellgallery.com/api/v2/FindPackagesById()?id='Lib'&amp;$skip=100\" />" +
            "</feed>");

        var versions = ModuleMessageHandler.ReadGalleryVersions(feed).ToList();

        Assert.Equal(["1.2.0", "1.10.0", "2.3.0"], versions.Select(v => v.Version));
        Assert.Equal("1.10.0", ModuleMessageHandler.SelectVersion(versions, ModuleVersionRange.Parse("[1.0,2.0)"))?.Version);
        Assert.Null(ModuleMessageHandler.SelectVersion(versions, ModuleVersionRange.Parse("[3.0]")));
        Assert.EndsWith("$skip=100", ModuleMessageHandler.NextGalleryPage(feed));
    }

    [Fact]
    public void ANextPageOnAnotherHost_IsNotFollowed()
    {
        var feed = System.Xml.Linq.XDocument.Parse(
            "<feed xmlns=\"http://www.w3.org/2005/Atom\"><link rel=\"next\" href=\"https://example.com/more\" /></feed>");

        Assert.Null(ModuleMessageHandler.NextGalleryPage(feed));
    }

    [Fact]
    public void InstalledVersions_AreReadFromTheDaemonReply()
    {
        using var doc = JsonDocument.Parse(
            """{"names":["Pester"],"modules":[{"name":"Pester","version":"5.7.1"},{"name":"pester","version":"4.10.1"},{"name":"Az","version":"1.0"}]}""");
        var installed = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        ModuleMessageHandler.AddInstalledVersions(doc.RootElement, installed);

        Assert.Equal(["5.7.1", "4.10.1"], installed["Pester"]);
        Assert.Equal(["1.0"], installed["az"]);
    }
}
