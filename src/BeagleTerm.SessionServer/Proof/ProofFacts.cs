using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Proof;

/// <summary>One thing that is known, and where from. In a text it is named <c>[F1]</c>, by its place in the list.</summary>
internal sealed record ProofFact(string Text, string Source);

/// <summary>What a text may be written from, and whether each of its claims names a fact it rests on.</summary>
internal static partial class ProofFacts
{
    /// <summary>A summary has room for this many tasks; the newest count.</summary>
    internal const int MostTasks = 60;
    internal const int MostFacts = 200;
    private const int MostReportChars = 6000, MostFactChars = 1000;

    /// <summary>The lines of the facts an agent handed in.</summary>
    internal static IReadOnlyList<ProofFact> OfLines(string facts, string source) =>
        [.. facts.Split('\n').Select(l => l.Trim().TrimStart('-', '*', '#', ' ')).Where(l => l.Length > 2).Take(MostFacts).Select(l => new ProofFact(Cut(l, MostFactChars), source))];

    /// <summary>The finished tasks of a project, each with its report; the commit it was made at is its evidence.</summary>
    /// <param name="ahead">How far the user's clock is ahead of UTC: the days are theirs.</param>
    internal static IReadOnlyList<ProofFact> OfTasks(IEnumerable<ProofRecord> records, Func<ProofRecord, ProofPiece, string?> read, TimeSpan ahead = default) =>
        [.. records.OrderByDescending(r => r.FinishedAt).Take(MostTasks).Select(r =>
        {
            var report = r.Piece(ProofKinds.Report) is { GoneAt: null } piece ? piece : null;
            var text = new StringBuilder($"Task \"{r.Title}\", finished {(r.FinishedAt is { } at ? Day(at + ahead) : "")}.");
            foreach (var p in r.Pieces) text.Append($" Its {ProofKinds.Name(p.Kind)} shows: {p.Shows}.");
            if (r.Missing.Count > 0) text.Append($" Not handed in: {string.Join(", ", r.Missing.Select(ProofKinds.Name))}.");
            if (report is not null && read(r, report) is { } page) text.Append($" Its report says: {Cut(PlainText(page), MostReportChars)}");
            return new ProofFact(text.ToString(), $"{r.Title} ({r.ItemId}{((report ?? r.Pieces.FirstOrDefault())?.Commit is { } commit ? $", commit {commit[..Math.Min(10, commit.Length)]}" : "")})");
        })];

    /// <summary>A day as the writing model is told it, in ISO 8601: no person reads it.</summary>
    internal static string Day(DateTime at) => DateOnly.FromDateTime(at).ToString("O", CultureInfo.InvariantCulture);

    internal static string Listed(IReadOnlyList<ProofFact> facts) => string.Join('\n', facts.Select((f, i) => $"F{i + 1}: {f.Text}"));

    /// <summary>The list a reader checks the text with, put below it.</summary>
    internal static string Evidence(IReadOnlyList<ProofFact> facts, string text)
    {
        var used = Mark().Matches(text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Distinct().Where(n => n >= 1 && n <= facts.Count).Order();
        return "\n\n## Evidence\n\n" + string.Join('\n', used.Select(n => $"- [F{n}] {Cut(facts[n - 1].Text, 300)} Source: {facts[n - 1].Source}"));
    }

    /// <summary>What can be told without a model: a mark that names no fact, and a paragraph that names none.</summary>
    internal static IReadOnlyList<string> Unsupported(string text, int facts)
    {
        var wrong = Mark().Matches(text).Where(m => !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > facts)
            .Select(m => $"{m.Value} names no fact.").Distinct();
        var bare = text.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !p.StartsWith('#') && p.Any(char.IsLetter) && !Mark().IsMatch(p)).Select(p => $"This part names no fact it rests on: \"{Cut(p, 80)}\"");
        return [.. wrong.Concat(bare).Take(10)];
    }

    internal static string PlainText(string html) =>
        Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(Unseen().Replace(html, " "), " ")), " ").Trim();

    private static string Cut(string text, int most) => text.Length <= most ? text : text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)] + "…";

    [GeneratedRegex(@"\[F(\d{1,9})\]", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex Mark();
    [GeneratedRegex(@"<(script|style|svg|head)\b.*?</\1\s*>|<!--.*?-->", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 5000)]
    private static partial Regex Unseen();
    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex Tags();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex Spaces();
}
