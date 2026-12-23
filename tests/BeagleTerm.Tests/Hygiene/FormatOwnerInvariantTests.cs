using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace BeagleTerm.Tests.Hygiene;

/// <summary>
/// A date, time or number a person reads is written by one owner per language, in that person's locale, zone and clock:
/// <c>formats.svelte.ts</c> (window), <c>ViewerFormats.cs</c> (.NET), <c>formats.go</c> (bctl). Everything else holds
/// an instant. This finds code that formats one by itself; what is not in <c>tools/lint/format-owner-allowlist.txt</c>
/// fails, and so does an entry that matches nothing, so the list only shrinks.
///
/// <para>A fixed format in a file name, a log line or the wire is right, and its entry says so. A new one there is a
/// new entry on purpose: the line is read once by whoever adds it.</para>
/// <para>Keys are <c>&lt;relpath&gt;::&lt;normalized line&gt;</c>, never a line number.</para>
/// </summary>
public class FormatOwnerInvariantTests
{
    private const string AllowlistRelPath = "tools/lint/format-owner-allowlist.txt";

    private static readonly HashSet<string> Owners = new(StringComparer.Ordinal)
    {
        "src/BeagleTerm.Core/Formatting/ViewerFormats.cs",
        "src/BeagleTerm.Frontend/src/lib/utils/formats.svelte.ts",
        "tools/bctl/formats.go",
    };

    // Code (C#: with its strings, whose interpolation holes are code), and the string contents alone.
    private static readonly Regex Ts = new(
        @"\.toLocale(Date|Time)?String\b|\bIntl\.(DateTimeFormat|NumberFormat|RelativeTimeFormat|DurationFormat|PluralRules|ListFormat|Collator)\b|\.to(UTC|Date|Time)String\b|\.get(UTC)?(Hours|Minutes|Month|Date|FullYear)\(\)",
        RegexOptions.Compiled);
    private static readonly Regex Cs = new(@"\.To(Local|Long|Short)(Time|Date|DateString|TimeString)\(|\bTimeZoneInfo\.Local\b|\bCurrentCulture\b(?!\s*\.\s*CompareInfo)|\.ToString\(""[tTgfMmyY]""|\{[^{}""]*:[tTgMmyY]\}", RegexOptions.Compiled);
    private static readonly Regex CsPattern = new(@"yyyy|\bHH?:mm|\bh:mm|\bddd\b|\bMMM\b", RegexOptions.Compiled);
    private static readonly Regex Go = new(@"\.Local\(\)|\btime\.(Local|Kitchen|ANSIC|UnixDate|RubyDate|DateTime|DateOnly|TimeOnly|RFC(822|850|1123)Z?|Stamp\w*)\b", RegexOptions.Compiled);
    private static readonly Regex GoLayout = new(@"\b2006(-?01|/)|\b0?2/0?1/|\b0?1/0?2/|\b15:04|\b3:04|\bJan _?2\b|\b_?2 Jan\b|\bMon,? (_?2|02|Jan|15|3)\b|^Mon ?$", RegexOptions.Compiled);

    [Fact]
    public void NobodyElseFormatsDatesAndNumbers()
    {
        var root = RepoRoot();
        // The nth time a line stands in one file is a place of its own, or a copy of an allowed line would pass unread.
        var found = Corpus(root)
            .SelectMany(rel => Lines(rel, File.ReadAllText(Path.Combine(root, rel))).Select(l => (Key: $"{rel}::{l.Text}", At: $"{rel}:{l.Line}")))
            .GroupBy(f => f.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(f => f.At).ToList(), StringComparer.Ordinal);

        var allowed = new Dictionary<string, int>(StringComparer.Ordinal);
        var malformed = new List<string>();
        foreach (var line in File.ReadAllLines(Path.Combine(root, AllowlistRelPath)).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var sep = line.IndexOf("  # ", StringComparison.Ordinal);
            if (sep < 0 || string.IsNullOrWhiteSpace(line[(sep + 4)..])) malformed.Add(line);
            else allowed[line[..sep]] = allowed.GetValueOrDefault(line[..sep]) + 1;
        }

        var fresh = found.SelectMany(f => f.Value.Skip(allowed.GetValueOrDefault(f.Key)).Select(at => (f.Key, Value: at)))
            .OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
        var stale = allowed.SelectMany(a => Enumerable.Repeat(a.Key, Math.Max(0, a.Value - (found.TryGetValue(a.Key, out var at) ? at.Count : 0))))
            .Order(StringComparer.Ordinal).ToList();
        if (fresh.Count + stale.Count + malformed.Count == 0) return;

        var sb = new StringBuilder();
        if (fresh.Count > 0)
        {
            sb.AppendLine($"{fresh.Count} place(s) format a date, time or number by themselves. A person's text goes through");
            sb.AppendLine("formats.svelte.ts, ViewerFormats.cs or formats.go, which know their locale, zone and clock.");
            foreach (var f in fresh) sb.AppendLine($"  {f.Value}");
            sb.AppendLine($"For a file name, a log or the wire, add to {AllowlistRelPath}:");
            foreach (var f in fresh) sb.AppendLine($"{f.Key}  # <why no person reads it, or what it waits for>");
        }
        if (stale.Count > 0) sb.AppendLine($"{stale.Count} entr(y/ies) match nothing; delete them:").AppendJoin('\n', stale).AppendLine();
        if (malformed.Count > 0) sb.AppendLine("Entries without a `  # rationale`:").AppendJoin('\n', malformed).AppendLine();
        Assert.Fail(sb.ToString());
    }

    [Theory]
    [InlineData("a.ts", "const s = d.toLocaleTimeString([], { hour: '2-digit' });", true)]
    [InlineData("a.ts", "const s = `at ${d.toLocaleString()}`;", true)]
    [InlineData("a.ts", "const u = s.toLocaleUpperCase(); // d.toLocaleString()", false)]
    [InlineData("a.ts", "const wire = d.toISOString(); const z = Intl.supportedValuesOf('timeZone');", false)]
    [InlineData("A.svelte", "<p>{n.toLocaleString()} lines</p>", true)]
    [InlineData("A.cs", "class A { string S(DateTime t) => $\"at {t:HH:mm}\"; }", true)]
    [InlineData("A.cs", "class A { string S(DateTime t) => t.ToString(\"yyyy-MM-dd\"); }", true)]
    [InlineData("A.cs", "class A { string S(DateTime t) => t.ToString(\"O\"); /* yyyy */ }", false)]
    [InlineData("A.cs", "class A { int C(string a, string b) => string.Compare(a, b, StringComparison.CurrentCulture); }", true)]
    [InlineData("a.go", "package a\nvar s = t.Format(\"Jan 2 15:04\")", true)]
    [InlineData("a.go", "package a\nvar s = t.UTC().Format(time.RFC3339)", false)]
    [InlineData("a.go", "package a\nvar s = t.Format(time.Kitchen)", true)]
    [InlineData("a.go", "package a\nvar s = \"Mon and Tue, since 2006 or so\"", false)]
    [InlineData("a.ts", "const day = d.toDateString();", true)]
    [InlineData("a.ts", "const s = `${d.getHours()}:${m}`;", true)]
    [InlineData("a.ts", "const s = `${MONTHS[d.getMonth()]} ${n}`;", true)]
    [InlineData("A.cs", "class A { string S(DateTime t) => t.ToString(\"t\"); }", true)]
    [InlineData("A.cs", "class A { string S(DateTime t) => $\"at {t:g}\"; }", true)]
    [InlineData("A.cs", "class A { string S(DateTime t) => $\"at {t:H:mm}\"; }", true)]
    [InlineData("A.cs", "class A { string S(Guid g) => $\"{g:N} {g.ToString(\"D\")}\"; }", false)]
    public void Matcher(string file, string source, bool expected) => Assert.Equal(expected, Lines(file, source).Count > 0);

    private static List<(int Line, string Text)> Lines(string rel, string source)
    {
        var s = SourceStrippers.For(rel, source);
        var strings = new string(s.Code.Select((c, i) => s.InString[i] ? c : '\n').ToArray());
        var hits = Path.GetExtension(rel) switch
        {
            ".cs" => Cs.Matches(s.Code).Concat(CsPattern.Matches(strings)),
            ".go" => Go.Matches(s.Skeleton).Concat(GoLayout.Matches(strings)),
            _ => Ts.Matches(s.Skeleton),
        };
        var found = new SortedDictionary<int, string>();
        foreach (var at in hits.Select(m => m.Index))
        {
            var start = s.Code.LastIndexOf('\n', at) + 1;
            if (found.ContainsKey(start)) continue;
            var end = s.Code.IndexOf('\n', at);
            var text = Regex.Replace(s.Code[start..(end < 0 ? s.Code.Length : end)], @"\s+", " ").Trim();
            found[start] = text.Length > 160 ? text[..160].TrimEnd() : text;
        }
        return found.Select(f => (s.Code.AsSpan(0, f.Key).Count('\n') + 1, f.Value)).ToList();
    }

    private static IEnumerable<string> Corpus(string root)
    {
        IEnumerable<string> Walk(string dir, params string[] exts) =>
            Directory.EnumerateFiles(Path.Combine(root, dir), "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
                .Where(rel => exts.Contains(Path.GetExtension(rel)) && !Regex.IsMatch(rel, @"/(node_modules|obj|bin|dist)/|\.(test|spec)\.ts$|_test\.go$"));
        return Walk("src", ".cs").Concat(Walk("src/BeagleTerm.Frontend/src", ".ts", ".svelte")).Concat(Walk("tools/bctl", ".go"))
            .Where(rel => !Owners.Contains(rel)).Order(StringComparer.Ordinal);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir.FullName;
    }
}
