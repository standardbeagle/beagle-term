using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Tests for the token-span computation that backs the non-native (smart/history) completion
/// replacement basis. Regression coverage for "cd ex" + history "experimental" producing
/// "cd exexperimental" instead of "cd experimental".
/// </summary>
public class PowerShellCompletionEngineTests
{
    [Theory]
    // "cd ex" — cursor at end (5): replace the partial token "ex" starting at index 3.
    [InlineData("cd ex", 5, 3, 2)]
    // Command alone, no partial: replace "cd".
    [InlineData("cd", 2, 0, 2)]
    // Trailing space: nothing to replace, pure insertion at the cursor.
    [InlineData("cd ", 3, 3, 0)]
    // Pipe boundary with a partial: replace only "Whe", not the pipe or earlier text.
    [InlineData("Get-Process |Whe", 16, 13, 3)]
    // Cursor right after the pipe: pure insertion, span is empty.
    [InlineData("Get-Process |", 13, 13, 0)]
    // Pipe followed by a space then partial: replace the partial only.
    [InlineData("Get-Process | Whe", 17, 14, 3)]
    public void GetCurrentTokenSpan_ReplacesPartialTokenUnderCursor(
        string input, int cursor, int expectedIndex, int expectedLength)
    {
        var (index, length) = PowerShellCompletionEngine.GetCurrentTokenSpan(input, cursor);

        Assert.Equal(expectedIndex, index);
        Assert.Equal(expectedLength, length);
    }

    [Fact]
    public void GetCurrentTokenSpan_AppliedCompletion_MergesInsteadOfAppending()
    {
        // Simulate the frontend's apply logic with the span this engine produces.
        const string input = "cd ex";
        const string completionText = "experimental"; // full history continuation
        var (index, length) = PowerShellCompletionEngine.GetCurrentTokenSpan(input, input.Length);

        var before = input[..index];
        var after = input[(index + length)..];
        var result = before + completionText + after;

        Assert.Equal("cd experimental", result);
    }
}
