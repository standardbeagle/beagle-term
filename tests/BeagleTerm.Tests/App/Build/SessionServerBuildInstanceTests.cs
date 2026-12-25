using System.Xml.Linq;
using Xunit;

namespace BeagleTerm.Tests.App.Build;

/// <summary>
/// The GUI project builds the SessionServer from inside its own build (<c>BuildLocalSessionServer</c>,
/// and again for <c>--hash-dir</c> in <c>PublishSessionServer</c>) with the MSBuild task. MSBuild keys a
/// project instance on (path, global properties), so that call must hand the SessionServer exactly the
/// global properties a ProjectReference to it gets — the ones it inherits — or one build schedules two
/// instances of the SessionServer, and of Core / Services / Capabilities / XTerm.NET under it, on two
/// nodes at once, writing the same bin/obj. On Windows the loser fails: MSB4018, "BeagleTerm.SessionServer.deps.json
/// ... being used by another process" (CI, 2026-12-06). It passed
/// <c>Configuration=;RuntimeIdentifier=;SkipSessionServer=;SkipFrontend=</c> then; an empty
/// <c>RuntimeIdentifier=</c> is a global property too, distinct from an absent one.
/// </summary>
public class SessionServerBuildInstanceTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static List<XElement> NestedSessionServerBuilds()
    {
        var csproj = Path.Combine(RepoRoot(), "src", "BeagleTerm", "BeagleTerm.csproj");
        return XDocument.Load(csproj).Descendants()
            .Where(e => e.Name.LocalName == "MSBuild"
                        && ((string?)e.Attribute("Projects") ?? "").Contains("_SSProj", StringComparison.Ordinal))
            .ToList();
    }

    [Fact]
    public void The_GUI_project_builds_the_session_server_in_process()
    {
        // Guards the guard: if the calls are renamed away, the test below would pass vacuously.
        Assert.True(NestedSessionServerBuilds().Count >= 2,
            "expected BuildLocalSessionServer and PublishSessionServer to build $(_SSProj) with the MSBuild task");
    }

    [Fact]
    public void A_nested_session_server_build_adds_no_global_properties()
    {
        foreach (var call in NestedSessionServerBuilds())
        {
            var added = call.Attributes()
                .Where(a => a.Name.LocalName is "Properties" or "AdditionalProperties")
                .Select(a => $"{a.Name.LocalName}=\"{a.Value}\"")
                .ToList();
            Assert.True(added.Count == 0,
                $"<MSBuild Projects=\"$(_SSProj)\"> sets {string.Join(", ", added)}: that makes it a second SessionServer " +
                "instance beside the one a ProjectReference builds, and the two race on the same bin/obj. " +
                "Inherit the parent's properties; drop one with RemoveProperties if you must.");
        }
    }

    /// <summary>One name in three files: a slip in any of them, and a development build is offered public releases again.</summary>
    [Fact]
    public void ADevelopmentPush_StampsTheChannelTheWindowReads()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "BeagleTerm", "BeagleTerm.csproj"));
        Assert.Contains($"<AssemblyMetadata Include=\"{BeagleTerm.Utilities.BuildInfo.ChannelMetadataKey}\" Value=\"$(BEAGLE_BUILD_CHANNEL)\" />", csproj);
        Assert.Contains("export BEAGLE_BUILD_CHANNEL=development", File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "push-windows.sh")));
    }
}
