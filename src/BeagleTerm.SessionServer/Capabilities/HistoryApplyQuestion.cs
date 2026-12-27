using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell.Git;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// What the user reads before an agent's proposal is applied. Allow covers exactly what is written here, so the messages
/// and the conflict answers are there in full, and a result that does not fit is not asked about at all.
/// </summary>
internal static class HistoryApplyQuestion
{
    /// <summary>Under what a surface can carry (<c>SurfaceStore.MaxPayloadBytes</c>), with room for the words around it.</summary>
    internal const int MaxBytes = 56 * 1024;
    /// <summary>Files are named up to here and counted after it: the view shows them all.</summary>
    internal const int MaxFiles = 30;

    /// <param name="ownDraft">The user has a draft of their own for this branch.</param>
    /// <returns>Null when it is too long to be shown in full.</returns>
    public static (string Title, string Detail)? For(HistoryProposal proposal, HistoryPreview p, string? terminal, bool ownDraft)
    {
        var rows = p.Rows.ToDictionary(r => r.Hash, StringComparer.Ordinal);
        var after = HistoryTryResult.From(p).Steps!;
        var kept = after.SelectMany(s => s).ToHashSet(StringComparer.Ordinal);
        var messages = p.Messages.ToDictionary(m => m.Hash, m => m.Text, StringComparer.Ordinal);
        var severalAuthors = p.Rows.Select(r => r.Author).Distinct(StringComparer.Ordinal).Count() > 1;
        var text = new StringBuilder();

        text.Append(terminal is null ? "This terminal" : $"The terminal \"{UserConsent.Clean(terminal)}\"")
            .Append(" wants to rewrite the branch below, as proposed:\n\n")
            .Append(Fenced($"{p.Branch}: {proposal.Summary.Title}")).Append('\n')
            .Append($"**{Count(p.CommitCount, "commit")} become{(p.CommitCount == 1 ? "s" : "")} {after.Count}.** ")
            .Append(p.FileCount == 0 ? "Final files: the same.\n\n" : $"Final files: {Count(p.FileCount, "file")} different.\n\n");
        if (p.NewOnBase > 0)
            text.Append($"The branch moves onto the newest commits of its base ({Count(p.NewOnBase, "commit")} it does not have yet):\n\n")
                .Append(Fenced(p.Onto!)).Append('\n');
        var shared = p.Rows.Count(r => r.OnRemote && r.Outcome != HistoryRowOutcome.Same);
        if (shared > 0)
            text.Append($"**{Count(shared, "commit")} of these {(shared == 1 ? "is" : "are")} already on a remote.** Others may have built on ")
                .Append("them, and the branch can then only be pushed with force.\n\n");
        if (ownDraft)
            text.Append("You have a draft of your own for this branch. It is kept, but its commits will no longer be on the branch.\n\n");

        text.Append("The commits afterwards, oldest first:\n\n");
        var list = new StringBuilder();
        foreach (var step in after)
        {
            var first = rows[step[0]];
            var unchanged = step.Count == 1 && first.Outcome == HistoryRowOutcome.Same;
            list.Append(unchanged ? first.Subject : (messages.GetValueOrDefault(first.Hash) ?? first.Message).TrimEnd()).Append('\n');
            if (severalAuthors) list.Append($"    by {first.Author}\n");
            if (unchanged) list.Append("    not changed\n");
            foreach (var hash in step.Count > 1 || messages.ContainsKey(first.Hash) ? step : [])
                list.Append($"    from {hash[..7]} {rows[hash].Subject}\n");
            list.Append('\n');
        }
        text.Append(Fenced(list.ToString().TrimEnd())).Append('\n');

        var gone = p.Rows.Where(r => !kept.Contains(r.Hash)).ToList();
        if (gone.Count > 0)
            text.Append("Left out:\n\n").Append(Fenced(string.Join('\n', gone.Select(r => $"{r.Hash[..7]} {r.Subject} ({Why(r)})")))).Append('\n');

        if (p.Files is { Count: > 0 } files)
        {
            var more = p.FileCount - Math.Min(files.Count, MaxFiles);
            text.Append("Files that end up different:\n\n")
                .Append(Fenced(string.Join('\n', files.Take(MaxFiles).Select(f => $"{f.Status} {f.Path}")) + (more > 0 ? $"\nand {more} more" : ""))).Append('\n');
        }

        foreach (var row in p.Rows)
            foreach (var answer in row.Answered)
            {
                text.Append("A conflict the proposal answers:\n\n").Append(Fenced($"{answer.Path}, in {row.Hash[..7]} {row.Subject}")).Append('\n');
                if (answer.Take == HistoryAnswer.Written)
                    text.Append("with this file:\n\n").Append(Fenced(p.Answers.First(a => (a with { Text = null }) == answer).Text ?? "")).Append('\n');
                else
                    text.Append(answer.Take == HistoryAnswer.Below ? "with the file as it was before this commit.\n\n" : "with this commit's file.\n\n");
            }
        text.Append("The commits you have now stay in a restore point, so you can go back.");

        var detail = text.ToString();
        return JsonSerializer.SerializeToUtf8Bytes(detail).Length > MaxBytes ? null
            : ($"Apply the proposed history to {UserConsent.Clean(p.Branch ?? "?")}?", detail);
    }

    private static string Why(HistoryPreviewRow row) => row.Outcome switch
    {
        HistoryRowOutcome.Dropped => "dropped",
        HistoryRowOutcome.AlreadyThere when row.Answered.Count == 0 => "already in the base",
        _ => "nothing left of it",
    };

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    /// <summary>Text from a commit or an agent, which can neither end the block nor hide a character in it.</summary>
    internal static string Fenced(string text)
    {
        var shown = new StringBuilder(text.Length);
        int run = 0, longest = 0;
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
            shown.Append(c is not ('\n' or '\t') && (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) ? '\uFFFD' : c);
        }
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}text\n{shown}\n{fence}\n";
    }
}
