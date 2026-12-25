using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// The daemon's statewalk pause points (src/BeagleTerm.SessionServer/StatewalkSeams.cs) exist only in the
/// <c>Statewalk</c> build configuration that tests/Statewalk/Driver builds with. Any other build — the Debug one these
/// tests run against, Release, every package — must contain neither the type nor a call to it, not even a disabled
/// check. This holds the built assembly to that (scripts/verify-package.ps1 holds every package's to it), and the
/// source to the shape that makes it true: every mention of the seams sits inside <c>#if STATEWALK_SEAMS</c>, and only
/// the Statewalk configuration defines the symbol.
/// </summary>
public partial class StatewalkSeamsAbsentTests
{
    [GeneratedRegex(@"\bStatewalkSeams\.At\(\s*""([^""]+)""\s*\)")]
    private static partial Regex PausePoint();

    private static Assembly Daemon => typeof(BeagleTerm.SessionServer.SessionServer).Assembly;

    [Fact]
    public void TheDaemonThatTheseTestsRun_HasNoSeamType()
    {
        Assert.Null(Daemon.GetType("BeagleTerm.SessionServer.StatewalkSeams"));
        Assert.DoesNotContain(Daemon.GetTypes(), t => t.Name.Contains("Statewalk", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TheDaemonAssembly_NamesNoSeamAndNoPausePoint()
    {
        // Metadata names are UTF-8, string literals (the pause points' names) UTF-16: neither may be in the file.
        var bytes = File.ReadAllBytes(Daemon.Location);
        var points = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", "BeagleTerm.SessionServer"), "*.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != "StatewalkSeams.cs" && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f =>
            {
                var source = File.ReadAllText(f);
                var named = PausePoint().Matches(source);
                Assert.True(named.Count == Regex.Count(source, "StatewalkSeams"), $"{f} names StatewalkSeams other than as `StatewalkSeams.At(\"name\")`, so this test cannot look for that pause point.");
                return named;
            }).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
        Assert.True(points.Count > 0, "found no pause points in the source: this test is no longer looking where they are");
        foreach (var needle in points.Prepend("StatewalkSeams"))
        {
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)));
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(needle)));
        }
    }

    [Fact]
    public void EveryMentionOfTheSeams_IsInsideTheirOwnIf_AndOnlyTheStatewalkConfigurationDefinesIt()
    {
        var root = RepoRoot();
        var src = Path.Combine(root, "src");
        var mentions = 0;
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            var depth = 0;
            var lineNo = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNo++;
                var t = line.Trim();
                if (t.StartsWith("#if STATEWALK_SEAMS", StringComparison.Ordinal)) { depth++; continue; }
                if (depth > 0 && t.StartsWith("#if", StringComparison.Ordinal)) { depth++; continue; }
                if (depth > 0 && t.StartsWith("#endif", StringComparison.Ordinal)) { depth--; continue; }
                if (!t.Contains("StatewalkSeams", StringComparison.Ordinal) || t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("///", StringComparison.Ordinal)) continue;
                mentions++;
                Assert.True(depth > 0, $"{Path.GetRelativePath(root, file)}:{lineNo} names StatewalkSeams outside #if STATEWALK_SEAMS");
            }
        }
        Assert.True(mentions > 0, "found no pause points at all: this test is no longer looking where they are");

        var defines = new List<string>();
        foreach (var proj in BuildFiles(root))
        {
            var text = File.ReadAllText(proj);
            foreach (Match m in Regex.Matches(text, @"<PropertyGroup(?<attrs>[^>]*)>(?<body>(?:(?!</PropertyGroup>).)*STATEWALK_SEAMS(?:(?!</PropertyGroup>).)*)</PropertyGroup>", RegexOptions.Singleline))
            {
                defines.Add(Path.GetRelativePath(root, proj));
                Assert.Matches(@"Condition=""'\$\(Configuration\)' == 'Statewalk'""", m.Groups["attrs"].Value);
            }
            if (text.Contains("STATEWALK_SEAMS", StringComparison.Ordinal))
                Assert.Contains(Path.GetRelativePath(root, proj), defines);
        }
        Assert.Equal(["src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj"], defines.Select(d => d.Replace('\\', '/')));
    }

    /// <summary>Every project, props and targets file of the checkout, outside node_modules, bin, obj and .git.</summary>
    private static IEnumerable<string> BuildFiles(string root)
    {
        var skip = new HashSet<string>(["node_modules", "bin", "obj", ".git", ".statewalk"], StringComparer.OrdinalIgnoreCase);
        var dirs = new Stack<string>([root]);
        while (dirs.Count > 0)
        {
            var dir = dirs.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if (!skip.Contains(Path.GetFileName(sub))) dirs.Push(sub);
            foreach (var f in Directory.EnumerateFiles(dir))
                if (f.EndsWith(".csproj", StringComparison.Ordinal) || f.EndsWith(".props", StringComparison.Ordinal) || f.EndsWith(".targets", StringComparison.Ordinal))
                    yield return f;
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("no BeagleTerm.sln above " + AppContext.BaseDirectory);
    }
}
