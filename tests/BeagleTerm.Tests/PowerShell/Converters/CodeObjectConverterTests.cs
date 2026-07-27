using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Converters;
using Xunit;
using static BeagleTerm.Tests.PowerShell.Converters.ConverterTestHelpers;

namespace BeagleTerm.Tests.PowerShell.Converters;

[Trait("Category", "Converters")]
public class CodeObjectConverterTests
{
    private readonly CodeObjectConverter _sut = new();

    // ---- PSTypeName Detection ----

    [Fact]
    public void TryConvert_BeagleCodeSymbol_ReturnsCodeSymbolEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleCodeSymbol", new
        {
            Name = "UserModel",
            Kind = "Class",
            Language = "C#",
            FilePath = "/src/Models/User.cs",
            Line = 10,
            Visibility = "Public"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.CodeSymbolEntry, result.Kind);
        Assert.Equal("codeGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleCodeFunction_ReturnsCodeFunctionEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleCodeFunction", new
        {
            Name = "CalculateTotal",
            Language = "C#",
            FilePath = "/src/Services/OrderService.cs",
            Line = 45,
            CyclomaticComplexity = 5,
            LinesOfCode = 25,
            ParameterCount = 3
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.CodeFunctionEntry, result.Kind);
        Assert.Equal("codeGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleCodeType_ReturnsCodeTypeEntryKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleCodeType", new
        {
            Name = "IRepository",
            Kind = "Interface",
            Language = "C#",
            FilePath = "/src/Abstractions/IRepository.cs",
            Line = 5,
            MemberCount = 8,
            MethodCount = 4
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.CodeTypeEntry, result.Kind);
        Assert.Equal("codeGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleCodeSearchResult_ReturnsCodeSearchResultKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleCodeSearchResult", new
        {
            FilePath = "/src/Program.cs",
            Line = 25,
            MatchText = "Console.WriteLine",
            EnclosingSymbol = "Main",
            Language = "C#"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.CodeSearchResult, result.Kind);
        Assert.Equal("codeGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_BeagleCodeComplexity_ReturnsCodeComplexityReportKind_AndWidget()
    {
        var psObject = CreatePsObject("BeagleCodeComplexity", new
        {
            FilePath = "/src/Services/ReportGenerator.cs",
            Language = "C#",
            TotalLines = 500,
            CodeLines = 350,
            FunctionCount = 15,
            MaxComplexity = 12,
            AvgComplexity = 4.5
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Equal(ObjectKind.CodeComplexityReport, result.Kind);
        Assert.Equal("codeGrid", result.Widget);
    }

    [Fact]
    public void TryConvert_UnknownTypeName_ReturnsNull()
    {
        var psObject = CreatePsObject("SomeOtherType", new { Name = "test" });

        var result = _sut.TryConvert(psObject);

        Assert.Null(result);
    }

    // ---- Display Names ----

    [Fact]
    public void TryConvert_CodeSymbol_DisplayName_ContainsKindNameAndLocation()
    {
        var psObject = CreatePsObject("BeagleCodeSymbol", new
        {
            Name = "ProcessOrder",
            Kind = "Method",
            Language = "C#",
            FilePath = "/src/OrderService.cs",
            Line = 42,
            Visibility = "Private"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("Method", result.DisplayName);
        Assert.Contains("ProcessOrder", result.DisplayName);
        Assert.Contains("OrderService.cs", result.DisplayName);
        Assert.Contains("42", result.DisplayName);
    }

    [Fact]
    public void TryConvert_CodeFunction_DisplayName_ContainsNameComplexityAndLocation()
    {
        var psObject = CreatePsObject("BeagleCodeFunction", new
        {
            Name = "ValidateInput",
            Language = "TypeScript",
            FilePath = "/src/utils/validation.ts",
            Line = 15,
            CyclomaticComplexity = 8,
            LinesOfCode = 30,
            ParameterCount = 2
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("ValidateInput", result.DisplayName);
        Assert.Contains("cc=8", result.DisplayName);
        Assert.Contains("validation.ts", result.DisplayName);
    }

    [Fact]
    public void TryConvert_CodeType_DisplayName_ContainsKindNameAndMemberCount()
    {
        var psObject = CreatePsObject("BeagleCodeType", new
        {
            Name = "OrderService",
            Kind = "Class",
            Language = "C#",
            FilePath = "/src/Services/OrderService.cs",
            Line = 10,
            MemberCount = 12,
            MethodCount = 8
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("Class", result.DisplayName);
        Assert.Contains("OrderService", result.DisplayName);
        Assert.Contains("12 members", result.DisplayName);
    }

    [Fact]
    public void TryConvert_CodeSearchResult_DisplayName_TruncatesLongMatch()
    {
        var longMatch = new string('x', 100);
        var psObject = CreatePsObject("BeagleCodeSearchResult", new
        {
            FilePath = "/src/large-file.cs",
            Line = 100,
            MatchText = longMatch,
            EnclosingSymbol = "BigMethod",
            Language = "C#"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("large-file.cs", result.DisplayName);
        Assert.Contains("...", result.DisplayName); // Should be truncated
        Assert.True(result.DisplayName.Length < longMatch.Length + 50);
    }

    [Fact]
    public void TryConvert_CodeComplexity_DisplayName_ContainsFileStats()
    {
        var psObject = CreatePsObject("BeagleCodeComplexity", new
        {
            FilePath = "/src/ComplexFile.cs",
            Language = "C#",
            TotalLines = 1000,
            CodeLines = 750,
            FunctionCount = 25,
            MaxComplexity = 15,
            AvgComplexity = 5.5
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains("ComplexFile.cs", result.DisplayName);
        Assert.Contains("1000 lines", result.DisplayName);
        Assert.Contains("max cc=15", result.DisplayName);
    }

    // ---- Column Definitions ----

    [Fact]
    public void TryConvert_CodeSymbol_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleCodeSymbol", new
        {
            Name = "Test",
            Kind = "Class",
            Language = "C#",
            FilePath = "/test.cs",
            Line = 1,
            Visibility = "Public"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "Kind");
        Assert.Contains(result.Columns, c => c.Name == "Language");
        Assert.Contains(result.Columns, c => c.Name == "FilePath");
        Assert.Contains(result.Columns, c => c.Name == "Line");
        Assert.Contains(result.Columns, c => c.Name == "Visibility");
    }

    [Fact]
    public void TryConvert_CodeFunction_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleCodeFunction", new
        {
            Name = "Test",
            Language = "C#",
            FilePath = "/test.cs",
            Line = 1,
            CyclomaticComplexity = 1,
            LinesOfCode = 10,
            ParameterCount = 0
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "Name");
        Assert.Contains(result.Columns, c => c.Name == "CyclomaticComplexity");
        Assert.Contains(result.Columns, c => c.Name == "LinesOfCode");
        Assert.Contains(result.Columns, c => c.Name == "ParameterCount");
    }

    [Fact]
    public void TryConvert_CodeType_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleCodeType", new
        {
            Name = "Test",
            Kind = "Class",
            Language = "C#",
            FilePath = "/test.cs",
            Line = 1,
            MemberCount = 5,
            MethodCount = 3
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "MemberCount");
        Assert.Contains(result.Columns, c => c.Name == "MethodCount");
    }

    [Fact]
    public void TryConvert_CodeSearchResult_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleCodeSearchResult", new
        {
            FilePath = "/test.cs",
            Line = 1,
            MatchText = "test",
            EnclosingSymbol = "Test",
            Language = "C#"
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "FilePath");
        Assert.Contains(result.Columns, c => c.Name == "Line");
        Assert.Contains(result.Columns, c => c.Name == "MatchText");
        Assert.Contains(result.Columns, c => c.Name == "EnclosingSymbol");
    }

    [Fact]
    public void TryConvert_CodeComplexity_HasExpectedColumns()
    {
        var psObject = CreatePsObject("BeagleCodeComplexity", new
        {
            FilePath = "/test.cs",
            Language = "C#",
            TotalLines = 100,
            CodeLines = 80,
            FunctionCount = 10,
            MaxComplexity = 5,
            AvgComplexity = 2.5
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        Assert.Contains(result.Columns, c => c.Name == "TotalLines");
        Assert.Contains(result.Columns, c => c.Name == "CodeLines");
        Assert.Contains(result.Columns, c => c.Name == "FunctionCount");
        Assert.Contains(result.Columns, c => c.Name == "MaxComplexity");
        Assert.Contains(result.Columns, c => c.Name == "AvgComplexity");
    }

    // ---- Column Values ----

    [Fact]
    public void TryConvert_CodeFunction_ColumnValues_MatchProperties()
    {
        var psObject = CreatePsObject("BeagleCodeFunction", new
        {
            Name = "DoWork",
            Language = "Python",
            FilePath = "/src/worker.py",
            Line = 25,
            CyclomaticComplexity = 7,
            LinesOfCode = 40,
            ParameterCount = 4
        });

        var result = _sut.TryConvert(psObject);

        Assert.NotNull(result);
        var nameIdx = result.Columns.FindIndex(c => c.Name == "Name");
        var ccIdx = result.Columns.FindIndex(c => c.Name == "CyclomaticComplexity");
        var locIdx = result.Columns.FindIndex(c => c.Name == "LinesOfCode");
        var paramIdx = result.Columns.FindIndex(c => c.Name == "ParameterCount");

        Assert.Equal("DoWork", result.ColumnValues[nameIdx]);
        Assert.Equal("7", result.ColumnValues[ccIdx]);
        Assert.Equal("40", result.ColumnValues[locIdx]);
        Assert.Equal("4", result.ColumnValues[paramIdx]);
    }

}
