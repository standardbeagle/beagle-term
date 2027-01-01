using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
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
public class ScreenPatternTests
{
    /// <summary>How each read before it was bounded, where that is not only "(?>" taken out.</summary>
    private static readonly Dictionary<string, string> Unbounded = new()
    {
        ["SubagentRow"] = @"^\s*[◯○◌]\s+(\S+)(?:\s\(\+(\d+)\))?(?:\s{2,}(\S.*?))?\s*$",
        ["FirstChoiceYes"] = @"^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b",
        ["CodexChoice"] = @"\bYes, proceed\b|\(y\)\s*$|^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b",
        ["GeminiChoice"] = @"\bAllow (?:once|always|for this session)\b|^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b",
    };

    /// <summary>A row each pattern is there for. The blanks in it vary, and it stands alone or among <see cref="Pieces"/>.</summary>
    private static readonly string[] Rows =
    [
        "◯ general-purpose (+3)  waiting on 2 shells   32m", " ○ Explore  reading the notes", "waiting on two shells", "✻ Cooked for 2m", "❯ hello",
        "⏺ Done with it.", "────────────", "✻ Cooking… (12s · esc to interrupt)", "(esc to cancel, 12s)", "2 background agents", "1 shell · 3 monitors", "4 background tasks",
        "Do you want to proceed?", "Would you like to proceed?", "Allow execution of: 'x'?", "│ ❯ 1. Yes", " 1. Yes, and more", "› Yes, proceed (y)", "● Allow once",
        "│ ☐ Which one do you want? │", "Which one?", "Enter to select · ↑/↓ to navigate · Esc to cancel", "↑/↓ to navigate · Esc to cancel",
        "❯ Looks good — save it\n  Discard and exit", "Discard and exit\n ↑ 7 more lines\n enter to confirm · esc to cancel\n",
        "Discard and exit\nenter to confirm · esc to cancel",
        "Proceed? [Y/n] ", "password for me: ", "Enter the verification code (6 digits): ", "Press any key to continue . . .",
        "Password: ●●●●", "ANTHROPIC_API_KEY", "Your PIN", "Welcome to Claude Code", "1.2k tokens used", "see ~/code/app", "in /usr/key/x",
        "⬝⬝■■ esc interrupt", "△ Permission required", "Allow once  Allow always  Reject  enter confirm", "┃ tea or coffee?",
        "↑↓ select  enter submit  esc dismiss", "This session belongs to another account", "▔▔▔▔▔▔▔▔▔▔",
    ];

    /// <summary>What the screens below are made of: every word and mark a pattern looks for, and what may stand between them.</summary>
    private static readonly string[] Pieces =
    [
        " ", " ", "  ", "   ", "\t", "\n", "\n", "a", "x y", "7", "12s", "1.", "1. ", "Yes", ":", "?", "?\n", ".", "(", ")", "\u00a0", "é", "ſ", "K",
        "│", "|", "❯", ">", "›", "●", "⏺", "◯", "○", "☐", "✔", "✻", "·", "▌", "────────", "━━━━━━━━", "───",
        "esc to interrupt", "Esc to Interrupt", "(esc to cancel, 12s)", "2 agents", "1 background agent", "7 shells", "2 monitors", "9 background tasks",
        "waiting on ", "Do you want to ", "Would you like to ", "Allow execution", "Apply this change", "Allow once", "Allow always", "Yes, proceed", "(y)",
        "Enter to select", "Enter to confirm", "Looks good — save it\n", "Discard and exit\n", "to navigate", "Esc to cancel", "general-purpose", " (+3)",
        "[Y/n]", "(yes/no/[fingerprint])", "y/n", "password", " for me", "Passphrase", "verification code", "token", "Press any key", " to continue", " . . .",
        "api-key", "Claude Code", "7k tokens", " ~/", "C:\\", "/", "*", "•",
        "┃", "△ ", "esc interrupt", "enter confirm", "enter submit", "esc dismiss",
    ];

    /// <summary>Enough that each of <see cref="Rows"/> comes up: a row added there makes the others rarer.</summary>
    private const int Screens = 12_000;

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
        // Nor does any table or rule hold one built another way.
        var held = new List<Regex>();
        foreach (var field in typeof(ActivityClassifier).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            Collect(field.GetValue(null), held);
        Assert.True(held.Count > 10, $"only {held.Count} patterns found in tables: the walk no longer reaches them");
        Assert.All(held, r => Assert.Contains(Patterns, p => ReferenceEquals(p.Pattern, r)));

        static void Collect(object? value, List<Regex> into)
        {
            switch (value)
            {
                case Regex r: into.Add(r); break;
                case null or string: break;
                case IEnumerable many: foreach (var item in many) Collect(item, into); break;
                case ITuple tuple: for (var i = 0; i < tuple.Length; i++) Collect(tuple[i], into); break;
                default:
                    var type = value.GetType();
                    // KeyValuePair and the classifier's own records; anything else holds no pattern.
                    if (type.Assembly == typeof(ActivityClassifier).Assembly || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                        foreach (var p in type.GetProperties().Where(p => p.GetIndexParameters().Length == 0 && !p.GetMethod!.IsStatic))
                            Collect(p.GetValue(value), into);
                    break;
            }
        }
    }

    /// <summary>The one answer that changed: the words of a footer may be 80 characters apart, not any number.</summary>
    [Theory]
    [InlineData(80, true)]
    [InlineData(81, false)]
    public void AFootersWords_MayBeEightyCharactersApart(int gap, bool found) =>
        Assert.Equal(found, Named("DialogFooter").IsMatch("to navigate" + new string(' ', gap) + "Esc to cancel"));

    /// <summary>What bounds a pattern changes no answer: on random screens it finds what the linear-time engine finds without it.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void APattern_FindsWhatTheLinearTimeEngineFinds(string name)
    {
        var pattern = Named(name);
        var reference = new Regex(WithoutBound(name), pattern.Options | RegexOptions.NonBacktracking);
        var random = new Random(20261225);
        var found = new int[pattern.GetGroupNumbers().Length];
        for (var i = 0; i < Screens; i++)
        {
            var screen = new StringBuilder();
            if (i % 2 == 0) AppendRow(screen, random);
            if (i % 4 != 0) for (var n = random.Next(1, 9); n > 0; n--) screen.Append(Pieces[random.Next(Pieces.Length)]);
            var text = screen.ToString();
            var expected = Said(reference, text);
            Assert.True(expected == Said(pattern, text), $"{name} on <{text}>: {expected} / {Said(pattern, text)}");
            foreach (Match m in pattern.Matches(text))
                for (var g = 0; g < found.Length; g++) if (m.Groups[g].Success) found[g]++;
        }
        Assert.All(found, (n, g) => Assert.True(n >= 10, $"{name}: group {g} matched {n} times in {Screens} screens"));

        static void AppendRow(StringBuilder screen, Random random)
        {
            foreach (var c in Rows[random.Next(Rows.Length)])
                screen.Append(c != ' ' ? c.ToString() : random.Next(20) switch { 0 => "", 1 => "\t", 2 => "   ", 3 => "  ", _ => " " });
        }

        static string Said(Regex regex, string text) => string.Join(" ", regex.Matches(text)
            .Select(m => string.Join(",", m.Groups.Values.Select(g => g.Success ? $"{g.Index}+{g.Length}" : "-"))));
    }

    /// <summary>
    /// What reads a clock: a pattern with a time limit, or a stopwatch. Alone, after everything else, because a busy machine
    /// runs the limit out. The rest of the class measures no time and runs beside the others: the serial tail is the part of
    /// the gate no core count shortens.
    /// </summary>
    [Collection("TimingSensitive")]
    public sealed class Timed
    {
        /// <summary>A screen eight times the most the daemon reads, made to be gone over again and again, is read in one go.</summary>
        [Theory]
        [MemberData(nameof(Names), MemberType = typeof(ScreenPatternTests))]
        public void AHostileScreen_CostsWhatItsLengthCosts(string name)
        {
            var pattern = Limited(Named(name).ToString(), Named(name).Options);
            foreach (var screen in HostileScreens()) pattern.Count(screen);
        }

        /// <summary>The screens are hostile: on one of them each of these takes many times as long without what bounds it.</summary>
        [Theory]
        [InlineData("FirstChoiceYes")]
        [InlineData("QuestionRow")]
        [InlineData("SubagentRow")]
        public void WithoutItsBound_AHostileScreenIsGoneOverAgainAndAgain(string name)
        {
            var bounded = Limited(Named(name).ToString(), Named(name).Options);
            // Cut off early: it has then taken at least this long, which is all the comparison needs.
            var unbounded = Limited(WithoutBound(name), Named(name).Options, TimeSpan.FromMilliseconds(500));
            Took(bounded, "x"); Took(unbounded, "x"); // compiled before they are timed
            var worst = 0.0;
            foreach (var screen in HostileScreens())
            {
                var without = Took(unbounded, screen);
                if (without < 20) continue;
                worst = Math.Max(worst, without / Math.Max(0.1, Enumerable.Range(0, 3).Min(_ => Took(bounded, screen))));
                if (worst > 10) return;
            }
            Assert.Fail($"{name}: at most {worst:F1} times as long");

            static double Took(Regex pattern, string screen)
            {
                var clock = Stopwatch.StartNew();
                try { pattern.Count(screen); } catch (RegexMatchTimeoutException) { }
                return clock.Elapsed.TotalMilliseconds;
            }
        }

        private static Regex Limited(string pattern, RegexOptions options, TimeSpan? limit = null) =>
            new(pattern, options | RegexOptions.Compiled, limit ?? TimeSpan.FromSeconds(3));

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
}
