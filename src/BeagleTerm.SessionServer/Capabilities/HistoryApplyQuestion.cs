using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell.Git;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// What the user reads before an agent's proposal is applied. Allow covers exactly what is written here, so the messages
/// and the conflict answers are there in full, and a result that does not fit is not asked about at all. Everything that
/// somebody else wrote is in a code block, and nothing that BeagleTerm says is in a block together with a message.
/// </summary>
internal static class HistoryApplyQuestion
{
    /// <summary>Under what a surface can carry (<c>SurfaceStore.MaxPayloadBytes</c>), with room for the words around it.</summary>
    internal const int MaxBytes = 56 * 1024;
    /// <summary>Files are named up to here and counted after it: the view shows them all.</summary>
    internal const int MaxFiles = 30;
    private const int MaxTitleBranch = 80;

    /// <summary>The other branches that Allow moves too.</summary>
    public static IEnumerable<HistoryStackBranch> Along(HistoryPreview p) => (p.Stack ?? []).Where(b => b.Moves);

    /// <param name="folder">The worktree: an agent can name any on this host.</param>
    /// <param name="result">The commits Apply would make.</param>
    /// <param name="ownDraft">The user has a draft of their own for this branch.</param>
    /// <returns>Null when it is too long to be shown in full.</returns>
    public static (string Title, string Detail)? For(string folder, HistoryProposal proposal, HistoryPreview p, HistoryResult result, string? terminal, bool ownDraft)
    {
        var rows = p.Rows.ToDictionary(r => r.Hash, StringComparer.Ordinal);
        var same = p.Rows.Where(r => r.Outcome == HistoryRowOutcome.Same).ToList();
        var after = same.Count + result.Commits.Count;
        var text = new StringBuilder();

        text.Append("An agent wants to rewrite a branch, as it proposed:\n\n")
            .Append(Whose(folder, proposal, p, terminal)).Append('\n')
            .Append($"**{Count(p.CommitCount, "commit")} become{(p.CommitCount == 1 ? "s" : "")} {after}.** ")
            .Append(p.FileCount == 0 ? "Final files: the same.\n\n" : $"Final files: {Count(p.FileCount, "file")} different.\n\n");
        if (p.NewOnBase > 0)
            text.Append($"The branch moves onto the newest commits of its base ({Count(p.NewOnBase, "commit")} it does not have yet):\n\n")
                .Append(Fenced("base", Line(p.Onto!))).Append('\n');
        var shared = p.Rows.Count(r => r.OnRemote && r.Outcome != HistoryRowOutcome.Same);
        if (shared > 0)
            text.Append($"**{Count(shared, "commit")} of these {(shared == 1 ? "is" : "are")} already on a remote.** Others may have built on ")
                .Append("them, and the branch can then only be pushed with force.\n\n");
        if (ownDraft)
            text.Append("You have a draft of your own for this branch. It is kept, but its commits will no longer be on the branch.\n\n");

        if (same.Count > 0)
            text.Append($"{Count(same.Count, "commit")} not changed:\n\n").Append(Fenced("commits", string.Join('\n', same.Select(Named)))).Append('\n');
        for (var i = 0; i < result.Commits.Count; i++)
        {
            var commit = result.Commits[i];
            var from = commit.From.Select(hash => Named(rows[hash]) + (rows[hash].Author == commit.Author ? "" : $" (by {Line(rows[hash].Author)})"));
            text.Append($"**New commit {same.Count + i + 1} of {after}**\n\n").Append(Fenced("message", commit.Message.TrimEnd()))
                .Append("\nIts author, and what it is made from:\n\n")
                .Append(Fenced("commits", $"{Line(commit.Author)} <{Line(commit.Email)}>\n{string.Join('\n', from)}")).Append('\n');
        }
        if (result.Commits.Any(c => c.Reworded))
            text.Append("If this repository has a commit-msg hook, it runs on the changed messages and may still edit them.\n\n");

        var kept = result.Commits.SelectMany(c => c.From).ToHashSet(StringComparer.Ordinal);
        var gone = p.Rows.Where(r => r.Outcome != HistoryRowOutcome.Same && !kept.Contains(r.Hash)).ToList();
        if (gone.Count > 0)
            text.Append("**Left out:**\n\n").Append(Fenced("commits", string.Join('\n', gone.Select(r => $"{Why(r)}: {Named(r)}")))).Append('\n');

        if (p.Files is { Count: > 0 } files)
        {
            var more = p.FileCount - Math.Min(files.Count, MaxFiles);
            text.Append("Files that end up different:\n\n")
                .Append(Fenced("files", string.Join('\n', files.Take(MaxFiles).Select(f => $"{f.Status} {Line(f.Path)}"))))
                .Append(more > 0 ? $"\n**And {more} more**, which the history view lists.\n\n" : "\n");
        }

        foreach (var row in p.Rows)
            foreach (var answer in row.Answered)
            {
                text.Append("A conflict the proposal answers, by file and commit:\n\n").Append(Fenced("conflict", $"{Line(answer.Path)}\n{Named(row)}")).Append('\n');
                if (answer.Take == HistoryAnswer.Written)
                    text.Append("The file becomes:\n\n").Append(Fenced("file", p.Answers.First(a => (a with { Text = null }) == answer).Text ?? "")).Append('\n');
                else
                    text.Append((answer.Take == HistoryAnswer.Below ? answer.BelowHash : answer.CommitHash) is null ? "**The file is removed.**\n\n"
                        : answer.Take == HistoryAnswer.Below ? "The file stays as it was before this commit.\n\n" : "The file becomes the one of this commit.\n\n");
            }
        var stays = (p.Stack ?? []).Where(b => !b.Moves).ToList();
        if (Along(p).Any())
            text.Append("**Other branches move along**, each to the new version of its commit:\n\n")
                .Append(Fenced("branches", string.Join('\n', Along(p).Select(b => Line(b.Name) + Becomes(b))))).Append('\n');
        if (stays.Count > 0)
            text.Append("Other branches that stay on the earlier commits:\n\n")
                .Append(Fenced("branches", string.Join('\n', stays.Select(b => Line(b.Name) + (b.Elsewhere ? " (open in another worktree)" : ""))))).Append('\n');
        text.Append("The commits you have now stay in a restore point, so you can go back.");

        var detail = text.ToString();
        if (JsonSerializer.SerializeToUtf8Bytes(detail).Length > MaxBytes) return null;
        var branch = Line(p.Branch ?? "?");
        return ($"Apply the proposed history to {(branch.Length > MaxTitleBranch ? branch[..MaxTitleBranch] + "\u2026" : branch)}?", detail);
    }

    /// <summary>What the user reads before an agent's command runs on the commits of its proposal: the commands in full, as a shell gets them.</summary>
    /// <param name="known">So many commits have a result for these commands, and are left out.</param>
    public static (string Title, string Detail) ForTest(string folder, HistoryProposal proposal, HistoryPreview p, HistoryResult result,
        HistoryTests.HistoryTestCommand command, string? terminal, int known)
    {
        var text = new StringBuilder("An agent wants to run a command on every commit of the history it proposed:\n\n")
            .Append(Fenced("command", Line(command.Command))).Append('\n');
        if (command.First is { } first) text.Append("Once before that:\n\n").Append(Fenced("command", Line(first))).Append('\n');
        text.Append(Whose(folder, proposal, p, terminal)).Append('\n');

        string[] commits = [.. result.Kept.Select(c => $"{c.Hash[..7]} {Short(c.Subject)}"),
            .. result.Commits.Select(c => $"new     {Short(c.Message.Split('\n')[0])}")];
        text.Append("The commits, oldest first:\n\n").Append(Fenced("commits", Some(commits))).Append('\n');
        if (known > 0) text.Append($"{Count(known, "commit")} of them {(known == 1 ? "has" : "have")} a result for this already and {(known == 1 ? "is" : "are")} left out.\n\n");
        string[] written = [.. p.Rows.SelectMany(r => r.Answered).Where(a => a.Take == HistoryAnswer.Written).Select(a => Line(a.Path)).Distinct(StringComparer.Ordinal)];
        if (written.Length > 0)
            text.Append("**The agent wrote these files itself**, to answer conflicts. The history view shows what is in them:\n\n")
                .Append(Fenced("files", Some(written))).Append('\n');
        text.Append("The commits are put in a folder of their own, and BeagleTerm leaves your branch and files as they are. The command itself can do ")
            .Append("whatever a command of yours can. You can stop it in the history view of this repository.");
        return ($"Test {Count(p.ResultCommits!.Count - known, "commit")} of a proposed history?", text.ToString());
    }

    private static string Whose(string folder, HistoryProposal proposal, HistoryPreview p, string? terminal) =>
        Fenced("proposal", $"terminal: {Line(terminal ?? "(no name)")}\nfolder:   {Line(folder)}\nbranch:   {Line(p.Branch ?? "?")}\nproposal: {Line(proposal.Summary.Title)}");

    private static string Some(string[] lines) =>
        string.Join('\n', lines.Take(MaxFiles)) + (lines.Length > MaxFiles ? $"\nand {lines.Length - MaxFiles} more" : "");

    private static string Short(string subject) => Line(subject.Length > 120 ? subject[..120] + "\u2026" : subject);

    private static string Becomes(HistoryStackBranch b)
    {
        string[] what = [.. new[]
        {
            b.At is null ? "nothing is left of its commits" : "",
            b.Gains > 0 ? $"gets {Count(b.Gains, "commit")} it does not have now" : "",
            b.Loses > 0 ? $"no longer has {Count(b.Loses, "commit")} it has now" : "",
        }.Where(w => w.Length > 0)];
        return what.Length == 0 ? "" : $" ({string.Join(", ", what)})";
    }

    private static string Named(HistoryPreviewRow row) => $"{row.Hash[..7]} {Line(row.Subject)}";

    private static string Why(HistoryPreviewRow row) => row.Outcome switch
    {
        HistoryRowOutcome.Dropped => "dropped",
        HistoryRowOutcome.AlreadyThere when row.Answered.Count == 0 => "already in the base",
        _ => "nothing left of it",
    };

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    /// <summary>
    /// Text from a commit or an agent, which can neither end the block nor hide a character in it. <paramref name="kind"/>
    /// is the block's label, never "text": a phone draws a text block that looks like <c>tree</c> output as a tree.
    /// </summary>
    internal static string Fenced(string kind, string text)
    {
        text = Visible(text.ReplaceLineEndings("\n"));
        int run = 0, longest = 0;
        foreach (var c in text) longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}{kind}\n{text}\n{fence}\n";
    }

    /// <summary>For what is one line among others: it cannot begin another.</summary>
    private static string Line(string text) => Visible(text.ReplaceLineEndings("\uFFFD"));

    private static string Visible(string text)
    {
        var shown = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            shown.Append((rune.Value is not ('\n' or '\t') && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) || IsBlank(rune.Value) ? Rune.ReplacementChar : rune);
        return shown.ToString();
    }

    /// <summary>Letters and marks that draw nothing: fillers, the empty Braille cell, variation selectors but the two of emoji.</summary>
    private static bool IsBlank(int c) =>
        c is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0 or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0D) or (>= 0xE0100 and <= 0xE01EF);
}
