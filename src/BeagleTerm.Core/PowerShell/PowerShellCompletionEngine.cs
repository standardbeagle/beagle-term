using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Encapsulates PowerShell tab completion logic including native TabExpansion2,
/// pipeline-aware smart completions, and history-based completions.
/// </summary>
internal sealed class PowerShellCompletionEngine
{
    private readonly Runspace _runspace;
    private readonly PipelineContextAnalyzer _pipelineAnalyzer;
    private readonly SmartCompletionProvider _smartCompletionProvider = new();
    private readonly HistoryCompletionProvider _historyCompletionProvider = new();

    private const int CompletionTimeoutMs = 2000;

    public PowerShellCompletionEngine(Runspace runspace, OutputTypeRegistry outputTypeRegistry)
    {
        _runspace = runspace ?? throw new ArgumentNullException(nameof(runspace));
        _pipelineAnalyzer = new PipelineContextAnalyzer(outputTypeRegistry);
    }

    public TabCompletionResult? GetCompletions(string input, int cursorPosition,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(input) || cursorPosition < 0 || cursorPosition > input.Length)
        {
            return null;
        }

        try
        {
            bool atPipePosition = IsAtPipePosition(input, cursorPosition);

            var pipelineContext = _pipelineAnalyzer.AnalyzeCursorContext(input, cursorPosition, _runspace);

            TabCompletionResult? nativeResult = null;
            if (!atPipePosition)
            {
                nativeResult = GetNativeCompletions(input, cursorPosition, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                    return null;
            }

            List<TabCompletionItem> smartCompletions;
            if (pipelineContext != null)
            {
                smartCompletions = _smartCompletionProvider.GetSmartCompletions(pipelineContext);
            }
            else if (atPipePosition)
            {
                smartCompletions = SmartCompletionProvider.GetDefaultPatterns(null, null)
                    .Select(p => new TabCompletionItem
                    {
                        CompletionText = p.Text,
                        ListItemText = p.Text,
                        ResultType = "pipelineFilter",
                        ToolTip = p.ToolTip,
                        CompletionKind = "pipelineFilter"
                    })
                    .Take(15)
                    .ToList();
            }
            else
            {
                smartCompletions = [];
            }

            var historyCompletions = !atPipePosition
                ? _historyCompletionProvider.GetCompletions(input, cursorPosition)
                : [];

            if (atPipePosition && smartCompletions.Count == 0)
            {
                smartCompletions = SmartCompletionProvider.GetDefaultPatterns(null, null)
                    .Select(p => new TabCompletionItem
                    {
                        CompletionText = p.Text,
                        ListItemText = p.Text,
                        ResultType = "pipelineFilter",
                        ToolTip = p.ToolTip,
                        CompletionKind = "pipelineFilter"
                    })
                    .Take(15)
                    .ToList();
            }

            if (smartCompletions.Count == 0 && historyCompletions.Count == 0)
            {
                return nativeResult;
            }

            var mergedItems = new List<TabCompletionItem>(smartCompletions);
            var seenTexts = new HashSet<string>(smartCompletions.Select(c => c.CompletionText));

            foreach (var histItem in historyCompletions)
            {
                if (seenTexts.Add(histItem.CompletionText))
                    mergedItems.Add(histItem);
            }

            if (nativeResult != null)
            {
                foreach (var native in nativeResult.Completions)
                {
                    if (seenTexts.Add(native.CompletionText))
                        mergedItems.Add(native);
                }
            }

            // When native completion supplies a replacement span, trust it — TabExpansion2
            // already knows the exact token boundaries. Otherwise (smart/history-only results)
            // derive the span from the partial token under the cursor so the completion REPLACES
            // it rather than being appended. Without this, "cd ex" + history "experimental"
            // produces "cd exexperimental" instead of "cd experimental".
            int replacementIndex;
            int replacementLength;
            if (nativeResult != null)
            {
                replacementIndex = nativeResult.ReplacementIndex;
                replacementLength = nativeResult.ReplacementLength;
            }
            else
            {
                (replacementIndex, replacementLength) = GetCurrentTokenSpan(input, cursorPosition);
            }

            return new TabCompletionResult
            {
                ReplacementIndex = replacementIndex,
                ReplacementLength = replacementLength,
                Completions = mergedItems
            };
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Completion error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Finds the span of the partial token immediately before the cursor, used as the
    /// replacement span for smart/history completions when native completion yields no span.
    /// A token is delimited by whitespace or the pipe character, so completions replace only
    /// the word the user is typing (e.g. "ex" in "cd ex") and never spill into earlier text.
    /// When the cursor sits right after a delimiter the span is empty (pure insertion).
    /// </summary>
    internal static (int Index, int Length) GetCurrentTokenSpan(string input, int cursorPosition)
    {
        int start = cursorPosition;
        while (start > 0)
        {
            char c = input[start - 1];
            if (char.IsWhiteSpace(c) || c == '|')
                break;
            start--;
        }

        return (start, cursorPosition - start);
    }

    internal static bool IsAtPipePosition(string input, int cursorPosition)
    {
        if (string.IsNullOrEmpty(input) || cursorPosition <= 0 || cursorPosition > input.Length)
            return false;

        var segment = input.AsSpan(0, cursorPosition);
        int i = segment.Length - 1;

        while (i >= 0 && char.IsWhiteSpace(segment[i]))
            i--;

        while (i >= 0 && !char.IsWhiteSpace(segment[i]) && segment[i] != '|')
            i--;

        while (i >= 0 && char.IsWhiteSpace(segment[i]))
            i--;

        if (i >= 0 && segment[i] == '|')
            return true;

        return false;
    }

    private TabCompletionResult? GetNativeCompletions(string input, int cursorPosition,
        CancellationToken cancellationToken)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;

            ps.AddCommand("TabExpansion2")
              .AddParameter("inputScript", input)
              .AddParameter("cursorColumn", cursorPosition);

            var asyncResult = ps.BeginInvoke();

            var waitIndex = WaitHandle.WaitAny(
                [asyncResult.AsyncWaitHandle, cancellationToken.WaitHandle],
                CompletionTimeoutMs);

            if (waitIndex != 0)
            {
                try { ps.Stop(); } catch { }
                return null;
            }

            var results = ps.EndInvoke(asyncResult);

            if (results.Count == 0 || ps.HadErrors)
                return null;

            var completionObj = results[0].BaseObject as CommandCompletion;
            if (completionObj == null || completionObj.CompletionMatches.Count == 0)
                return null;

            var items = completionObj.CompletionMatches
                .Take(50)
                .Select(m => new TabCompletionItem
                {
                    CompletionText = m.CompletionText,
                    ListItemText = m.ListItemText,
                    ResultType = MapCompletionResultType(m.ResultType),
                    ToolTip = m.ToolTip
                })
                .ToList();

            return new TabCompletionResult
            {
                ReplacementIndex = completionObj.ReplacementIndex,
                ReplacementLength = completionObj.ReplacementLength,
                Completions = items
            };
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PowerShellCompletionEngine] Native completion error: {ex.Message}");
            return null;
        }
    }

    private static string MapCompletionResultType(CompletionResultType type)
    {
        return type switch
        {
            CompletionResultType.Command => "command",
            CompletionResultType.ProviderItem => "providerItem",
            CompletionResultType.ProviderContainer => "providerContainer",
            CompletionResultType.Property => "property",
            CompletionResultType.Method => "method",
            CompletionResultType.ParameterName => "parameterName",
            CompletionResultType.ParameterValue => "parameterValue",
            CompletionResultType.Variable => "variable",
            CompletionResultType.Namespace => "namespace",
            CompletionResultType.Type => "type",
            CompletionResultType.Keyword => "keyword",
            CompletionResultType.DynamicKeyword => "dynamicKeyword",
            _ => "text"
        };
    }
}
