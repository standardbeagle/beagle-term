using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Enforces the capability-plane boundary invariant from the epic design spec
/// (docs/superpowers/specs/2026-06-02-capability-plane-design.md): feature code in
/// the capability plane — the GUI proxies and the SessionServer RPC handlers — never
/// references a concrete channel bridge (LocalSessionBridge / WslConnection /
/// WorkspaceConnection). Channel-specific code lives only in the bridges themselves.
/// The plane talks to the abstraction (ISessionBridge), never a concrete transport.
///
/// This is the "lint/check" side of Phase 5's uniform-invariant enforcement; the prose
/// side lives in docs/architecture/capability-plane.md and CLAUDE.md.
/// </summary>
public class CapabilityBoundaryInvariantTests
{
    private static readonly string[] ForbiddenBridgeTypes =
    {
        "LocalSessionBridge",
        "WslConnection",
        "WorkspaceConnection",
    };

    // Source dirs (repo-relative) that make up the capability plane: GUI proxies +
    // server RPC handlers. Both must stay free of concrete-bridge references.
    private static readonly string[] CapabilitySourceDirs =
    {
        Path.Combine("src", "BeagleTerm", "Capabilities"),
        Path.Combine("src", "BeagleTerm.SessionServer", "Capabilities"),
    };

    [Fact]
    public void CapabilityPlane_NeverReferencesConcreteBridges()
    {
        var repoRoot = FindRepoRoot();
        var pattern = new Regex(
            @"\b(" + string.Join("|", ForbiddenBridgeTypes) + @")\b",
            RegexOptions.Compiled);

        var violations = new List<string>();
        foreach (var relativeDir in CapabilitySourceDirs)
        {
            var dir = Path.Combine(repoRoot, relativeDir);
            Assert.True(Directory.Exists(dir),
                $"Capability source directory not found: {relativeDir}");

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (pattern.IsMatch(lines[i]))
                    {
                        var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                        violations.Add($"{rel}:{i + 1}: {lines[i].Trim()}");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Capability-plane code must not reference a concrete session bridge " +
            "(LocalSessionBridge / WslConnection / WorkspaceConnection). Route through " +
            "ISessionBridge instead. Offending lines:\n" + string.Join("\n", violations));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
