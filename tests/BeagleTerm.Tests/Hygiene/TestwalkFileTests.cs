using System.Diagnostics;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Kdl;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// testwalk.kdl names every state model in tests/Statewalk/models, a few nodes each, and every new model adds its nodes at
/// the end of each tier: two branches that each added one always touched the same lines. <c>.gitattributes</c> merges it
/// with <c>merge=union</c>, which keeps both sides' lines. A union merge can also keep both versions of a line two
/// branches each changed, so this holds the merged file to what a hand merge would have made: it parses, no tier names a
/// model twice for one kind of node, every model is checked by both tiers, and a model with no <c>run</c> node says in its
/// header that it is checked only (the list that used to sit in tests/Statewalk/README.md, and conflicted the same way).
/// </summary>
public partial class TestwalkFileTests
{
    private static readonly string s_root = RepoRoot();
    private static readonly string s_file = Path.Combine(s_root, "testwalk.kdl");
    private static readonly string s_models = Path.Combine(s_root, "tests", "Statewalk", "models");
    private const string ModelPrefix = "tests/Statewalk/models/";

    [GeneratedRegex(@"^// (Checked only|Check and TLC only):", RegexOptions.Multiline)]
    private static partial Regex CheckedOnly();

    [Fact]
    public void TheFile_Parses_AndHasBothModelTiers()
    {
        var tiers = Tiers(Read(s_file));
        Assert.Contains("models", tiers.Keys);
        Assert.Contains("models-tlc", tiers.Keys);
    }

    [Fact]
    public void NoTier_NamesAModelTwice_ForOneKindOfNode()
    {
        foreach (var (tier, nodes) in Tiers(Read(s_file)))
        {
            var twice = nodes.GroupBy(Key).Where(g => g.Count() > 1).Select(g => $"{g.Key} (lines {string.Join(", ", g.Select(n => n.Line))})");
            Assert.True(!twice.Any(), $"tier \"{tier}\" in testwalk.kdl has a node twice, as a union merge leaves both versions of a line two branches each changed: {string.Join("; ", twice)}");
        }
    }

    [Fact]
    public void EveryModel_IsCheckedByTheModelsTier_AndByTlc_AndEveryNodeNamesAModelThatExists()
    {
        var tiers = Tiers(Read(s_file));
        var models = Models();
        Assert.NotEmpty(models);
        Assert.Equal(models, ModelsOf(tiers["models"], "check"));
        Assert.Equal(models, ModelsOf(tiers["models-tlc"], "tlc"));
        var named = tiers.Values.SelectMany(n => n).Where(n => n.Name == "statewalk" && n.Args.Count > 1).Select(n => ModelName((string)n.Args[1]!));
        Assert.All(named, m => Assert.Contains(m, models));
    }

    [Fact]
    public void AModelWithNoRunNode_SaysInItsHeaderThatItIsCheckedOnly_AndOnlyThen()
    {
        var run = ModelsOf(Tiers(Read(s_file))["models"], "run").ToHashSet(StringComparer.Ordinal);
        Assert.All(Models(), m =>
        {
            var header = string.Join('\n', Read(Path.Combine(s_models, m + ".kdl")).Split('\n').TakeWhile(l => l.StartsWith("//", StringComparison.Ordinal)));
            var says = CheckedOnly().IsMatch(header);
            Assert.True(says != run.Contains(m), run.Contains(m)
                ? $"{m} has a run node in testwalk.kdl, and its header says it is checked only."
                : $"{m} has no run node in testwalk.kdl: its header needs a line that begins \"// Checked only:\" (or \"// Check and TLC only:\") naming what drives its cases.");
        });
    }

    [Fact]
    public void TheFile_IsUnionMerged()
    {
        var attributes = File.Exists(Path.Combine(s_root, ".gitattributes")) ? Read(Path.Combine(s_root, ".gitattributes")) : "";
        Assert.Contains("testwalk.kdl merge=union", attributes.Split('\n').Select(l => l.Trim()));
    }

    /// <summary>What git makes of two branches that each add a model: both models' nodes, in a file that passes the checks above.</summary>
    [Fact]
    public void TwoBranchesThatEachAddAModel_UnionMerge_IntoAFileWithBoth()
    {
        var original = Read(s_file);
        var dir = Directory.CreateTempSubdirectory("testwalk-union-");
        try
        {
            var basePath = Write(dir, "base.kdl", original);
            var ours = Write(dir, "ours.kdl", AddModel(original, "zz-ours"));
            var theirs = Write(dir, "theirs.kdl", AddModel(original, "zz-theirs"));
            var merged = MergeFileUnion(ours, basePath, theirs);
            var tiers = Tiers(merged);
            foreach (var (tier, kind) in new[] { ("models", "check"), ("models-tlc", "tlc") })
            {
                var named = ModelsOf(tiers[tier], kind).ToList();
                Assert.Contains("zz-ours", named);
                Assert.Contains("zz-theirs", named);
                Assert.Equal(named.Count, named.Distinct(StringComparer.Ordinal).Count());
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    // The branch that adds a model puts its check and tlc nodes after the last of their kind, as every branch does.
    private static string AddModel(string text, string model)
    {
        var lines = text.Split('\n').ToList();
        foreach (var kind in new[] { "check", "tlc" })
        {
            var last = lines.FindLastIndex(l => l.TrimStart().StartsWith($"statewalk \"{kind}\" \"{ModelPrefix}", StringComparison.Ordinal));
            Assert.True(last >= 0, $"testwalk.kdl has no statewalk \"{kind}\" node");
            var indent = lines[last][..(lines[last].Length - lines[last].TrimStart().Length)];
            lines.Insert(last + 1, $"{indent}statewalk \"{kind}\" \"{ModelPrefix}{model}.kdl\"");
        }
        return string.Join('\n', lines);
    }

    private static string MergeFileUnion(string ours, string basePath, string theirs)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "merge-file", "--union", "-p", ours, basePath, theirs }) psi.ArgumentList.Add(a);
        using var git = Process.Start(psi)!;
        var stdout = git.StandardOutput.ReadToEndAsync();
        var stderr = git.StandardError.ReadToEndAsync();
        Assert.True(git.WaitForExit(TestTimeouts.Hang), "git merge-file did not finish");
        Assert.True(git.ExitCode == 0, $"git merge-file --union exited {git.ExitCode}: {stderr.Result}");
        return stdout.Result.ReplaceLineEndings("\n");
    }

    private static string Key(KdlNode node) => node.Name == "statewalk" && node.Args.Count > 1
        ? $"statewalk {node.Args[0]} {node.Args[1]}"
        : $"{node.Name} {string.Join(' ', node.Args)}";

    private static IEnumerable<string> ModelsOf(List<KdlNode> nodes, string kind) => nodes
        .Where(n => n.Name == "statewalk" && n.Args.Count > 1 && (string?)n.Args[0] == kind)
        .Select(n => ModelName((string)n.Args[1]!))
        .Order(StringComparer.Ordinal);

    private static string ModelName(string path)
    {
        Assert.StartsWith(ModelPrefix, path, StringComparison.Ordinal);
        return Path.GetFileNameWithoutExtension(path);
    }

    private static string[] Models() =>
        Directory.GetFiles(s_models, "*.kdl").Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal).ToArray();

    private static Dictionary<string, List<KdlNode>> Tiers(string text) =>
        new KdlTreeReader(text).ReadDocument().Where(n => n.Name == "tier").ToDictionary(n => (string)n.Args[0]!, n => n.Children, StringComparer.Ordinal);

    private static string Write(DirectoryInfo dir, string name, string text)
    {
        var path = Path.Combine(dir.FullName, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Read(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
