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

    // The second half of the AGENTS.md invariant: "feature code never branches on
    // IsRemote/IsLocal". A `ConnectionKey != "local"` test is the same violation in a
    // different spelling — it is what made a local /acp die on reload while the WSL one
    // lived (see .claude/rules/session-bridge-first.md). Each pattern is applied to the
    // line with comments stripped, so a doc comment NAMING a bridge does not fail the gate.
    //
    // IsRemote/IsLocal is matched as a CONDITION — negated, or followed by `?`, `&&`, `||`,
    // `==`, `!=` or a closing paren — not as a bare identifier: `GitBranchInfo.IsRemote` is
    // data (a branch's remoteness) that the Git handler legitimately projects into a
    // response, and a bare-word match would fail the gate on it.
    private static readonly (string Name, Regex Pattern)[] ForbiddenPatterns =
    {
        ("concrete bridge type", new Regex(@"\b(" + string.Join("|", ForbiddenBridgeTypes) + @")\b", RegexOptions.Compiled)),
        ("transport branch on IsRemote/IsLocal", new Regex(
            @"(?<![\w.])!\s*[\w.]*\b(IsRemote|IsLocal)\b|\b(IsRemote|IsLocal)\b\s*(\?|&&|\|\||==|!=|\))",
            RegexOptions.Compiled)),
        ("transport branch on ConnectionKey", new Regex(@"ConnectionKey\s*[!=]=", RegexOptions.Compiled)),
    };

    private static readonly Regex LineComment = new(@"//.*$", RegexOptions.Compiled);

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

        var violations = new List<string>();
        foreach (var relativeDir in CapabilitySourceDirs)
        {
            var dir = Path.Combine(repoRoot, relativeDir);
            Assert.True(Directory.Exists(dir),
                $"Capability source directory not found: {relativeDir}");

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var lines = File.ReadAllLines(file);
                var inBlockComment = false;
                for (var i = 0; i < lines.Length; i++)
                {
                    var code = StripComments(lines[i], ref inBlockComment);
                    if (string.IsNullOrWhiteSpace(code)) continue;
                    foreach (var (name, pattern) in ForbiddenPatterns)
                    {
                        if (!pattern.IsMatch(code)) continue;
                        var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                        violations.Add($"{rel}:{i + 1}: [{name}] {lines[i].Trim()}");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0,
            "Capability-plane code must not reference a concrete session bridge " +
            "(LocalSessionBridge / WslConnection / WorkspaceConnection) or branch on the " +
            "transport (IsRemote / IsLocal / ConnectionKey). Route through ISessionBridge " +
            "instead. Offending lines:\n" + string.Join("\n", violations));
    }

    /// <summary>
    /// Returns the non-comment part of a source line. Good enough for a lint: `//` inside a
    /// string literal is not handled, which errs toward FLAGGING (the string survives), never
    /// toward silently passing a real reference.
    /// </summary>
    private static string StripComments(string line, ref bool inBlockComment)
    {
        var result = new System.Text.StringBuilder();
        var i = 0;
        while (i < line.Length)
        {
            if (inBlockComment)
            {
                var end = line.IndexOf("*/", i, StringComparison.Ordinal);
                if (end < 0) return result.ToString();
                inBlockComment = false;
                i = end + 2;
                continue;
            }
            if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '/')
                return result.ToString();
            if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
            {
                inBlockComment = true;
                i += 2;
                continue;
            }
            result.Append(line[i]);
            i++;
        }
        return result.ToString();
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
