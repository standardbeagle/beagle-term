using System.Text.RegularExpressions;
using System.Xml.Linq;
using BeagleTerm.Tests.Hygiene;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The web host is an add-on: <c>src/BeagleTerm.Web</c> (beagle-web) alone references ASP.NET Core. A
/// framework-dependent app needs every framework it references to LAUNCH, so a reference in the desktop app,
/// or anything it references, would stop BeagleTerm opening on a machine with only the .NET runtime —
/// a terminal that will not start for want of a web server.
/// </summary>
public class WebAddonBoundaryTests
{
    private static readonly string[] DesktopProjects =
    [
        "src/BeagleTerm/BeagleTerm.csproj",
        "src/BeagleTerm.Core/BeagleTerm.Core.csproj",
        "src/BeagleTerm.Services/BeagleTerm.Services.csproj",
        "src/BeagleTerm.Capabilities/BeagleTerm.Capabilities.csproj",
        "src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj",
        "third_party/XTerm.NET/XTerm.NET.csproj",
    ];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static IEnumerable<XElement> Refs(string csproj) =>
        XDocument.Load(csproj).Descendants().Where(e => e.Name.LocalName is "FrameworkReference" or "PackageReference" or "ProjectReference");

    [Fact]
    public void TheDesktopApp_AndWhatItReferences_NeverReferenceAspNetCore_OrTheWebAddon()
    {
        var root = RepoRoot();
        var offenders = new List<string>();
        foreach (var project in DesktopProjects)
            foreach (var r in Refs(Path.Combine(root, project)))
            {
                var include = (string?)r.Attribute("Include") ?? (string?)r.Attribute("Update") ?? "";
                if (include.Contains("AspNetCore", StringComparison.OrdinalIgnoreCase)
                    || include.Contains("BeagleTerm.Web", StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{project}: <{r.Name.LocalName} Include=\"{include}\">");
            }
        Assert.True(offenders.Count == 0,
            "ASP.NET Core belongs to the web host add-on (src/BeagleTerm.Web) only; the desktop app must launch without it:\n  "
            + string.Join("\n  ", offenders));
    }

    [Fact]
    public void TheWebAddon_IsWhereAspNetCoreLives()
    {
        var web = Path.Combine(RepoRoot(), "src/BeagleTerm.Web/BeagleTerm.Web.csproj");
        Assert.Contains(Refs(web), r => r.Name.LocalName == "FrameworkReference"
            && (string?)r.Attribute("Include") == "Microsoft.AspNetCore.App");
        var doc = XDocument.Load(web);
        Assert.Equal("beagle-web", doc.Descendants().Single(e => e.Name.LocalName == "AssemblyName").Value);
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName == "SelfContained" && e.Value == "true");
    }

    [Fact]
    public void NoDesktopSource_UsesAspNetCore()
    {
        var root = RepoRoot();
        var offenders = new List<string>();
        foreach (var dir in new[] { "src/BeagleTerm", "src/BeagleTerm.Core", "src/BeagleTerm.Services", "src/BeagleTerm.SessionServer" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
                if (Regex.IsMatch(SourceStrippers.CSharp(File.ReadAllText(file)).Skeleton, @"\bMicrosoft\.AspNetCore\b"))
                    offenders.Add(Path.GetRelativePath(root, file));
            }
        Assert.True(offenders.Count == 0, "ASP.NET Core in desktop source:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void TheBuiltApp_AsksForNoFrameworkButNetCore()
    {
        // The test output carries the referenced app's runtimeconfig; it is what the host reads at launch.
        var config = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.runtimeconfig.json");
        if (!File.Exists(config)) return;
        Assert.DoesNotContain("Microsoft.AspNetCore", File.ReadAllText(config));
    }
}
