using System.Management.Automation.Language;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Provides tab completions derived from PSReadLine command history.
/// Suggests command continuations and parameter values based on what the user has typed before.
/// </summary>
public sealed class HistoryCompletionProvider
{
    private const int MaxHistoryCompletions = 10;
    private const int CacheTtlSeconds = 30;
    private const int MaxHistoryEntries = 1000;

    private readonly Func<int, string?, IReadOnlyList<string>> _readHistory;
    private readonly string? _historyFilePath;

    // Cached parsed history entries
    private List<ParsedHistoryEntry> _cachedEntries = [];
    private DateTime _cacheExpiry = DateTime.MinValue;

    public HistoryCompletionProvider(
        Func<int, string?, IReadOnlyList<string>>? readHistory = null,
        string? historyFilePath = null)
    {
        _readHistory = readHistory ?? PowerShellHost.ReadHistoryFile;
        _historyFilePath = historyFilePath;
    }

    /// <summary>
    /// Gets history-based completions for the given input at the cursor position.
    /// Returns completions ranked by recency (most recent first), deduplicated.
    /// </summary>
    public List<TabCompletionItem> GetCompletions(string input, int cursorPosition)
    {
        if (string.IsNullOrWhiteSpace(input) || cursorPosition <= 0)
            return [];

        var textUpToCursor = input[..cursorPosition];
        RefreshCacheIfNeeded();

        if (_cachedEntries.Count == 0)
            return [];

        // Parse the current input to understand what the user is typing
        var currentContext = ParseCurrentInput(textUpToCursor);
        if (currentContext == null)
            return [];

        return currentContext.HasParameter
            ? GetParameterValueCompletions(currentContext)
            : GetCommandContinuationCompletions(currentContext);
    }

    /// <summary>
    /// Gets completions for command continuations (e.g., "ls " → "-Recurse", "*.txt").
    /// </summary>
    private List<TabCompletionItem> GetCommandContinuationCompletions(InputContext context)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<TabCompletionItem>();

        // Walk history in reverse (most recent first)
        for (int i = _cachedEntries.Count - 1; i >= 0 && results.Count < MaxHistoryCompletions; i--)
        {
            var entry = _cachedEntries[i];
            if (!string.Equals(entry.CommandName, context.CommandName, StringComparison.OrdinalIgnoreCase))
                continue;

            // Extract the continuation: everything after the command name
            var continuation = entry.Continuation;
            if (string.IsNullOrWhiteSpace(continuation))
                continue;

            // If user has typed a partial continuation, filter by prefix
            if (!string.IsNullOrEmpty(context.PartialContinuation))
            {
                if (!continuation.StartsWith(context.PartialContinuation, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (!seen.Add(continuation))
                continue;

            results.Add(new TabCompletionItem
            {
                CompletionText = continuation,
                ListItemText = continuation.Length > 60 ? continuation[..57] + "..." : continuation,
                ResultType = "history",
                ToolTip = $"From history: {entry.FullCommand}",
                CompletionKind = "history"
            });
        }

        return results;
    }

    /// <summary>
    /// Gets completions for parameter values (e.g., "ls -Filter " → values used after -Filter).
    /// </summary>
    private List<TabCompletionItem> GetParameterValueCompletions(InputContext context)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<TabCompletionItem>();

        for (int i = _cachedEntries.Count - 1; i >= 0 && results.Count < MaxHistoryCompletions; i--)
        {
            var entry = _cachedEntries[i];
            if (!string.Equals(entry.CommandName, context.CommandName, StringComparison.OrdinalIgnoreCase))
                continue;

            // Look for the parameter and its value in this history entry
            if (!entry.ParameterValues.TryGetValue(context.ParameterName!, out var value))
                continue;

            if (string.IsNullOrWhiteSpace(value))
                continue;

            // Filter by partial text if provided
            if (!string.IsNullOrEmpty(context.PartialValue))
            {
                if (!value.StartsWith(context.PartialValue, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (!seen.Add(value))
                continue;

            results.Add(new TabCompletionItem
            {
                CompletionText = value,
                ListItemText = value.Length > 60 ? value[..57] + "..." : value,
                ResultType = "history",
                ToolTip = $"Previously used with -{context.ParameterName}",
                CompletionKind = "history"
            });
        }

        return results;
    }

    private void RefreshCacheIfNeeded()
    {
        if (DateTime.UtcNow < _cacheExpiry)
            return;

        var lines = _readHistory(MaxHistoryEntries, _historyFilePath);
        _cachedEntries = new List<ParsedHistoryEntry>(lines.Count);

        foreach (var line in lines)
        {
            var parsed = ParseHistoryLine(line);
            if (parsed != null)
                _cachedEntries.Add(parsed);
        }

        _cacheExpiry = DateTime.UtcNow.AddSeconds(CacheTtlSeconds);
    }

    /// <summary>
    /// Force cache invalidation (useful for testing).
    /// </summary>
    internal void InvalidateCache()
    {
        _cacheExpiry = DateTime.MinValue;
    }

    /// <summary>
    /// Parses a single history line using the PowerShell AST to extract
    /// command name, continuation text, and parameter bindings.
    /// </summary>
    private static ParsedHistoryEntry? ParseHistoryLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        try
        {
            var ast = Parser.ParseInput(line, out _, out _);
            var pipeline = ast.Find(static a => a is PipelineAst, searchNestedScriptBlocks: false) as PipelineAst;
            if (pipeline == null || pipeline.PipelineElements.Count == 0)
                return null;

            var firstElement = pipeline.PipelineElements[0];
            if (firstElement is not CommandAst cmdAst || cmdAst.CommandElements.Count == 0)
                return null;

            var commandName = cmdAst.CommandElements[0].ToString();
            var resolvedName = CommandAliasResolver.Resolve(commandName);

            // Extract continuation: everything after the command name
            string continuation = "";
            if (cmdAst.CommandElements.Count > 1)
            {
                var afterCommand = line[cmdAst.CommandElements[0].Extent.EndOffset..cmdAst.Extent.EndOffset].TrimStart();
                continuation = afterCommand;
            }

            // Extract parameter bindings
            var paramValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < cmdAst.CommandElements.Count; i++)
            {
                if (cmdAst.CommandElements[i] is CommandParameterAst paramAst)
                {
                    var paramName = paramAst.ParameterName;

                    // Check if value is inline (e.g., -Filter:value) or next element
                    if (paramAst.Argument != null)
                    {
                        paramValues[paramName] = paramAst.Argument.ToString();
                    }
                    else if (i + 1 < cmdAst.CommandElements.Count
                             && cmdAst.CommandElements[i + 1] is not CommandParameterAst)
                    {
                        paramValues[paramName] = cmdAst.CommandElements[i + 1].ToString();
                        i++; // skip the value element
                    }
                }
            }

            return new ParsedHistoryEntry
            {
                FullCommand = line,
                CommandName = resolvedName,
                Continuation = continuation,
                ParameterValues = paramValues
            };
        }
        catch
        {
            // Unparseable history entries are skipped
            return null;
        }
    }

    /// <summary>
    /// Parses the current user input to determine what kind of completion to provide.
    /// </summary>
    private static InputContext? ParseCurrentInput(string textUpToCursor)
    {
        try
        {
            var ast = Parser.ParseInput(textUpToCursor, out _, out _);
            var pipeline = ast.Find(static a => a is PipelineAst, searchNestedScriptBlocks: false) as PipelineAst;
            if (pipeline == null || pipeline.PipelineElements.Count == 0)
                return null;

            // Use the last pipeline element (the one the cursor is in)
            var lastElement = pipeline.PipelineElements[^1];
            if (lastElement is not CommandAst cmdAst || cmdAst.CommandElements.Count == 0)
                return null;

            var commandName = cmdAst.CommandElements[0].ToString();
            var resolvedName = CommandAliasResolver.Resolve(commandName);

            // Check if the last element before cursor is a parameter name
            // e.g., "ls -Filter " → parameter = "Filter", partial value = ""
            if (cmdAst.CommandElements.Count >= 2)
            {
                var lastToken = cmdAst.CommandElements[^1];
                var secondToLast = cmdAst.CommandElements.Count >= 2 ? cmdAst.CommandElements[^1] : null;

                // Case: "cmd -Param " (cursor after space following parameter)
                // The trailing space means we're looking for a value
                if (textUpToCursor.Length > lastToken.Extent.EndOffset)
                {
                    var trailing = textUpToCursor[lastToken.Extent.EndOffset..].TrimStart();
                    if (lastToken is CommandParameterAst trailingParam && trailingParam.Argument == null)
                    {
                        return new InputContext
                        {
                            CommandName = resolvedName,
                            HasParameter = true,
                            ParameterName = trailingParam.ParameterName,
                            PartialValue = trailing.Length > 0 ? trailing : null
                        };
                    }
                }

                // Case: "cmd -Param val" (cursor in the middle of typing a value)
                if (cmdAst.CommandElements.Count >= 3)
                {
                    var beforeLast = cmdAst.CommandElements[^2];
                    if (beforeLast is CommandParameterAst paramBeforeLast && paramBeforeLast.Argument == null)
                    {
                        return new InputContext
                        {
                            CommandName = resolvedName,
                            HasParameter = true,
                            ParameterName = paramBeforeLast.ParameterName,
                            PartialValue = lastToken.ToString()
                        };
                    }
                }
            }

            // General continuation: "cmd ..." → suggest continuations
            var continuation = "";
            if (cmdAst.CommandElements.Count > 1)
            {
                var afterCommand = textUpToCursor[cmdAst.CommandElements[0].Extent.EndOffset..].TrimStart();
                continuation = afterCommand;
            }

            return new InputContext
            {
                CommandName = resolvedName,
                HasParameter = false,
                PartialContinuation = continuation.Length > 0 ? continuation : null
            };
        }
        catch
        {
            return null;
        }
    }

    private sealed record ParsedHistoryEntry
    {
        public required string FullCommand { get; init; }
        public required string CommandName { get; init; }
        public required string Continuation { get; init; }
        public required Dictionary<string, string> ParameterValues { get; init; }
    }

    private sealed record InputContext
    {
        public required string CommandName { get; init; }
        public required bool HasParameter { get; init; }
        public string? ParameterName { get; init; }
        public string? PartialValue { get; init; }
        public string? PartialContinuation { get; init; }
    }
}
