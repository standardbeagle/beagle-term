using System.Text.Json;
using Xunit;

namespace BeagleTerm.Tests.Deployment;

/// <summary>
/// Every project the SessionServer is built from must carry the RID sections that a remote
/// self-contained deploy resolves against.
///
/// <para>
/// This guards a trap that cost real time and left a standing workaround in AGENTS.md. With
/// <c>RestorePackagesWithLockFile=true</c>, NuGet writes one lockfile section per
/// <em>(framework, RID)</em> it restored for. A library that declares no
/// <c>RuntimeIdentifiers</c> is restored for its framework ALONE on a plain <c>dotnet build</c>,
/// so the restore rewrites its lockfile without the <c>net10.0/&lt;rid&gt;</c> sections — deleting
/// exactly what the linux deploy needs, while every Windows build stays green and every test
/// passes. The failure only appears later, on a remote host, as a restore that cannot resolve.
/// </para>
/// <para>
/// The fix is that each of these projects declares the RIDs, so an ordinary restore keeps the
/// sections. This test fails if that declaration is dropped, or if the SessionServer gains a RID
/// its dependencies do not have — the case that would reintroduce the trap for one platform only.
/// </para>
/// </summary>
public class LockfileRuntimeIdentifierTests
{
    /// <summary>
    /// Projects that must agree on RIDs: the server and everything it references. Not derived
    /// from the project graph on purpose — an explicit list fails loudly when a new dependency is
    /// added without RIDs, whereas a derived one would quietly accept it.
    /// </summary>
    private static readonly string[] ProjectDirectories =
    [
        "src/BeagleTerm.SessionServer",
        "src/BeagleTerm.Capabilities",
        "src/BeagleTerm.Core",
        "src/BeagleTerm.Services",
        "third_party/XTerm.NET",
    ];

    [Fact]
    public void EveryServerProject_DeclaresTheSameRuntimeIdentifiers()
    {
        var repo = FindRepoRoot();
        string? expected = null;
        string? expectedFrom = null;

        foreach (var dir in ProjectDirectories)
        {
            var csproj = FindCsproj(Path.Combine(repo, dir));
            var text = File.ReadAllText(csproj);

            var rids = ExtractRuntimeIdentifiers(text);
            Assert.True(rids is not null,
                $"{dir} declares no <RuntimeIdentifiers>. A plain restore will strip the " +
                "net10.0/<rid> sections from its lockfile and break remote self-contained " +
                "deploy, silently. See AGENTS.md § Security requirements #5.");

            if (expected is null)
            {
                expected = rids;
                expectedFrom = dir;
                continue;
            }

            Assert.True(expected == rids,
                $"{dir} declares RIDs '{rids}' but {expectedFrom} declares '{expected}'. " +
                "A RID the server publishes that a dependency omits reintroduces the lockfile " +
                "trap for that platform only.");
        }
    }

    [Fact]
    public void EveryServerProject_HasTheRidSectionsInItsLockfile()
    {
        var repo = FindRepoRoot();

        foreach (var dir in ProjectDirectories)
        {
            var lockPath = Path.Combine(repo, dir, "packages.lock.json");
            Assert.True(File.Exists(lockPath), $"{dir} has no packages.lock.json");

            using var doc = JsonDocument.Parse(File.ReadAllText(lockPath));

            // The per-(framework, RID) sections are keys under "dependencies", not at the root —
            // the root holds only "version" and "dependencies".
            Assert.True(doc.RootElement.TryGetProperty("dependencies", out var dependencies),
                $"{dir}/packages.lock.json has no 'dependencies' object");

            var sections = dependencies.EnumerateObject()
                .Select(p => p.Name)
                .ToHashSet(StringComparer.Ordinal);

            // Read the expected RIDs from the project rather than hardcoding them, so adding a
            // platform updates this test by construction.
            var csproj = FindCsproj(Path.Combine(repo, dir));
            var rids = ExtractRuntimeIdentifiers(File.ReadAllText(csproj))!.Split(';');

            foreach (var rid in rids)
            {
                var expected = $"net10.0/{rid}";
                Assert.True(sections.Contains(expected),
                    $"{dir}/packages.lock.json is missing the '{expected}' section. " +
                    "A restore stripped it — check that <RuntimeIdentifiers> is still declared " +
                    "in the csproj. Do NOT paper over this by reverting the lockfile.");
            }
        }
    }

    private static string? ExtractRuntimeIdentifiers(string csproj)
    {
        const string open = "<RuntimeIdentifiers>";
        const string close = "</RuntimeIdentifiers>";

        var start = csproj.IndexOf(open, StringComparison.Ordinal);
        if (start < 0) return null;
        start += open.Length;

        var end = csproj.IndexOf(close, start, StringComparison.Ordinal);
        return end < 0 ? null : csproj[start..end].Trim();
    }

    private static string FindCsproj(string directory)
    {
        var found = Directory.GetFiles(directory, "*.csproj");
        Assert.True(found.Length == 1, $"expected exactly one csproj in {directory}");
        return found[0];
    }

    /// <summary>Walks up from the test assembly until the solution file appears.</summary>
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;

        Assert.True(dir is not null, "could not locate the repository root from the test assembly");
        return dir!.FullName;
    }
}
