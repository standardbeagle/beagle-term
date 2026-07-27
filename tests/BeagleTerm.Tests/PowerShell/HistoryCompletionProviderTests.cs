using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

public class HistoryCompletionProviderTests
{
    private static HistoryCompletionProvider CreateProvider(params string[] historyLines)
    {
        IReadOnlyList<string> ReadHistory(int max, string? path) => historyLines;
        return new HistoryCompletionProvider(ReadHistory);
    }

    [Fact]
    public void GetCompletions_EmptyHistory_ReturnsEmpty()
    {
        var provider = CreateProvider();
        var result = provider.GetCompletions("ls ", 3);
        Assert.Empty(result);
    }

    [Fact]
    public void GetCompletions_EmptyInput_ReturnsEmpty()
    {
        var provider = CreateProvider("ls -Recurse");
        var result = provider.GetCompletions("", 0);
        Assert.Empty(result);
    }

    [Fact]
    public void GetCompletions_NullInput_ReturnsEmpty()
    {
        var provider = CreateProvider("ls -Recurse");
        var result = provider.GetCompletions(null!, 0);
        Assert.Empty(result);
    }

    [Fact]
    public void GetCompletions_CommandContinuation_ReturnsPreviousArgs()
    {
        var provider = CreateProvider(
            "Get-ChildItem -Recurse",
            "Get-ChildItem -Path /tmp",
            "Get-ChildItem *.txt"
        );

        var result = provider.GetCompletions("Get-ChildItem ", 14);

        Assert.NotEmpty(result);
        // Should return continuations from history
        Assert.All(result, item => Assert.Equal("history", item.CompletionKind));
        var texts = result.Select(r => r.CompletionText).ToList();
        Assert.Contains("*.txt", texts);
        Assert.Contains("-Path /tmp", texts);
        Assert.Contains("-Recurse", texts);
    }

    [Fact]
    public void GetCompletions_CommandContinuation_MostRecentFirst()
    {
        var provider = CreateProvider(
            "Get-ChildItem -Recurse",
            "Get-ChildItem *.txt",
            "Get-ChildItem -Force"
        );

        var result = provider.GetCompletions("Get-ChildItem ", 14);

        Assert.NotEmpty(result);
        // Most recent entry should be first
        Assert.Equal("-Force", result[0].CompletionText);
    }

    [Fact]
    public void GetCompletions_CommandContinuation_Deduplication()
    {
        var provider = CreateProvider(
            "Get-ChildItem -Recurse",
            "Get-ChildItem *.txt",
            "Get-ChildItem -Recurse"  // duplicate
        );

        var result = provider.GetCompletions("Get-ChildItem ", 14);

        // Should not have duplicates
        var texts = result.Select(r => r.CompletionText).ToList();
        Assert.Equal(texts.Distinct(StringComparer.OrdinalIgnoreCase).Count(), texts.Count);
    }

    [Fact]
    public void GetCompletions_CommandContinuation_FiltersByPartial()
    {
        var provider = CreateProvider(
            "Get-ChildItem -Recurse",
            "Get-ChildItem -Path /tmp",
            "Get-ChildItem *.txt"
        );

        // User has typed "Get-ChildItem -R" (partial continuation)
        var result = provider.GetCompletions("Get-ChildItem -R", 16);

        Assert.NotEmpty(result);
        Assert.All(result, item =>
            Assert.StartsWith("-R", item.CompletionText, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void GetCompletions_ParameterValue_ReturnsPreviousValues()
    {
        var provider = CreateProvider(
            "Get-ChildItem -Filter *.txt",
            "Get-ChildItem -Filter *.cs",
            "Get-ChildItem -Filter *.log"
        );

        var result = provider.GetCompletions("Get-ChildItem -Filter ", 22);

        Assert.NotEmpty(result);
        var texts = result.Select(r => r.CompletionText).ToList();
        Assert.Contains("*.log", texts);
        Assert.Contains("*.cs", texts);
        Assert.Contains("*.txt", texts);
    }

    [Fact]
    public void GetCompletions_ParameterValue_MostRecentFirst()
    {
        var provider = CreateProvider(
            "Get-ChildItem -Filter *.txt",
            "Get-ChildItem -Filter *.cs",
            "Get-ChildItem -Filter *.log"
        );

        var result = provider.GetCompletions("Get-ChildItem -Filter ", 22);

        Assert.NotEmpty(result);
        Assert.Equal("*.log", result[0].CompletionText);
    }

    [Fact]
    public void GetCompletions_ParameterValue_DeduplicatesValues()
    {
        var provider = CreateProvider(
            "Get-ChildItem -Filter *.txt",
            "Get-ChildItem -Filter *.cs",
            "Get-ChildItem -Filter *.txt"  // duplicate
        );

        var result = provider.GetCompletions("Get-ChildItem -Filter ", 22);

        var texts = result.Select(r => r.CompletionText).ToList();
        Assert.Equal(texts.Distinct(StringComparer.OrdinalIgnoreCase).Count(), texts.Count);
    }

    [Fact]
    public void GetCompletions_AliasResolution_MatchesResolvedName()
    {
        // "ls" resolves to "Invoke-BashLs", so history with "Invoke-BashLs" should match "ls "
        var provider = CreateProvider(
            "Invoke-BashLs -la",
            "ls *.txt"
        );

        var result = provider.GetCompletions("ls ", 3);

        Assert.NotEmpty(result);
        // Both "ls" and "Invoke-BashLs" resolve to the same canonical name
        var texts = result.Select(r => r.CompletionText).ToList();
        Assert.Contains("-la", texts);
        Assert.Contains("*.txt", texts);
    }

    [Fact]
    public void GetCompletions_NonMatchingCommand_ReturnsEmpty()
    {
        var provider = CreateProvider(
            "Get-Process -Name chrome",
            "Get-Service -Name sshd"
        );

        var result = provider.GetCompletions("Get-ChildItem ", 14);

        Assert.Empty(result);
    }

    [Fact]
    public void GetCompletions_CacheRefreshes()
    {
        var callCount = 0;
        var historyLines = new[] { "ls -Recurse" };

        IReadOnlyList<string> ReadHistory(int max, string? path)
        {
            callCount++;
            return historyLines;
        }

        var provider = new HistoryCompletionProvider(ReadHistory);

        // First call should read history
        provider.GetCompletions("ls ", 3);
        Assert.Equal(1, callCount);

        // Second call within cache TTL should not re-read
        provider.GetCompletions("ls ", 3);
        Assert.Equal(1, callCount);

        // After invalidation, should re-read
        provider.InvalidateCache();
        provider.GetCompletions("ls ", 3);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public void GetCompletions_UnparseableHistory_Skipped()
    {
        var provider = CreateProvider(
            "Get-ChildItem -Recurse",
            "{{{{invalid syntax!!!!",  // unparseable
            "Get-ChildItem *.txt"
        );

        var result = provider.GetCompletions("Get-ChildItem ", 14);

        Assert.NotEmpty(result);
        // Should still return completions from the parseable entries
        var texts = result.Select(r => r.CompletionText).ToList();
        Assert.Contains("-Recurse", texts);
        Assert.Contains("*.txt", texts);
    }

    [Fact]
    public void GetCompletions_CompletionKind_IsHistory()
    {
        var provider = CreateProvider("Get-ChildItem -Recurse");

        var result = provider.GetCompletions("Get-ChildItem ", 14);

        Assert.NotEmpty(result);
        Assert.All(result, item =>
        {
            Assert.Equal("history", item.CompletionKind);
            Assert.Equal("history", item.ResultType);
        });
    }

    [Fact]
    public void GetCompletions_MaxResults_LimitedTo10()
    {
        var history = Enumerable.Range(1, 20)
            .Select(i => $"Get-ChildItem -Path /path{i}")
            .ToArray();
        var provider = CreateProvider(history);

        var result = provider.GetCompletions("Get-ChildItem ", 14);

        Assert.True(result.Count <= 10);
    }
}
