using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The patterns <see cref="ActivityClassifier"/> reads a screen with. They have no time limit (a busy machine ran one out
/// before the pattern had read anything, and a question waiting on the user read as unknown), so what a hostile screen can
/// cost is a property of each pattern, held here. They are not run on the linear-time engine, which would hold it by
/// itself: its tables were 22 MB of every daemon.
/// </summary>
[Collection("TimingSensitive")]
public class ScreenPatternTests
{
    /// <summary>How each reads without what bounds it (an atomic group, a limited gap), where that is not only "(?>".</summary>
    private static readonly Dictionary<string, string> Unbounded = new()
    {
        ["SubagentRow"] = @"^\s*[◯○◌]\s+(\S+)(?:\s\(\+(\d+)\))?(?:\s{2,}(\S.*?))?\s*$",
        ["DialogFooter"] = @"\bEnter to (?:select|confirm)\b|\bto navigate\b[^\n]*\bEsc to cancel\b",
    };

    /// <summary>What the screens below are made of: every word and mark a pattern looks for, and what may stand between them.</summary>
    private static readonly string[] Pieces =
    [
        " ", " ", "  ", "   ", "\t", "\n", "\n", "a", "x y", "7", "12s", "1.", "1. ", "Yes", ":", "?", "?\n", ".", "(", ")", "\u00a0", "é", "ſ", "K",
        "│", "|", "❯", ">", "›", "●", "⏺", "◯", "○", "☐", "✔", "✻", "·", "▌", "────────", "━━━━━━━━", "───",
        "esc to interrupt", "Esc to Interrupt", "(esc to cancel, 12s)", "2 agents", "1 background agent", "7 shells", "2 monitors", "9 background tasks",
        "waiting on ", "Do you want to ", "Would you like to ", "Allow execution", "Apply this change", "Allow once", "Allow always", "Yes, proceed", "(y)",
        "Enter to select", "to navigate", "Esc to cancel", "general-purpose", " (+3)",
        "[Y/n]", "(yes/no/[fingerprint])", "y/n", "password", " for me", "Passphrase", "verification code", "token", "Press any key", " to continue", " . . .",
    ];

    private static IReadOnlyList<(string Name, Regex Pattern)> Patterns { get; } =
        [.. typeof(ActivityClassifier).GetProperties(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(p => p.PropertyType == typeof(Regex)).Select(p => (p.Name, (Regex)p.GetValue(null)!))];

    public static TheoryData<string> Names => [.. Patterns.Select(p => p.Name)];

    private static Regex Named(string name) => Patterns.Single(p => p.Name == name).Pattern;

    private static string WithoutBound(string name) =>
        Unbounded.GetValueOrDefault(name) ?? Named(name).ToString().Replace("(?>", "(?:");

    [Fact]
    public void EveryPattern_IsBuiltWithTheProgram_AndHasNoTimeLimit()
    {
        Assert.True(Patterns.Count > 20, $"only {Patterns.Count} patterns found");
        Assert.All(Patterns, p =>
        {
            Assert.NotEqual(typeof(Regex), p.Pattern.GetType());
            Assert.Equal(Regex.InfiniteMatchTimeout, p.Pattern.MatchTimeout);
        });
        // One built any other way would not be among them.
        Assert.DoesNotContain(typeof(ActivityClassifier).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public),
            f => f.FieldType == typeof(Regex));
    }

    /// <summary>What bounds a pattern changes no answer: on random screens it finds what the linear-time engine finds without it.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void APattern_FindsWhatTheLinearTimeEngineFinds(string name)
    {
        var pattern = Named(name);
        var reference = new Regex(WithoutBound(name), pattern.Options | RegexOptions.NonBacktracking);
        var random = new Random(20261225);
        var found = 0;
        for (var i = 0; i < 6000; i++)
        {
            var screen = new StringBuilder();
            for (var n = random.Next(1, 9); n > 0; n--) screen.Append(Pieces[random.Next(Pieces.Length)]);
            var text = screen.ToString();
            var expected = Said(reference, text);
            Assert.True(expected == Said(pattern, text), $"{name} on <{text}>: {expected} / {Said(pattern, text)}");
            if (expected.Length > 0) found++;
        }
        Assert.True(found > 0, $"{name} matched nothing in 6000 screens");

        static string Said(Regex regex, string text) => string.Join(" ", regex.Matches(text)
            .Select(m => string.Join(",", m.Groups.Values.Select(g => g.Success ? $"{g.Index}+{g.Length}" : "-"))));
    }

    /// <summary>A screen eight times the most the daemon reads, made to be gone over again and again, is read in one go.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void AHostileScreen_CostsWhatItsLengthCosts(string name)
    {
        var pattern = Limited(Named(name).ToString(), Named(name).Options);
        foreach (var screen in HostileScreens()) pattern.Count(screen);
    }

    [Theory]
    [InlineData("FirstChoiceYes")]
    [InlineData("QuestionRow")]
    [InlineData("SubagentRow")]
    public void WithoutItsBound_AHostileScreenIsGoneOverAgainAndAgain(string name)
    {
        var pattern = Limited(WithoutBound(name), Named(name).Options);
        Assert.Throws<RegexMatchTimeoutException>(() => { foreach (var screen in HostileScreens()) pattern.Count(screen); });
    }

    private static Regex Limited(string pattern, RegexOptions options) =>
        new(pattern, options | RegexOptions.Compiled, TimeSpan.FromSeconds(3));

    private static IEnumerable<string> HostileScreens()
    {
        const int length = 8 * ActivityClassifier.ScreenCharsRead;
        string Of(string unit) => new StringBuilder().Insert(0, unit, length / unit.Length).ToString();
        foreach (var run in new[] { Of(" "), Of("\t"), Of("\n"), Of(" \n"), Of("7"), Of("a"), Of("─") })
        {
            yield return run;
            yield return run + "x";
            yield return "│" + run + "x";
            yield return "◯ a" + run + "x" + run + "x";
        }
        foreach (var piece in Pieces.Distinct())
        {
            yield return Of(piece);
            yield return Of(piece + " ") + "x";
            yield return piece + Of(" ") + "x";
        }
    }
}
