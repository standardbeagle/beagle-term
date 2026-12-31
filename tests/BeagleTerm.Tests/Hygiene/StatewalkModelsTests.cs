using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// The state models under tests/Statewalk/models are found by looking in the folder, and so are their drivers. Nothing lists
/// them, so branches that each add one merge; this fails when one is there and would not be run, checked or shown: a driven model without a driver (or a driver without a model), a model that declares no variant, a whole copy of a model, a
/// folder of models that no tier names. Which models may be without a driver is <see cref="TestwalkFileTests"/>' to hold. That each variant breaks the rule it names is the models tier's to hold
/// (<c>statewalk check --variants</c>).
/// </summary>
public partial class StatewalkModelsTests
{
    private const string Models = "tests/Statewalk/models";
    private static readonly string s_root = RepoRoot();

    [GeneratedRegex(@"^fixture ""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex FixtureOfModel();

    [GeneratedRegex(@"^\s*public const string Fixture = ""([^""]+)"";", RegexOptions.Multiline)]
    private static partial Regex FixtureOfDriver();

    [GeneratedRegex(@"^\s*public const string Layer = ""([^""]+)"";", RegexOptions.Multiline)]
    private static partial Regex LayerOfDriver();

    [GeneratedRegex(@"^export const fixture = '([^']+)'", RegexOptions.Multiline)]
    private static partial Regex FixtureOfScenario();

    [GeneratedRegex(@"^variant ""[^""]+""", RegexOptions.Multiline)]
    private static partial Regex Variant();

    /// <summary>Every folder of models, as the repository spells it.</summary>
    private static readonly string[] s_folders = Directory.GetDirectories(At(Models), "*", SearchOption.AllDirectories).Prepend(At(Models))
        .Where(d => Directory.EnumerateFiles(d, "*.kdl").Any())
        .Select(d => Path.GetRelativePath(s_root, d).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void EveryModelTheDaemonDriverRuns_HasOneDriver_AndEveryDriverAModel()
    {
        var models = Directory.GetFiles(At(Models), "*.kdl").Select(f => (Name: Path.GetFileName(f), Fixture: FixtureOfModel().Match(Read(f)).Groups[1].Value)).ToList();
        var drivers = DriverSources().Where(f => !LayerOfDriver().IsMatch(f.Text))
            .SelectMany(f => FixtureOfDriver().Matches(f.Text).Select(m => m.Groups[1].Value)).ToList();
        Assert.NotEmpty(models);
        Assert.All(models, m => Assert.True(m.Fixture.Length > 0, $"{Models}/{m.Name} names no fixture, so nothing would drive it."));
        Assert.All(models, m => Assert.True(drivers.Contains(m.Fixture),
            $"{Models}/{m.Name} names the fixture '{m.Fixture}', and no driver has `public const string Fixture = \"{m.Fixture}\"` (tests/Statewalk/Driver)."));
        Assert.All(drivers, d => Assert.True(models.Any(m => m.Fixture == d), $"a driver names the fixture '{d}', and no model in {Models} does."));
        Assert.Equal(drivers.Distinct(StringComparer.Ordinal).Count(), drivers.Count);
    }

    /// <summary>A driver that goes in below the handlers is run by no models tier: a binders file must name it, and a tier serve it.</summary>
    [Fact]
    public void EveryDriverBelowTheHandlers_IsABinderThatATierServes()
    {
        var tiers = Read(At("testwalk.kdl"));
        var below = DriverSources().Where(f => LayerOfDriver().IsMatch(f.Text)).ToList();
        Assert.NotEmpty(below);
        Assert.All(below, f =>
        {
            var layer = Assert.Single(LayerOfDriver().Matches(f.Text)).Groups[1].Value;
            var fixture = FixtureOfDriver().Match(f.Text).Groups[1].Value;
            var model = Directory.GetFiles(At(Models), "*.kdl").SingleOrDefault(m => FixtureOfModel().Match(Read(m)).Groups[1].Value == fixture);
            Assert.True(model is not null, $"{f.Name} names the fixture '{fixture}', and no model in {Models} does.");
            var binders = $"tests/Statewalk/binders/{Path.GetFileName(model)}";
            Assert.True(File.Exists(At(binders)) && Read(At(binders)).Contains($"\nbinder \"{layer}\" ", StringComparison.Ordinal),
                $"{f.Name} binds the layer '{layer}', and {binders} has no `binder \"{layer}\"`.");
            Assert.True(tiers.Contains($"\"{Models}/{Path.GetFileName(model)}\" \"--binders\" \"{binders}\" \"--binder\" \"{layer}\"", StringComparison.Ordinal),
                $"no tier of testwalk.kdl serves the binder \"{layer}\" of {binders}, so {f.Name} is never run.");
        });
    }

    private static IEnumerable<(string Name, string Text)> DriverSources() =>
        Directory.GetFiles(At("tests/Statewalk/Driver"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(f => (Path.GetFileName(f), Read(f)));

    [Fact]
    public void EveryModelOfTheWindow_HasOneScenario_AndEveryScenarioAModel()
    {
        const string scenarios = "src/BeagleTerm.Frontend/src/test-setup/statewalk";
        var models = Directory.GetFiles(At($"{Models}/window"), "*.kdl").Select(f => FixtureOfModel().Match(Read(f)).Groups[1].Value).Order(StringComparer.Ordinal).ToList();
        var starts = Directory.GetFiles(At(scenarios), "*.ts").Where(f => Path.GetFileName(f) != "scenarios.ts")
            .Select(f => FixtureOfScenario().Match(Read(f)) is { Success: true } m ? m.Groups[1].Value : $"{Path.GetFileName(f)} names no fixture").Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(models);
        Assert.True(models.SequenceEqual(starts),
            $"The fixtures of {Models}/window and the `export const fixture` lines in {scenarios} differ; each window model needs a scenario file of its own, so two cannot share a fixture. Models: {string.Join(", ", models)}. Scenarios: {string.Join(", ", starts)}.");
    }

    [Fact]
    public void EveryModelOfTheBrowser_HasOneScenario_AndEveryScenarioAModel()
    {
        const string scenarios = "tests/playwright/statewalk/scenarios";
        var models = new[] { "browser", "browser/acp" }.SelectMany(dir => Directory.GetFiles(At($"{Models}/{dir}"), "*.kdl")).Select(f => FixtureOfModel().Match(Read(f)).Groups[1].Value).Order(StringComparer.Ordinal).ToList();
        var starts = Directory.GetFiles(At(scenarios), "*.mjs")
            .Select(f => FixtureOfScenario().Match(Read(f)) is { Success: true } m ? m.Groups[1].Value : $"{Path.GetFileName(f)} names no fixture").Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(models);
        Assert.True(models.SequenceEqual(starts),
            $"The fixtures of {Models}/browser, with browser/acp, and the `export const fixture` lines in {scenarios} differ; each needs one of the other. Models: {string.Join(", ", models)}. Scenarios: {string.Join(", ", starts)}.");
    }

    [Fact]
    public void EveryModel_HasAVariantWithoutItsProtection()
    {
        Assert.NotEmpty(s_folders);
        Assert.All(s_folders, folder =>
        {
            Assert.All(Directory.GetFiles(At(folder), "*.kdl"), f => Assert.True(Variant().IsMatch(Read(f)),
                $"{folder}/{Path.GetFileName(f)} declares no variant: nothing shows that its rules can fail. Take its protection out in one: variant \"unprotected\" expect=\"<the rule that must break>\" {{ ... }} (tests/Statewalk/README.md)."));
        });
    }

    /// <summary>
    /// A model without its protection is a variant in the model's own file, never a second file: a copy drifts from its model
    /// unseen. The whole copies there once were shared 79% of their lines or more with their model, and two models of different
    /// things share at most 60%. Two models that are both driven, each by a driver of its own, may be alike: SSH's connection
    /// is WSL's with another Reconnect now, and the product is held to both.
    /// </summary>
    [Fact]
    public void NoModel_IsACopyOfAnother()
    {
        const double copy = 0.7;
        var models = s_folders.SelectMany(folder => Directory.GetFiles(At(folder), "*.kdl").Select(f =>
        {
            var text = Read(f);
            return (Path: $"{folder}/{Path.GetFileName(f)}", Driven: !folder.EndsWith("/checked", StringComparison.Ordinal),
                Fixture: FixtureOfModel().Match(text).Groups[1].Value, Lines: Statements(text));
        })).ToList();
        var copies = from i in Enumerable.Range(0, models.Count)
                     from j in Enumerable.Range(i + 1, models.Count - i - 1)
                     let a = models[i]
                     let b = models[j]
                     where !(a.Driven && b.Driven && a.Fixture != b.Fixture)
                     where Shared(a.Lines, b.Lines) >= copy
                     select $"{a.Path} and {b.Path}";
        var found = copies.ToList();
        Assert.True(found.Count == 0, "These models are nearly the same text. Keep one and say what the other changes in a variant of it: "
            + "variant \"unprotected\" expect=\"<the rule that must break>\" { ... } (tests/Statewalk/README.md). " + string.Join("; ", found));
    }

    /// <summary>The model's own statements, each with how often it stands there; comments, lone braces and its variants left out.</summary>
    private static Dictionary<string, int> Statements(string model) => model.Split('\n').Select(l => l.Trim())
        .TakeWhile(l => !Variant().IsMatch(l))
        .Where(l => l.Length > 0 && l is not ("{" or "}") && !l.StartsWith("//", StringComparison.Ordinal))
        .GroupBy(l => l, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    /// <summary>How much of the shorter model stands in the other one too.</summary>
    private static double Shared(Dictionary<string, int> a, Dictionary<string, int> b)
    {
        var shorter = Math.Min(a.Values.Sum(), b.Values.Sum());
        return shorter == 0 ? 0 : (double)a.Sum(l => Math.Min(l.Value, b.GetValueOrDefault(l.Key))) / shorter;
    }

    [Fact]
    public void EveryFolderOfModels_IsInBothTiers_AndHasPages()
    {
        var tiers = Read(At("testwalk.kdl"));
        var pages = Read(At("scripts/state-docs.ps1"));
        Assert.All(s_folders, folder =>
        {
            foreach (var kind in new[] { "check", "tlc" })
                Assert.True(tiers.Contains($"statewalk \"{kind}\" \"{folder}/*.kdl\"", StringComparison.Ordinal), $"testwalk.kdl has no `statewalk \"{kind}\"` over {folder}, so the models there are not checked.");
            Assert.True(pages.Contains($"'{folder}'", StringComparison.Ordinal), $"scripts/state-docs.ps1 does not name {folder}, so the models there have no pages.");
        });
    }

    [Fact]
    public void TheReadme_ListsNoModelAndNoDriver()
    {
        var names = Directory.GetFiles(At(Models), "*.kdl", SearchOption.AllDirectories)
            .SelectMany(f => new[] { Path.GetFileNameWithoutExtension(f)!, FixtureOfModel().Match(Read(f)).Groups[1].Value }).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        var entries = Read(At("tests/Statewalk/README.md")).Split('\n').Where(l => Regex.Match(l, @"^(?:\| |- )`([\w-]+)`") is { Success: true } m && names.Contains(m.Groups[1].Value));
        Assert.True(!entries.Any(), "tests/Statewalk/README.md lists models or drivers again, which every branch that adds one would edit: say it in the driver's summary. " + string.Join(" / ", entries));
    }

    private static string At(string path) => Path.Combine(s_root, path);

    private static string Read(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
