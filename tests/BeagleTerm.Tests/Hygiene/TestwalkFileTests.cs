using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Kdl;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// testwalk.kdl names the state models by directory, never one by one: a glob over tests/Statewalk/models (checked, then
/// driven against the daemon), over models/window (checked, then driven against the window's own code) and over
/// models/checked (checked alone). It named every model in four
/// nodes once, and every two branches that each added a model conflicted on those lines. Which directory a model is in
/// is what decides whether it is run, so a model in checked/ says in its header what drives its cases instead, and no
/// other model says so.
/// </summary>
public partial class TestwalkFileTests
{
    private static readonly string s_root = RepoRoot();
    private static readonly string s_file = Path.Combine(s_root, "testwalk.kdl");
    private const string Run = "tests/Statewalk/models";
    private const string Window = "tests/Statewalk/models/window";
    private const string Checked = "tests/Statewalk/models/checked";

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
    public void EveryStatewalkNode_IsAGlobOverAModelDirectory_AndEachDirectoryIsCheckedAndTlcd_AndOnlyTheDrivenOnesRun()
    {
        var tiers = Tiers(Read(s_file));
        var nodes = tiers.Values.SelectMany(n => n).Where(n => n.Name == "statewalk").ToList();
        Assert.All(nodes, n => Assert.True(n.Args.Count > 1 && (string)n.Args[1]! is $"{Run}/*.kdl" or $"{Window}/*.kdl" or $"{Checked}/*.kdl",
            $"testwalk.kdl line {n.Line} names {string.Join(' ', n.Args)}: a statewalk node is a glob over {Run}, {Window} or {Checked}, so adding a model edits nothing here."));
        Assert.Equal([$"check {Run}/*.kdl", $"check {Checked}/*.kdl", $"check {Window}/*.kdl", $"gen {Run}/*.kdl", $"gen {Window}/*.kdl",
            $"run {Run}/*.kdl", $"run {Window}/*.kdl"], Kinds(tiers["models"]));
        Assert.Equal([$"tlc {Run}/*.kdl", $"tlc {Checked}/*.kdl", $"tlc {Window}/*.kdl"], Kinds(tiers["models-tlc"]));
        foreach (var n in nodes.Where(n => (string)n.Args[0]! is "gen" or "run"))
            Assert.Contains(n.Args.Skip(2).OfType<string>(), a => a == "{reports}/features/{model}");
    }

    [Fact]
    public void AModelInChecked_SaysInItsHeaderThatItIsCheckedOnly_AndNoOtherModelDoes()
    {
        Assert.NotEmpty(Models(Run));
        Assert.NotEmpty(Models(Window));
        Assert.NotEmpty(Models(Checked));
        foreach (var (dir, says) in new[] { (Run, false), (Window, false), (Checked, true) })
            Assert.All(Models(dir), m =>
            {
                var header = string.Join('\n', Read(Path.Combine(s_root, dir, m + ".kdl")).Split('\n').TakeWhile(l => l.StartsWith("//", StringComparison.Ordinal)));
                Assert.True(CheckedOnly().IsMatch(header) == says, says
                    ? $"{dir}/{m}.kdl is checked alone: its header needs a line that begins \"// Checked only:\" (or \"// Check and TLC only:\") naming what drives its cases."
                    : $"{dir}/{m}.kdl says it is checked only, and its scenarios are run: move it to {Checked}, or drop the line.");
            });
    }

    [Fact]
    public void NoModelName_IsInTwoDirectories()
    {
        var names = new[] { Run, Window, Checked }.SelectMany(Models).ToArray();
        Assert.Equal(names.Distinct(StringComparer.Ordinal).Count(), names.Length);
    }

    private static string[] Kinds(List<KdlNode> nodes) => nodes
        .Where(n => n.Name == "statewalk" && n.Args.Count > 1)
        .Select(n => $"{n.Args[0]} {n.Args[1]}")
        .Order(StringComparer.Ordinal).ToArray();

    private static string[] Models(string dir) =>
        Directory.GetFiles(Path.Combine(s_root, dir), "*.kdl").Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal).ToArray();

    private static Dictionary<string, List<KdlNode>> Tiers(string text) =>
        new KdlTreeReader(text).ReadDocument().Where(n => n.Name == "tier").ToDictionary(n => (string)n.Args[0]!, n => n.Children, StringComparer.Ordinal);

    private static string Read(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
