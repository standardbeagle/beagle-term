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

    /// <summary>
    /// Replaces <see cref="CompletionTimeoutMs"/> in a test that holds a completion open and must be the only thing that
    /// can end it (<see cref="Timeout.Infinite"/>). Process-wide: set it only in a serial collection, and put null back.
    /// </summary>
    internal static int? CompletionTimeoutMsForTest { get; set; }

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

    /// <summary>
    /// Runs one native completion with <paramref name="budget"/> instead of
    /// <see cref="CompletionTimeoutMs"/>, for <see cref="PowerShellHost.WarmCompletions"/>. A
    /// warm-up stopped at the user-facing budget would stop the very analysis it exists to finish.
    /// True when TabExpansion2 answered with at least one match.
    /// </summary>
    internal bool WarmNative(string input, int cursorPosition, TimeSpan budget)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddCommand("TabExpansion2")
          .AddParameter("inputScript", input)
          .AddParameter("cursorColumn", cursorPosition);
        var asyncResult = ps.BeginInvoke();
        if (!asyncResult.AsyncWaitHandle.WaitOne(budget))
        {
            try { ps.Stop(); } catch { }
            return false;
        }
        var results = ps.EndInvoke(asyncResult);
        return results.Count > 0
            && results[0].BaseObject is CommandCompletion completion
            && completion.CompletionMatches.Count > 0;
    }

    private TabCompletionResult? GetNativeCompletions(string input, int cursorPosition,
        CancellationToken cancellationToken)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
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
                CompletionTimeoutMsForTest ?? CompletionTimeoutMs);

            if (waitIndex != 0)
            {
                try { ps.Stop(); } catch { }
                LogNativeMiss(waitIndex == 1 ? "cancelled" : "timed out", sw);
                return null;
            }

            var results = ps.EndInvoke(asyncResult);

            // A non-terminating error does not void the completion beside it: an argument
            // completer or a dynamic-parameter probe can write one while TabExpansion2 still
            // answers in full. Dropping the answer on HadErrors left the merged reply with only
            // its history item — one item, so no dropdown.
            var answer = results.Count > 0 ? ReadCompletion(results[0]) : null;
            if (answer is null || answer.Completions.Count == 0)
            {
                LogNativeMiss(ps.HadErrors
                    ? $"no matches, errors: {ps.Streams.Error.FirstOrDefault()?.Exception?.Message}"
                    : "no matches", sw);
                return null;
            }
            return answer;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LogNativeMiss($"{ex.GetType().Name}: {ex.Message}", sw);
            return null;
        }
    }

    /// <summary>
    /// TabExpansion2's answer, from a local runspace (a live <see cref="CommandCompletion"/>) or a
    /// remote one (the same object deserialized into a property bag: PSRP does not rehydrate it).
    /// </summary>
    internal static TabCompletionResult? ReadCompletion(PSObject result)
    {
        if (result.BaseObject is CommandCompletion live)
        {
            return new TabCompletionResult
            {
                ReplacementIndex = live.ReplacementIndex,
                ReplacementLength = live.ReplacementLength,
                // One entry per text: on a usrmerge system `ech` matched the alias and /bin/echo and /usr/bin/echo,
                // three rows reading "echo" that all insert the same thing.
                Completions = live.CompletionMatches.DistinctBy(m => m.CompletionText).Take(50).Select(m => new TabCompletionItem
                {
                    CompletionText = m.CompletionText,
                    ListItemText = m.ListItemText,
                    ResultType = MapCompletionResultType(m.ResultType),
                    ToolTip = m.ToolTip
                }).ToList()
            };
        }

        if (result.Properties["CompletionMatches"]?.Value is not { } matchesValue) return null;
        var matches = matchesValue is PSObject { BaseObject: System.Collections.IEnumerable inner } ? inner
            : matchesValue as System.Collections.IEnumerable;
        if (matches is null) return null;

        var items = new List<TabCompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in matches)
        {
            if (items.Count >= 50) break;
            if (raw is not PSObject m) continue;
            var text = m.Properties["CompletionText"]?.Value?.ToString();
            if (string.IsNullOrEmpty(text) || !seen.Add(text)) continue;
            var typeText = m.Properties["ResultType"]?.Value?.ToString();
            items.Add(new TabCompletionItem
            {
                CompletionText = text,
                ListItemText = m.Properties["ListItemText"]?.Value?.ToString() ?? text,
                ResultType = Enum.TryParse<CompletionResultType>(typeText, ignoreCase: true, out var type)
                    ? MapCompletionResultType(type) : "text",
                ToolTip = m.Properties["ToolTip"]?.Value?.ToString() ?? text
            });
        }
        return new TabCompletionResult
        {
            ReplacementIndex = ToInt(result.Properties["ReplacementIndex"]?.Value),
            ReplacementLength = ToInt(result.Properties["ReplacementLength"]?.Value),
            Completions = items
        };

        static int ToInt(object? value) => value switch
        {
            int i => i,
            PSObject { BaseObject: int i } => i,
            _ when int.TryParse(value?.ToString(), out var parsed) => parsed,
            _ => 0,
        };
    }

    // A native miss leaves the reply to history/smart items alone, which reads in the UI as
    // "Tab completes one odd thing" — so say why, where the daemon's stage timings already go.
    private static void LogNativeMiss(string reason, System.Diagnostics.Stopwatch sw)
        => PowerShellHost.StageLogger?.Invoke(
            $"native completion empty after {sw.ElapsedMilliseconds}ms: {reason}");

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
