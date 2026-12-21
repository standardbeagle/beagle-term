using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// Pins <c>scripts/ci/dotnet-suite-reads.txt</c>, the list that lets a pull request touching only frontend or E2E
/// files skip the Windows .NET job (<c>scripts/ci/dotnet-checks-needed.sh</c>). A test that starts reading a file
/// under <c>src/BeagleTerm.Frontend/</c> or <c>tests/playwright/</c> without a line there would let a change to that
/// file merge with the test never run, so: every test file whose code (comments aside) names either tree is
/// accounted for (<c>read</c>, <c>scan</c> or <c>mention</c>), every line names files that exist, every <c>scan</c>
/// class exists, and the workflow runs the scans from the list.
/// </summary>
public class DotnetSuiteReadsTests
{
    private static readonly Regex NamesATree = new(
        @"""BeagleTerm\.Frontend""|src/BeagleTerm\.Frontend/|""playwright""|tests/playwright/", RegexOptions.Compiled);

    private sealed record Line(string Kind, string[] Fields, int Number);

    [Fact]
    public void EveryTestFileThatNamesTheFrontendOrE2eTree_IsInTheList()
    {
        var root = RepoRoot();
        var testsDir = Path.Combine(root, "tests", "BeagleTerm.Tests");
        var listed = ListedTestFiles(root);
        var self = Path.Combine("Hygiene", "DotnetSuiteReadsTests.cs").Replace('\\', '/');

        var missing = new List<string>();
        var found = 0;
        foreach (var file in Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(testsDir, file).Replace('\\', '/');
            if (rel.StartsWith("bin/", StringComparison.Ordinal) || rel.StartsWith("obj/", StringComparison.Ordinal) || rel == self) continue;
            var code = SourceStrippers.CSharp(File.ReadAllText(file)).Code;
            if (!NamesATree.IsMatch(code)) continue;
            found++;
            if (!listed.Contains(rel)) missing.Add(rel);
        }

        Assert.True(found > 0, "no test file names either tree; the pattern no longer matches how tests build those paths");
        Assert.True(missing.Count == 0,
            "These test files name src/BeagleTerm.Frontend/ or tests/playwright/ but scripts/ci/dotnet-suite-reads.txt does not " +
            "account for them. Add a `read` line for each path a test reads (a change to it then runs the Windows .NET job), " +
            "a `scan` line for a test that scans a whole tree, or a `mention` line if it only names a path in text:\n  " +
            string.Join("\n  ", missing));
    }

    [Fact]
    public void EveryLine_NamesFilesThatExist_AndEveryScanClassExists()
    {
        var root = RepoRoot();
        var testsDir = Path.Combine(root, "tests", "BeagleTerm.Tests");
        var problems = new List<string>();
        var lines = Lines(root);
        Assert.Contains(lines, l => l.Kind == "read");
        Assert.Contains(lines, l => l.Kind == "scan");

        foreach (var l in lines)
        {
            var tests = l.Kind switch { "read" => l.Fields.Skip(1), "scan" => l.Fields.Take(1), _ => l.Fields };
            foreach (var t in tests)
                if (!File.Exists(Path.Combine(testsDir, t))) problems.Add($"line {l.Number}: no test file {t}");

            if (l.Kind == "read")
            {
                var target = Path.Combine(root, l.Fields[0]);
                var ok = l.Fields[0].EndsWith('/') ? Directory.Exists(target) : File.Exists(target);
                if (!ok) problems.Add($"line {l.Number}: {l.Fields[0]} does not exist");
                if (!l.Fields[0].StartsWith("src/BeagleTerm.Frontend/", StringComparison.Ordinal) &&
                    !l.Fields[0].StartsWith("tests/playwright/", StringComparison.Ordinal))
                    problems.Add($"line {l.Number}: {l.Fields[0]} is outside the two trees the rule exempts");
                if (l.Fields.Length < 2) problems.Add($"line {l.Number}: a read line names the test that reads it");
            }
            if (l.Kind == "scan")
            {
                if (l.Fields.Length != 2) { problems.Add($"line {l.Number}: scan <test file> <class>"); continue; }
                var path = Path.Combine(testsDir, l.Fields[0]);
                if (File.Exists(path) && !Regex.IsMatch(File.ReadAllText(path), $@"\bclass\s+{Regex.Escape(l.Fields[1])}\b"))
                    problems.Add($"line {l.Number}: {l.Fields[0]} declares no class {l.Fields[1]}");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void TheWorkflowAndTheRule_ReadTheList()
    {
        var root = RepoRoot();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "dotnet-tests.yml"));
        var rule = File.ReadAllText(Path.Combine(root, "scripts", "ci", "dotnet-checks-needed.sh"));

        // The scans run where the Windows job is skipped, with their filter built from the list's scan lines.
        Assert.Contains("test-scanners:", workflow);
        Assert.Matches(@"awk '\$1 == ""scan""[^\n]*scripts/ci/dotnet-suite-reads\.txt", workflow);
        Assert.Contains("needs.test-scanners.result", workflow);
        // The decision comes from the base commit's rule, which reads the list beside it.
        Assert.Contains("base-rule/scripts/ci/dotnet-checks-needed.sh", workflow);
        Assert.Contains("dotnet-suite-reads.txt", rule);
    }

    private static List<Line> Lines(string root)
    {
        var path = Path.Combine(root, "scripts", "ci", "dotnet-suite-reads.txt");
        var result = new List<Line>();
        var n = 0;
        foreach (var raw in File.ReadAllLines(path))
        {
            n++;
            var text = raw.Trim();
            if (text.Length == 0 || text.StartsWith('#')) continue;
            var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            Assert.True(parts[0] is "read" or "scan" or "mention", $"dotnet-suite-reads.txt line {n}: unknown kind '{parts[0]}'");
            result.Add(new Line(parts[0], parts[1..], n));
        }
        return result;
    }

    private static HashSet<string> ListedTestFiles(string root)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in Lines(root))
        {
            var tests = l.Kind switch { "read" => l.Fields.Skip(1), "scan" => l.Fields.Take(1), _ => l.Fields };
            foreach (var t in tests) set.Add(t);
        }
        return set;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
