using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Phase 0 of <c>docs/design/plugin-architecture.md</c>. Fleet is moving out of the core into a plugin,
/// so the core must not GROW it. This scans the core for fleet code. Every match that is not in
/// <c>tools/lint/core-fleet-allowlist.txt</c> fails, and so does every allowlist entry that no longer
/// matches anything, so the list only shrinks: each phase that moves a piece of fleet out deletes its
/// lines. See <c>.claude/rules/fleet-is-a-plugin.md</c>.
///
/// <para><b>What is scanned.</b> The daemon and GUI backend (<c>src/**/*.cs</c>), the frontend
/// (<c>src/BeagleTerm.Frontend/src/**/*.{ts,js,svelte}</c>), beaglectl (<c>tools/beaglectl/**/*.go</c>),
/// and the agent plugin's hooks (<c>hooks.json</c>) and fleet skill. The tests under <c>tests/</c> move
/// with the code they test and are not scanned.</para>
///
/// <para><b>What counts.</b> Comments are stripped first, so prose never counts. Then:
/// <list type="bullet">
/// <item>an identifier containing <c>fleet</c> (any case) in code: <c>FleetRpcHandler</c>, <c>fleetPanel</c>,
/// <c>cmdFleet</c>, <c>Fleet.FleetAllocations</c>;</item>
/// <item>a string literal token that is a protocol or path name, not a word: <c>"fleet.lease"</c>,
/// <c>"fleet:status"</c>, <c>"fleet-resources.json"</c>, <c>"BEAGLE_FLEET"</c>, <c>"fleetPanel"</c>;</item>
/// <item>a string naming the CLI verb, <c>"beaglectl fleet …"</c>;</item>
/// <item>outside test files only, the bare word too (<c>case "fleet":</c>, <c>"fleet": true</c>). In a
/// test file the bare word is a name (a desktop called "fleet"), which is not the feature.</item>
/// </list></para>
///
/// <para><b>Keys.</b> <c>&lt;relpath&gt;::&lt;normalized line&gt;</c>: the line with comments stripped and
/// whitespace collapsed, capped at 160 characters — never a line number, so an unrelated edit cannot
/// shift a key. Fleet's own code is keyed whole, because until it moves, work inside it is fleet work, not
/// core growth: a DIRECTORY that names fleet (<c>SessionServer/Fleet</c>, <c>components/fleet</c>, the
/// fleet skill) once, as <c>&lt;dir&gt;::**</c>, so a new file there is fleet work too; and a FILE that names
/// fleet elsewhere (<c>fleet_alloc.go</c>, <c>stores/fleet-leases.svelte.ts</c>) once, as
/// <c>&lt;relpath&gt;::*</c>. A new fleet-named file outside a fleet directory is a new key: it is a seam
/// (<c>ProcessRpcHandler.Fleet.cs</c> is a part of a core class).</para>
/// </summary>
public class CoreFleetBoundaryInvariantTests
{
    internal const string AllowlistRelPath = "tools/lint/core-fleet-allowlist.txt";

    private static readonly Regex Identifier = new(@"[A-Za-z_$][\w$]*", RegexOptions.Compiled);
    private static readonly Regex StringToken = new(@"[A-Za-z0-9_$.:/\\-]+", RegexOptions.Compiled);
    private static readonly Regex CliVerb = new(@"\bbeaglectl\s+fleet\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NameGoesOn = new(@"fleet[._:/\\-]?[A-Za-z]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BareWord = new(@"^fleets?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [Theory]
    [InlineData("src/BeagleTerm.SessionServer/Fleet/FleetOveruse.cs", "src/BeagleTerm.SessionServer/Fleet")]
    [InlineData("src/BeagleTerm.Frontend/src/lib/components/fleet/FleetPanel.svelte", "src/BeagleTerm.Frontend/src/lib/components/fleet")]
    [InlineData("tools/beaglectl/agent-plugin/beagleterm/skills/beagleterm-fleet/SKILL.md", "tools/beaglectl/agent-plugin/beagleterm/skills/beagleterm-fleet")]
    [InlineData("src/BeagleTerm.SessionServer/ProcessRpcHandler.Fleet.cs", null)]
    [InlineData("tools/beaglectl/fleet_alloc.go", null)]
    public void AFleetDirectory_IsKeyedWhole(string rel, string? dir) => Assert.Equal(dir, FleetDirectory(rel));

    [Fact]
    public void Core_DoesNotGrowFleet()
    {
        var root = RepoRoot();
        var found = Scan(root);
        var allowlist = Allowlist.Load(Path.Combine(root, AllowlistRelPath));

        var fresh = found.Where(f => !allowlist.Keys.ContainsKey(f.Key))
            .GroupBy(f => f.Key).Select(g => g.First())
            .OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
        var current = found.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var stale = allowlist.Keys.Keys.Where(k => !current.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();

        if (fresh.Count == 0 && stale.Count == 0 && allowlist.Malformed.Count == 0) return;

        var sb = new StringBuilder();
        if (fresh.Count > 0)
        {
            sb.AppendLine($"{fresh.Count} new fleet reference(s) in core, not in {AllowlistRelPath}.");
            sb.AppendLine("Fleet is moving to a plugin (docs/design/plugin-architecture.md, .claude/rules/fleet-is-a-plugin.md):");
            sb.AppendLine("put new fleet code where the plugin will be, or behind a generic extension point, not in core.");
            foreach (var f in fresh) sb.AppendLine($"  {f.RelPath}:{f.Line}: {f.Why}");
            sb.AppendLine();
            sb.AppendLine("If it is part of fleet work that cannot avoid core yet (say why in the PR), paste:");
            foreach (var f in fresh) sb.AppendLine($"{f.Key}  # {Phase(f.RelPath)}");
        }
        if (stale.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"{stale.Count} allowlist entr(y/ies) no longer match anything. Delete them (the list only shrinks):");
            foreach (var k in stale) sb.AppendLine(k);
        }
        if (allowlist.Malformed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Allowlist entries without a `  # rationale`:");
            foreach (var l in allowlist.Malformed) sb.AppendLine(l);
        }
        Assert.Fail(sb.ToString());
    }

    /// <summary>The guard sees through what it must and is blind to what it must be.</summary>
    [Theory]
    [InlineData("src/X.cs", "class A { void M() { var h = new FleetHolds(); } }", true)]
    [InlineData("src/X.cs", "class A { void M() { Call(\"fleet.lease\"); } }", true)]
    [InlineData("src/X.cs", "class A { string P => \"fleet-resources.json\"; }", true)]
    [InlineData("src/X.cs", "class A { string E = \"BEAGLE_FLEET\"; }", true)]
    [InlineData("src/X.cs", "class A { string V = \"fleet\"; }", true)]
    [InlineData("src/X.cs", "class A { /// <summary>The fleet's leases.</summary>\n int N; // fleet\n }", false)]
    [InlineData("src/X.cs", "class A { string S = \"a real fleet config\"; }", true)]
    [InlineData("src/XTests.cs", "class A { string S = \"a real fleet config\"; }", false)]
    [InlineData("src/a.test.ts", "it('six splits then tiled is the fleet grid', () => { createDesktop('fleet'); });", false)]
    [InlineData("src/a.test.ts", "const r = await request('fleet:allocation');", true)]
    [InlineData("src/a.ts", "// the fleet panel\nconst x = 1; /* fleet */", false)]
    [InlineData("src/a.ts", "const t = `waiting ${fleetStore.position}`;", true)]
    [InlineData("src/A.svelte", "<script>\n  // fleet\n</script>\n<!-- the fleet -->\n<div class=\"row\">{count}</div>", false)]
    [InlineData("src/A.svelte", "<script>\n  import F from './FleetPanel.svelte';\n</script>\n<F />", true)]
    [InlineData("src/A.svelte", "<div data-testid=\"fleet-panel\"></div>", true)]
    [InlineData("tools/beaglectl/x.go", "func f() { // fleet\n\tcmdFleet(args) }", true)]
    [InlineData("tools/beaglectl/x.go", "var u = `  beaglectl fleet lease   Take turns`", true)]
    [InlineData("tools/beaglectl/x_test.go", "var m = map[string]string{\"fleet\": `{}`}", false)]
    [InlineData("tools/beaglectl/tmux_test.go", "func TestTheFleetScript(t *testing.T) { r.paneTarget(\"beagle:fleet\"); if out != \"Main:%1:1\\nfleet:%5:0\\n\" {} }", false)]
    [InlineData("tools/beaglectl/x_test.go", "func TestX(t *testing.T) { c.Call(\"fleet.lease\", nil); fleetMCPTools() }", true)]
    [InlineData("tools/beaglectl/agent-plugin/beagleterm/hooks/hooks.json", "{\"command\": \"beaglectl fleet hook pre-agent\"}", true)]
    public void Matcher_TellsTheFeatureFromTheWord(string relPath, string source, bool expected)
        => Assert.Equal(expected, Matches(relPath, source).Count > 0);

    // ------------------------------------------------------------------ scanning

    internal sealed record Finding(string RelPath, int Line, string KeyText, string Why)
    {
        public string Key => $"{RelPath}::{KeyText}";
    }

    private static List<Finding> Scan(string root)
    {
        var findings = new List<Finding>();
        foreach (var rel in CorpusFiles(root))
        {
            var src = File.ReadAllText(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (FleetDirectory(rel) is { } dir)
            {
                // Fleet's own directory: one key for all of it, present while the directory has files.
                if (!findings.Any(f => f.RelPath == dir)) findings.Add(new Finding(dir, 1, "**", "a fleet directory in core"));
                continue;
            }
            if (PathNamesFleet(rel))
            {
                // A fleet file through and through: one key for the file, present while the file is.
                findings.Add(new Finding(rel, 1, "*", "a fleet file in core"));
                continue;
            }
            findings.AddRange(Matches(rel, src));
        }
        return findings;
    }

    private static IEnumerable<string> CorpusFiles(string root)
    {
        static bool Skipped(string rel) =>
            rel.Contains("/node_modules/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal)
            || rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/dist/", StringComparison.Ordinal);

        IEnumerable<string> Walk(string dir, params string[] exts)
        {
            var abs = Path.Combine(root, dir.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(abs)) yield break;
            foreach (var path in Directory.EnumerateFiles(abs, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (Skipped(rel)) continue;
                if (exts.Length == 0 || exts.Contains(Path.GetExtension(rel).ToLowerInvariant())) yield return rel;
            }
        }

        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var f in Walk("src", ".cs")) files.Add(f);
        foreach (var f in Walk("src/BeagleTerm.Frontend/src", ".ts", ".js", ".svelte")) files.Add(f);
        foreach (var f in Walk("tools/beaglectl", ".go"))
            if (!f.StartsWith("tools/beaglectl/agent-plugin/", StringComparison.Ordinal)) files.Add(f);
        // The agent plugin: its hooks run commands; its fleet skill is a fleet file. Other skills are prose.
        foreach (var f in Walk("tools/beaglectl/agent-plugin"))
            if (f.EndsWith("/hooks.json", StringComparison.Ordinal) || PathNamesFleet(f)) files.Add(f);
        return files;
    }

    /// <summary>The first directory of <paramref name="rel"/> whose name contains "fleet", or null.</summary>
    internal static string? FleetDirectory(string rel)
    {
        var parts = rel.Split('/');
        for (var i = 0; i < parts.Length - 1; i++)
            if (parts[i].Contains("fleet", StringComparison.OrdinalIgnoreCase))
                return string.Join('/', parts.Take(i + 1));
        return null;
    }

    private static bool PathNamesFleet(string rel) => rel.Contains("fleet", StringComparison.OrdinalIgnoreCase);

    private static bool IsTestFile(string rel)
    {
        var name = Path.GetFileName(rel);
        return name.EndsWith("_test.go", StringComparison.Ordinal)
            || Regex.IsMatch(name, @"\.(test|spec)\.(ts|js)$")
            || name.EndsWith("Tests.cs", StringComparison.Ordinal);
    }

    /// <summary>Every fleet reference in one file's text, one finding per distinct normalized line.</summary>
    internal static List<Finding> Matches(string relPath, string source)
    {
        var s = SourceStrippers.For(relPath, source);
        var test = IsTestFile(relPath);
        var hits = new List<(int Offset, string Why)>();

        var go = relPath.EndsWith(".go", StringComparison.Ordinal);
        foreach (Match m in Identifier.Matches(s.Skeleton))
        {
            if (!m.Value.Contains("fleet", StringComparison.OrdinalIgnoreCase)) continue;
            // A Go test's own name is a description (TestTheFleetScript drives a tmux window called "fleet").
            if (test && go && m.Value.StartsWith("Test", StringComparison.Ordinal)) continue;
            hits.Add((m.Index, $"identifier `{m.Value}`"));
        }

        // String contents only, each literal kept apart from the next by a newline.
        var strings = new char[s.Code.Length];
        for (var i = 0; i < strings.Length; i++) strings[i] = s.InString[i] ? s.Code[i] : '\n';
        var text = new string(strings);
        foreach (Match m in CliVerb.Matches(text))
            hits.Add((m.Index, "the `beaglectl fleet` verb"));
        foreach (Match m in StringToken.Matches(text))
        {
            var token = m.Value.TrimEnd('.', ',', ':', ';', '!', '?', '-', '/');
            if (!token.Contains("fleet", StringComparison.OrdinalIgnoreCase)) continue;
            var bare = BareWord.IsMatch(token) || Regex.IsMatch(token, @"^fleet'?s$", RegexOptions.IgnoreCase);
            // In a test the word is often a name: a desktop or tmux window called "fleet" ("beagle:fleet",
            // "fleet:%5:0"). There only a name that goes ON from "fleet" (fleet:cancel, fleetPanel,
            // ./fleet-view) is the feature.
            if (test && (bare || !NameGoesOn.IsMatch(token))) continue;
            hits.Add((m.Index, bare ? "the word \"fleet\" in a string" : $"string `{token}`"));
        }

        var lineStarts = LineStarts(s.Code);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var findings = new List<Finding>();
        foreach (var (offset, why) in hits.OrderBy(h => h.Offset))
        {
            var line = LineOf(lineStarts, offset);
            var start = lineStarts[line - 1];
            var end = s.Code.IndexOf('\n', start);
            if (end < 0) end = s.Code.Length;
            var key = Regex.Replace(s.Code[start..end], @"\s+", " ").Trim();
            if (key.Length > 160) key = key[..160];
            if (seen.Add(key)) findings.Add(new Finding(relPath, line, key, why));
        }
        return findings;
    }

    private static int[] LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
        return starts.ToArray();
    }

    private static int LineOf(int[] starts, int offset)
    {
        var idx = Array.BinarySearch(starts, offset);
        return (idx >= 0 ? idx : ~idx - 1) + 1;
    }

    /// <summary>The rationale a pasted key starts with: the phase of the plan that moves it out.</summary>
    internal static string Phase(string rel) => rel switch
    {
        _ when rel.StartsWith("tools/beaglectl/", StringComparison.Ordinal) =>
            "phase 2: beaglectl verbs, MCP tools and skills become the plugin's",
        _ when rel.StartsWith("src/BeagleTerm.Frontend/", StringComparison.Ordinal)
               && Regex.IsMatch(rel, @"slot-?wait|InlinePtyTerminal|desktop\.svelte|App\.svelte", RegexOptions.IgnoreCase)
               && !rel.Contains("fleet", StringComparison.OrdinalIgnoreCase) =>
            "phase 1/4: UI contribution points; the slot wait becomes the generic admission strip",
        _ when rel.StartsWith("src/BeagleTerm.Frontend/", StringComparison.Ordinal) =>
            "phase 1: the Fleet UI becomes the plugin's frontend",
        _ when rel.StartsWith("src/BeagleTerm/App/Handlers/FleetMessageHandler", StringComparison.Ordinal)
               || rel.StartsWith("src/BeagleTerm/App/MessageRouter", StringComparison.Ordinal) =>
            "phase 1: generic plugin:rpc relay",
        _ when rel.StartsWith("src/BeagleTerm.SessionServer/", StringComparison.Ordinal) =>
            "phase 4: fleet daemon code becomes the plugin process",
        _ => "phase 3/4: generic extension point replaces it",
    };

    // ------------------------------------------------------------------ allowlist, repo

    private sealed class Allowlist
    {
        /// <summary>key → rationale.</summary>
        public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
        public List<string> Malformed { get; } = new();

        public static Allowlist Load(string path)
        {
            var list = new Allowlist();
            if (!File.Exists(path)) return list;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.TrimEnd();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var sep = line.IndexOf("  # ", StringComparison.Ordinal);
                if (sep < 0 || line[(sep + 4)..].Trim().Length == 0)
                {
                    list.Malformed.Add(line);
                    continue;
                }
                list.Keys[line[..sep]] = line[(sep + 4)..].Trim();
            }
            return list;
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
