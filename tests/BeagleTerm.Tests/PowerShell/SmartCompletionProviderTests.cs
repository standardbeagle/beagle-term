using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

public class SmartCompletionProviderTests
{
    private readonly SmartCompletionProvider _provider = new();

    [Fact]
    public void GetSmartCompletions_WhereObject_FileInfo_ReturnsFilterPatterns()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-ChildItem",
            OutputTypes = ["System.IO.FileInfo"],
            DownstreamCmdlet = "Where-Object",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.NotEmpty(completions);
        Assert.All(completions, c =>
        {
            Assert.Equal("pipelineFilter", c.CompletionKind);
            Assert.Equal("FileInfo", c.SourceTypeName);
        });
        Assert.Contains(completions, c => c.CompletionText.Contains("Extension"));
        Assert.Contains(completions, c => c.CompletionText.Contains("Length"));
    }

    [Fact]
    public void GetSmartCompletions_WhereObject_Process_ReturnsProcessPatterns()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-Process",
            OutputTypes = ["System.Diagnostics.Process"],
            DownstreamCmdlet = "Where-Object",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.NotEmpty(completions);
        Assert.Contains(completions, c => c.CompletionText.Contains("CPU"));
        Assert.Contains(completions, c => c.CompletionText.Contains("WorkingSet64"));
    }

    [Fact]
    public void GetSmartCompletions_SelectObject_FileInfo_ReturnsPropertyNames()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-ChildItem",
            OutputTypes = ["System.IO.FileInfo"],
            DownstreamCmdlet = "Select-Object",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.NotEmpty(completions);
        Assert.All(completions, c => Assert.Equal("pipelineProperty", c.CompletionKind));
        Assert.Contains(completions, c => c.CompletionText == "Name");
        Assert.Contains(completions, c => c.CompletionText == "FullName");
        Assert.Contains(completions, c => c.CompletionText == "Length");
    }

    [Fact]
    public void GetSmartCompletions_SortObject_Process_ReturnsSortKeys()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-Process",
            OutputTypes = ["System.Diagnostics.Process"],
            DownstreamCmdlet = "Sort-Object",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.NotEmpty(completions);
        Assert.All(completions, c => Assert.Equal("pipelineSort", c.CompletionKind));
        Assert.Contains(completions, c => c.CompletionText == "CPU");
        Assert.Contains(completions, c => c.CompletionText.Contains("Descending"));
    }

    [Fact]
    public void GetSmartCompletions_ForEachObject_String_ReturnsTransforms()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-Content",
            OutputTypes = ["System.String"],
            DownstreamCmdlet = "ForEach-Object",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.NotEmpty(completions);
        Assert.All(completions, c => Assert.Equal("pipelineForEach", c.CompletionKind));
        Assert.Contains(completions, c => c.CompletionText.Contains("Trim"));
    }

    [Fact]
    public void GetSmartCompletions_NullDownstream_SuggestsCommonCmdlets()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-Process",
            OutputTypes = ["System.Diagnostics.Process"],
            DownstreamCmdlet = null,
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.NotEmpty(completions);
        Assert.Contains(completions, c => c.CompletionText == "Where-Object");
        Assert.Contains(completions, c => c.CompletionText == "Select-Object");
        Assert.Contains(completions, c => c.CompletionText == "Sort-Object");
    }

    [Fact]
    public void GetSmartCompletions_PartialArgument_FiltersResults()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-ChildItem",
            OutputTypes = ["System.IO.FileInfo"],
            DownstreamCmdlet = "Where-Object",
            PartialArgument = "Extension",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.NotEmpty(completions);
        Assert.All(completions, c =>
            Assert.True(
                c.CompletionText.Contains("Extension", StringComparison.OrdinalIgnoreCase) ||
                c.ToolTip!.Contains("Extension", StringComparison.OrdinalIgnoreCase) ||
                c.ToolTip!.Contains("extension", StringComparison.OrdinalIgnoreCase)
            )
        );
    }

    [Fact]
    public void GetSmartCompletions_RespectsMaxLimit()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-ChildItem",
            OutputTypes = ["System.IO.FileInfo"],
            DownstreamCmdlet = "Where-Object",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.True(completions.Count <= 15);
    }

    [Fact]
    public void GetSmartCompletions_UnknownType_ReturnsEmpty()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-Something",
            OutputTypes = ["Some.Unknown.Type"],
            DownstreamCmdlet = "Where-Object",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.Empty(completions);
    }

    [Fact]
    public void GetSmartCompletions_ServiceController_WhereObject_ReturnsStatusPatterns()
    {
        var context = new PipelineContext
        {
            UpstreamCmdlet = "Get-Service",
            OutputTypes = ["System.ServiceProcess.ServiceController"],
            DownstreamCmdlet = "Where-Object",
            PipePosition = 1
        };

        var completions = _provider.GetSmartCompletions(context);

        Assert.NotEmpty(completions);
        Assert.Contains(completions, c => c.CompletionText.Contains("Running"));
        Assert.Contains(completions, c => c.CompletionText.Contains("Stopped"));
    }
}
