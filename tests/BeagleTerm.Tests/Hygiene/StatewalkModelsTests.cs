using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// The state models under tests/Statewalk/models are found by looking in the folder, and so are their drivers and
/// variants. Nothing lists them, so branches that each add one merge; this fails when one is there and would not be run,
/// checked or shown: a driven model without a driver (or a driver without a model), a model that no variant names, a
/// folder of models that no tier names. That each variant really fails its check is the models-tlc tier's to hold
/// (scripts/state-docs.ps1 -Check).
/// </summary>
public partial class StatewalkModelsTests
{
    private const string Models = "tests/Statewalk/models";
    private static readonly string s_root = RepoRoot();

    [GeneratedRegex(@"^fixture ""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex FixtureOfModel();

    [GeneratedRegex(@"^\s*public const string Fixture = ""([^""]+)"";", RegexOptions.Multiline)]
    private static partial Regex FixtureOfDriver();

    [GeneratedRegex(@"^export const fixture = '([^']+)'", RegexOptions.Multiline)]
    private static partial Regex FixtureOfScenario();

    [GeneratedRegex(@"\A// UNPROTECTED VARIANT of (?:\.\./)?([\w-]+)\.kdl", RegexOptions.IgnoreCase)]
    private static partial Regex VariantOf();

    /// <summary>Every folder of models, as the repository spells it; the variants are beside them, not models.</summary>
    private static readonly string[] s_folders = Directory.GetDirectories(At(Models), "*", SearchOption.AllDirectories).Prepend(At(Models))
        .Where(d => Path.GetFileName(d) != "unprotected" && Directory.EnumerateFiles(d, "*.kdl").Any())
        .Select(d => Path.GetRelativePath(s_root, d).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void EveryModelTheDaemonDriverRuns_HasOneDriver_AndEveryDriverAModel()
    {
        var models = Directory.GetFiles(At(Models), "*.kdl").Select(f => (Name: Path.GetFileName(f), Fixture: FixtureOfModel().Match(Read(f)).Groups[1].Value)).ToList();
        var drivers = Directory.GetFiles(At("tests/Statewalk/Driver"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f => FixtureOfDriver().Matches(Read(f)).Select(m => m.Groups[1].Value)).ToList();
        Assert.NotEmpty(models);
        Assert.All(models, m => Assert.True(m.Fixture.Length > 0, $"{Models}/{m.Name} names no fixture, so nothing would drive it."));
        Assert.All(models, m => Assert.True(drivers.Contains(m.Fixture),
            $"{Models}/{m.Name} names the fixture '{m.Fixture}', and no driver has `public const string Fixture = \"{m.Fixture}\"` (tests/Statewalk/Driver)."));
        Assert.All(drivers, d => Assert.True(models.Any(m => m.Fixture == d), $"a driver names the fixture '{d}', and no model in {Models} does."));
        Assert.Equal(drivers.Distinct(StringComparer.Ordinal).Count(), drivers.Count);
    }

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
    public void EveryModel_HasAVariantWithoutItsProtection()
    {
        Assert.NotEmpty(s_folders);
        Assert.All(s_folders, folder =>
        {
            var beside = At($"{folder}/unprotected");
            var shown = (Directory.Exists(beside) ? Directory.GetFiles(beside, "*.kdl") : []).Select(f => VariantOf().Match(Read(f)).Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            Assert.All(Directory.GetFiles(At(folder), "*.kdl").Select(f => Path.GetFileNameWithoutExtension(f)!), m => Assert.True(shown.Contains(m),
                $"{folder}/{m}.kdl has no variant in {folder}/unprotected: nothing shows that its rules can fail. Copy it there without its protection, with a first line \"// UNPROTECTED VARIANT of ../{m}.kdl, for evidence only: ...\"."));
        });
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
