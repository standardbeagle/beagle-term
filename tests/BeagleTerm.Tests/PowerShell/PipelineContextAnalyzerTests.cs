using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

public class PipelineContextAnalyzerTests
{
    private readonly PipelineContextAnalyzer _analyzer;

    public PipelineContextAnalyzerTests()
    {
        _analyzer = new PipelineContextAnalyzer(new OutputTypeRegistry());
    }

    [Fact]
    public void AnalyzeCursorContext_SimplePipeline_ReturnsContext()
    {
        var input = "Get-ChildItem | Where-Object ";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.NotNull(context);
        Assert.Equal("Get-ChildItem", context.UpstreamCmdlet);
        Assert.Equal("Where-Object", context.DownstreamCmdlet);
        Assert.Contains("System.IO.FileInfo", context.OutputTypes);
        Assert.Equal(1, context.PipePosition);
    }

    [Fact]
    public void AnalyzeCursorContext_WithAlias_ResolvesUpstreamType()
    {
        var input = "ls | where ";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.NotNull(context);
        Assert.Equal("Invoke-BashLs", context.UpstreamCmdlet);
        Assert.Equal("Where-Object", context.DownstreamCmdlet);
        Assert.Contains("PsBash.LsEntry", context.OutputTypes);
    }

    [Fact]
    public void AnalyzeCursorContext_NoPipeline_ReturnsNull()
    {
        var input = "Get-ChildItem";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.Null(context);
    }

    [Fact]
    public void AnalyzeCursorContext_CursorInFirstElement_ReturnsNull()
    {
        var input = "Get-Child | Where-Object";
        var cursorPos = 5; // Cursor is in "Get-Child"

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.Null(context);
    }

    [Fact]
    public void AnalyzeCursorContext_TypePreservedThroughWhereObject()
    {
        var input = "Get-Process | Where-Object { $_.CPU -gt 10 } | Sort-Object ";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.NotNull(context);
        // Type should be preserved through Where-Object
        Assert.Contains("System.Diagnostics.Process", context.OutputTypes);
        Assert.Equal("Sort-Object", context.DownstreamCmdlet);
        Assert.Equal(2, context.PipePosition);
    }

    [Fact]
    public void AnalyzeCursorContext_TypeBrokenByForEachObject()
    {
        var input = "Get-Process | ForEach-Object { $_.Name } | Where-Object ";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        // ForEach-Object breaks the type chain, so context should be null
        Assert.Null(context);
    }

    [Fact]
    public void AnalyzeCursorContext_TypeBrokenBySelectObject()
    {
        var input = "Get-Process | Select-Object Name | Where-Object ";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        // Select-Object breaks the type chain
        Assert.Null(context);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("   ")]
    public void AnalyzeCursorContext_EmptyInput_ReturnsNull(string? input)
    {
        var context = _analyzer.AnalyzeCursorContext(input!, 0);
        Assert.Null(context);
    }

    [Fact]
    public void AnalyzeCursorContext_InvalidCursorPosition_ReturnsNull()
    {
        var context = _analyzer.AnalyzeCursorContext("ls | where", -1);
        Assert.Null(context);

        context = _analyzer.AnalyzeCursorContext("ls | where", 999);
        Assert.Null(context);
    }

    [Fact]
    public void AnalyzeCursorContext_GetService_ResolvesCorrectType()
    {
        var input = "Get-Service | ? ";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.NotNull(context);
        Assert.Equal("Get-Service", context.UpstreamCmdlet);
        Assert.Equal("Where-Object", context.DownstreamCmdlet);
        Assert.Contains("System.ServiceProcess.ServiceController", context.OutputTypes);
    }

    [Fact]
    public void AnalyzeCursorContext_TrailingPipe_ReturnsContext()
    {
        var input = "ls |";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.NotNull(context);
        Assert.Equal("Invoke-BashLs", context.UpstreamCmdlet);
        Assert.Null(context.DownstreamCmdlet);
        Assert.Contains("PsBash.LsEntry", context.OutputTypes);
    }

    [Fact]
    public void AnalyzeCursorContext_TrailingPipeWithSpace_ReturnsContext()
    {
        var input = "ls | ";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.NotNull(context);
        Assert.Equal("Invoke-BashLs", context.UpstreamCmdlet);
        Assert.Null(context.DownstreamCmdlet);
        Assert.Contains("PsBash.LsEntry", context.OutputTypes);
    }

    [Fact]
    public void AnalyzeCursorContext_GetProcessTrailingPipe_ReturnsContext()
    {
        var input = "Get-Process |";
        var cursorPos = input.Length;

        var context = _analyzer.AnalyzeCursorContext(input, cursorPos);

        Assert.NotNull(context);
        Assert.Equal("Get-Process", context.UpstreamCmdlet);
        Assert.Null(context.DownstreamCmdlet);
        Assert.Contains("System.Diagnostics.Process", context.OutputTypes);
    }
}
