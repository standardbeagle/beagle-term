using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Kdl;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// testwalk.kdl names the state models by directory, never one by one: a glob over tests/Statewalk/models (checked, then
/// driven against the daemon), over models/window (checked, then driven against the window's own code), over models/browser (the same against the real chat
/// panels in a browser, in a tier of its own) and over models/checked (checked alone). It named every model in four
/// nodes once, and every two branches that each added a model conflicted on those lines. Which directory a model is in
/// is what decides whether it is run. A model in checked/ is one of two things: an application model without a driver, which stands on
/// the file's <c>known-undriven</c> list and says in its header which ordinary tests drive its cases meanwhile, if any, or a model of a design
/// (<c>kind="concept"</c>). testwalk holds the list to main's, so that it only gets shorter.
/// </summary>
public partial class TestwalkFileTests
{
    private static readonly string s_root = RepoRoot();
    private static readonly string s_file = Path.Combine(s_root, "testwalk.kdl");
    private const string Run = "tests/Statewalk/models";
    private const string Window = "tests/Statewalk/models/window";
    private const string Browser = "tests/Statewalk/models/browser";
    private const string BrowserAcp = "tests/Statewalk/models/browser/acp";
    private const string Checked = "tests/Statewalk/models/checked";

    [GeneratedRegex(@"^// (Checked only|Check and TLC only):", RegexOptions.Multiline)]
    private static partial Regex CheckedOnly();

    [GeneratedRegex(@"^model ""[^""]+"".*\bkind=""concept""", RegexOptions.Multiline)]
    private static partial Regex Concept();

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
        Assert.All(nodes, n => Assert.True(n.Args.Count > 1 && (string)n.Args[1]! is $"{Run}/*.kdl" or $"{Window}/*.kdl" or $"{Browser}/*.kdl" or $"{BrowserAcp}/*.kdl" or $"{Checked}/*.kdl",
            $"testwalk.kdl line {n.Line} names {string.Join(' ', n.Args)}: a statewalk node is a glob over {Run}, {Window}, {Browser}, {BrowserAcp} or {Checked}, so adding a model edits nothing here."));
        Assert.Equal([$"check {Run}/*.kdl", $"check {Checked}/*.kdl", $"check {Window}/*.kdl", $"gen {Run}/*.kdl", $"gen {Window}/*.kdl",
            $"run {Run}/*.kdl", $"run {Window}/*.kdl"], Kinds(tiers["models"]));
        // The shared models twice, once for each chat, which the adapter names; a model of one tool that only /acp runs, once.
        // Each step in the merge queue, the pairs of steps at night.
        Assert.Equal([$"check {Browser}/*.kdl", $"check {BrowserAcp}/*.kdl", $"gen {Browser}/*.kdl", $"gen {BrowserAcp}/*.kdl",
            $"run {Browser}/*.kdl", $"run {Browser}/*.kdl", $"run {BrowserAcp}/*.kdl"], Kinds(tiers["models-browser"]));
        Assert.Equal([$"gen {Browser}/*.kdl", $"gen {BrowserAcp}/*.kdl",
            $"run {Browser}/*.kdl", $"run {Browser}/*.kdl", $"run {BrowserAcp}/*.kdl"], Kinds(tiers["models-browser-pairs"]));
        foreach (var (tier, features) in new[] { ("models-browser", "{reports}/features/{model}/transitions.feature"), ("models-browser-pairs", "{reports}/features/{model}") })
        {
            var runs = tiers[tier].Where(n => n.Name == "statewalk" && (string)n.Args[0]! == "run").ToList();
            Assert.Equal([$"{Browser}/*.kdl acp", $"{Browser}/*.kdl claude", $"{BrowserAcp}/*.kdl acp"],
                runs.Select(n => $"{n.Args[1]} {n.Args[n.Args.IndexOf("--adapter") + 1]}").Order(StringComparer.Ordinal));
            Assert.All(runs, n => Assert.Equal(features, (string)n.Args[2]!));
        }
        Assert.Equal([$"tlc {Run}/*.kdl", $"tlc {Browser}/*.kdl", $"tlc {BrowserAcp}/*.kdl", $"tlc {Checked}/*.kdl", $"tlc {Window}/*.kdl"], Kinds(tiers["models-tlc"]));
        foreach (var n in nodes.Where(n => (string)n.Args[0]! is "gen" or "run"))
            Assert.Contains(n.Args.Skip(2).OfType<string>(), a => a is "{reports}/features/{model}" or "{reports}/features/{model}/transitions.feature");
    }

    [Fact]
    public void AModelNothingDrives_IsOnTheList_OrIsAConcept_AndNoOtherModelIsEither()
    {
        var list = new KdlTreeReader(Read(s_file)).ReadDocument().Where(n => n.Name == "known-undriven").SelectMany(n => n.Args.OfType<string>()).ToArray();
        Assert.Equal(list.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), list);
        var concepts = new[] { Run, Window, Browser, BrowserAcp, Checked }.SelectMany(dir => Models(dir).Select(m => $"{dir}/{m}.kdl"))
            .Where(m => Concept().IsMatch(Read(Path.Combine(s_root, m)))).ToHashSet(StringComparer.Ordinal);
        var undriven = Models(Checked).Select(m => $"{Checked}/{m}.kdl").ToHashSet(StringComparer.Ordinal);
        Assert.All(undriven, m => Assert.True(list.Contains(m) != concepts.Contains(m), concepts.Contains(m)
            ? $"{m} is a concept, which needs no driver: take its known-undriven line out of testwalk.kdl."
            : $"{m} is a model of the application that nothing drives. Give it a driver and move it out of {Checked} (tests/Statewalk/README.md), or mark a model of a design with kind=\"concept\". The known-undriven list takes no new model."));
        Assert.All(list, m => Assert.True(undriven.Contains(m), $"testwalk.kdl lists {m} as undriven, and no such model is in {Checked}: take the line out."));
        Assert.All(concepts, m => Assert.True(undriven.Contains(m), $"{m} is a concept, and its folder's models are driven: move it to {Checked}."));
    }

    [Fact]
    public void AModelInChecked_SaysInItsHeaderThatItIsCheckedOnly_AndNoOtherModelDoes()
    {
        Assert.NotEmpty(Models(Run));
        Assert.NotEmpty(Models(Window));
        Assert.NotEmpty(Models(Browser));
        foreach (var (dir, says) in new[] { (Run, false), (Window, false), (Browser, false), (BrowserAcp, false), (Checked, true) })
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
        var names = new[] { Run, Window, Browser, BrowserAcp, Checked }.SelectMany(Models).ToArray();
        Assert.Equal(names.Distinct(StringComparer.Ordinal).Count(), names.Length);
    }

    private static string[] Kinds(List<KdlNode> nodes) => nodes
        .Where(n => n.Name == "statewalk" && n.Args.Count > 1)
        .Select(n => $"{n.Args[0]} {n.Args[1]}")
        .Order(StringComparer.Ordinal).ToArray();

    /// <summary>None for a folder that is not there: git keeps no empty one, and checked/ is meant to become empty.</summary>
    private static string[] Models(string dir) => !Directory.Exists(Path.Combine(s_root, dir)) ? [] :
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
