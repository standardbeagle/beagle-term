using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.SessionServer.SmartCd;

/// <summary>
/// Tab completion for <c>cd</c> / <c>z</c> / <c>zi</c> (docs/features/smart-cd.md): the directories the word typed so far
/// means by frecency, ranked ahead of TabExpansion2's own answers, and after those the folders above it could name
/// (<see cref="SmartCdFoldersAbove"/>). Answered from the daemon's
/// <see cref="SmartCdEngine"/>, never from the runspace: it is ready while a command holds the runspace, and it runs
/// beside the native completion rather than behind it. A superseded completion's token cancels it (and its zoxide).
/// </summary>
internal static class SmartCdCompletions
{
    /// <summary>The <see cref="TabCompletionItem.CompletionKind"/> the frontend groups these under.</summary>
    internal const string Kind = "frecency";

    internal const int MaxItems = 8;

    /// <summary>What a completion request is, when it is one for a smart cd's argument.</summary>
    /// <param name="Word">The partial word under the cursor (may be empty).</param>
    /// <param name="Start">Where the word starts: the span the completion replaces.</param>
    internal readonly record struct Request(string Word, int Start, int Length);

    /// <summary>The partial argument of a <c>cd</c> / <c>z</c> / <c>zi</c> at the cursor, or null for anything else.</summary>
    internal static Request? Parse(string input, int cursor)
    {
        if (cursor < 0 || cursor > input.Length) return null;
        var head = input[..cursor];
        if (head.IndexOfAny([';', '|', '&', '\n', '(', '{', '$', '`', '"', '\'']) >= 0) return null;
        var trimmed = head.TrimStart();
        var space = trimmed.IndexOfAny([' ', '\t']);
        if (space < 0) return null; // still typing the command itself
        var command = trimmed[..space];
        if (command is not ("cd" or "z" or "zi")) return null;
        var start = cursor;
        while (start > 0 && !char.IsWhiteSpace(input[start - 1])) start--;
        var word = input[start..cursor];
        // Only the first argument (after `cd -i`, the second), and only a word: a path, an option or a variable is the
        // native completion's.
        var before = input[..start].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var argIndex = before.Length - 1;
        var firstArg = argIndex == 0 || (argIndex == 1 && command == "cd" && before[1] == "-i");
        if (!firstArg) return null;
        if (word.StartsWith('-') || word.StartsWith('.') || word.StartsWith('~') || word.IndexOfAny(['/', '\\', ':']) >= 0) return null;
        return new Request(word, start, cursor - start);
    }

    /// <summary>The frecency items for <paramref name="request"/>; empty when the smart cd is off here or nothing matches.</summary>
    internal static async Task<List<TabCompletionItem>> ItemsAsync(SmartCdEngine engine, Request request, string? cwd,
        SmartCdPowerShellService display, CancellationToken ct)
    {
        if (!engine.Enabled) return [];
        IReadOnlyList<FrecencyMatch> matches;
        try
        {
            matches = await engine.CandidatesAsync(request.Word.Length == 0 ? [] : [request.Word], cwd, MaxItems, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return []; }
        var source = engine.Zoxide is not null ? SmartCdSources.Zoxide : SmartCdSources.Frecency;
        return matches.Where(m => !m.Path.Contains('\'')).Select(m => new TabCompletionItem
        {
            CompletionText = Quote(m.Path),
            ListItemText = display.Display(m.Path),
            ResultType = "providerContainer",
            ToolTip = $"{m.Path} · {source} {m.Score:0.#}",
            CompletionKind = Kind,
        }).ToList();
    }

    /// <summary>The folders in the directories above whose name starts with the word: the ones `cd` finds by their whole
    /// name. Nothing for an empty word, which would list every directory on the way up.</summary>
    internal static async Task<List<TabCompletionItem>> AboveItemsAsync(SmartCdEngine engine, Request request, string? cwd,
        SmartCdPowerShellService display, CancellationToken ct)
    {
        if (request.Word.Length == 0 || !engine.Enabled) return [];
        IReadOnlyList<string> folders;
        try { folders = await engine.FoldersAbove.StartingWithAsync(request.Word, cwd, MaxItems, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return []; }
        return folders.Where(p => !p.Contains('\'')).Select(p => new TabCompletionItem
        {
            CompletionText = Quote(p),
            ListItemText = display.Display(p),
            ResultType = "providerContainer",
            ToolTip = $"{p} · {SmartCdSources.Above}",
        }).ToList();
    }

    /// <summary>
    /// The frecency items first, then the native ones, then the folders above, each directory once. When the native answer replaces
    /// a different span than the word (it read the line differently), its answer stands alone.
    /// </summary>
    internal static TabCompletionResult? Merge(Request request, List<TabCompletionItem> frecency, TabCompletionResult? native,
        List<TabCompletionItem>? above = null)
    {
        above ??= [];
        if (frecency.Count == 0 && above.Count == 0) return native;
        if (native is not null && (native.ReplacementIndex != request.Start || native.ReplacementLength != request.Length))
            return native;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<TabCompletionItem>();
        foreach (var item in frecency.Concat(native?.Completions ?? []).Concat(above))
            if (seen.Add(Unquote(item.CompletionText).TrimEnd('/', '\\'))) merged.Add(item);
        return new TabCompletionResult { ReplacementIndex = request.Start, ReplacementLength = request.Length, Completions = merged };
    }

    /// <summary>Single quotes when the path needs them, which read the same in bash and PowerShell (a path holding a
    /// single quote is not offered: the two escape it differently).</summary>
    internal static string Quote(string path) =>
        path.IndexOfAny([' ', '\t', '"', '$', '`', '&', '(', ')', ';', '|', '#', '{', '}', '[', ']', '*', '?']) < 0
            ? path
            : "'" + path + "'";

    private static string Unquote(string text) =>
        text.Length >= 2 && text[0] == '\'' && text[^1] == '\'' ? text[1..^1] : text;
}
