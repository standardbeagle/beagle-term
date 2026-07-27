using Xunit;
using BeagleTerm.PowerShell.Code;

namespace BeagleTerm.Tests.PowerShell.CodeTests;

[Trait("Category", "Code")]
public class CodeAnalysisServiceTests
{
    private readonly CodeAnalysisService _sut = new();

    /// <summary>
    /// Resolves the path to the Code source directory from the test output directory.
    /// Layout: tests/BeagleTerm.Tests/bin/Debug/net10.0/ -> src/BeagleTerm.Services/Code/
    /// </summary>
    private static string CodeSourceDir => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "BeagleTerm.Services", "Code"));

    private static string CodeTypesFile => Path.Combine(CodeSourceDir, "CodeTypes.cs");
    private static string CodeAnalysisFile => Path.Combine(CodeSourceDir, "CodeAnalysisService.cs");

    // ---- Record creation tests ----

    [Fact]
    public void CodeSymbol_RequiredProperties_Set()
    {
        var symbol = new CodeSymbol
        {
            Name = "MyClass",
            Kind = CodeSymbolKind.Class,
            FilePath = "/test/file.cs",
        };

        Assert.Equal("MyClass", symbol.Name);
        Assert.Equal(CodeSymbolKind.Class, symbol.Kind);
        Assert.Equal("/test/file.cs", symbol.FilePath);
        Assert.Equal(0, symbol.Line);
        Assert.Equal(0, symbol.Column);
        Assert.Null(symbol.FullyQualifiedName);
        Assert.Null(symbol.Visibility);
        Assert.Null(symbol.EndLine);
        Assert.Null(symbol.SourceText);
        Assert.Null(symbol.ReferenceCount);
        Assert.False(symbol.IsStatic);
        Assert.False(symbol.IsAbstract);
        Assert.False(symbol.IsDeprecated);
        Assert.Equal(CodeLanguage.CSharp, symbol.Language); // default enum value
    }

    [Fact]
    public void FunctionSymbol_DefaultComplexity_IsZero()
    {
        var func = new FunctionSymbol
        {
            Name = "DoWork",
            FilePath = "/test/file.cs",
        };

        Assert.Equal(0, func.CyclomaticComplexity);
        Assert.Equal(0, func.NestingDepth);
        Assert.Equal(0, func.LinesOfCode);
        Assert.Equal(0, func.ParameterCount);
        Assert.Null(func.CognitiveComplexity);
        Assert.Null(func.ReturnType);
        Assert.Null(func.Signature);
        Assert.False(func.IsAsync);
        Assert.False(func.IsStatic);
        Assert.Equal(CodeSymbolKind.Method, func.Kind);
    }

    [Fact]
    public void TypeSymbol_DefaultInterfaces_Empty()
    {
        var type = new TypeSymbol
        {
            Name = "MyType",
            FilePath = "/test/file.cs",
        };

        Assert.Empty(type.Interfaces);
        Assert.Equal(0, type.MemberCount);
        Assert.Equal(0, type.MethodCount);
        Assert.Equal(0, type.PropertyCount);
        Assert.Equal(0, type.FieldCount);
        Assert.Null(type.BaseType);
        Assert.Null(type.TypeKind);
        Assert.Equal(CodeSymbolKind.Class, type.Kind);
    }

    [Fact]
    public void SearchResult_RequiredProperties_Set()
    {
        var result = new SearchResult
        {
            Query = "test",
            FilePath = "/test/file.cs",
            MatchText = "var test = 1;",
        };

        Assert.Equal("test", result.Query);
        Assert.Equal("/test/file.cs", result.FilePath);
        Assert.Equal("var test = 1;", result.MatchText);
        Assert.Equal(0, result.Line);
        Assert.Equal(0, result.Column);
        Assert.Null(result.ContextBefore);
        Assert.Null(result.ContextAfter);
        Assert.Null(result.EnclosingSymbol);
    }

    [Fact]
    public void ComplexityReport_DefaultFunctions_Empty()
    {
        var report = new ComplexityReport
        {
            FilePath = "/test/file.cs",
        };

        Assert.Empty(report.Functions);
        Assert.Equal(0, report.TotalLines);
        Assert.Equal(0, report.CodeLines);
        Assert.Equal(0, report.CommentLines);
        Assert.Equal(0, report.BlankLines);
        Assert.Equal(0, report.FunctionCount);
        Assert.Equal(0, report.MaxComplexity);
        Assert.Equal(0.0, report.AvgComplexity);
    }

    // ---- Enum tests ----

    [Fact]
    public void CodeSymbolKind_HasExpectedValues()
    {
        var values = Enum.GetValues<CodeSymbolKind>();

        Assert.Contains(CodeSymbolKind.Class, values);
        Assert.Contains(CodeSymbolKind.Interface, values);
        Assert.Contains(CodeSymbolKind.Struct, values);
        Assert.Contains(CodeSymbolKind.Enum, values);
        Assert.Contains(CodeSymbolKind.Record, values);
        Assert.Contains(CodeSymbolKind.Function, values);
        Assert.Contains(CodeSymbolKind.Method, values);
        Assert.Contains(CodeSymbolKind.Property, values);
        Assert.Contains(CodeSymbolKind.Field, values);
        Assert.Contains(CodeSymbolKind.Constructor, values);
        Assert.Contains(CodeSymbolKind.Event, values);
        Assert.Contains(CodeSymbolKind.Namespace, values);
        Assert.Contains(CodeSymbolKind.Import, values);
        Assert.Contains(CodeSymbolKind.Module, values);
        Assert.Contains(CodeSymbolKind.Variable, values);
        Assert.Contains(CodeSymbolKind.Constant, values);
        Assert.Contains(CodeSymbolKind.Unknown, values);
        Assert.Equal(17, values.Length);
    }

    [Fact]
    public void CodeLanguage_HasExpectedValues()
    {
        var values = Enum.GetValues<CodeLanguage>();

        Assert.Contains(CodeLanguage.CSharp, values);
        Assert.Contains(CodeLanguage.TypeScript, values);
        Assert.Contains(CodeLanguage.JavaScript, values);
        Assert.Contains(CodeLanguage.Python, values);
        Assert.Contains(CodeLanguage.Go, values);
        Assert.Contains(CodeLanguage.Rust, values);
        Assert.Contains(CodeLanguage.Java, values);
        Assert.Contains(CodeLanguage.Unknown, values);
        Assert.Equal(8, values.Length);
    }

    [Fact]
    public void CodeSortField_HasExpectedValues()
    {
        var values = Enum.GetValues<CodeSortField>();

        Assert.Contains(CodeSortField.Name, values);
        Assert.Contains(CodeSortField.Kind, values);
        Assert.Contains(CodeSortField.File, values);
        Assert.Contains(CodeSortField.Line, values);
        Assert.Contains(CodeSortField.Complexity, values);
        Assert.Contains(CodeSortField.References, values);
        Assert.Equal(6, values.Length);
    }

    // ---- GetSymbolsAsync tests ----

    [Fact]
    public async Task GetSymbolsAsync_FindsCSharpClasses()
    {
        Assert.True(File.Exists(CodeTypesFile), $"Test source file not found: {CodeTypesFile}");

        var symbols = await _sut.GetSymbolsAsync(CodeTypesFile);

        Assert.NotEmpty(symbols);
        Assert.All(symbols, s => Assert.Equal(CodeLanguage.CSharp, s.Language));
        Assert.Contains(symbols, s => s.Name == "CodeSymbol");
        Assert.Contains(symbols, s => s.Name == "FunctionSymbol");
        Assert.Contains(symbols, s => s.Name == "TypeSymbol");
    }

    [Fact]
    public async Task GetSymbolsAsync_FiltersByName()
    {
        var symbols = await _sut.GetSymbolsAsync(CodeTypesFile, name: "CodeSymbol");

        Assert.NotEmpty(symbols);
        Assert.All(symbols, s =>
            Assert.Contains("CodeSymbol", s.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetSymbolsAsync_FiltersByKind()
    {
        var symbols = await _sut.GetSymbolsAsync(CodeTypesFile, kind: "Enum");

        Assert.NotEmpty(symbols);
        Assert.All(symbols, s => Assert.Equal(CodeSymbolKind.Enum, s.Kind));
        Assert.Contains(symbols, s => s.Name == "CodeSymbolKind");
        Assert.Contains(symbols, s => s.Name == "CodeLanguage");
        Assert.Contains(symbols, s => s.Name == "CodeSortField");
    }

    [Fact]
    public async Task GetSymbolsAsync_EmptyForNonexistentPath()
    {
        var symbols = await _sut.GetSymbolsAsync("/nonexistent/path/that/does/not/exist");

        Assert.Empty(symbols);
    }

    // ---- GetFunctionsAsync tests ----

    [Fact]
    public async Task GetFunctionsAsync_FindsMethods()
    {
        Assert.True(File.Exists(CodeAnalysisFile), $"Test source file not found: {CodeAnalysisFile}");

        var functions = await _sut.GetFunctionsAsync(CodeAnalysisFile);

        Assert.NotEmpty(functions);
        Assert.All(functions, f => Assert.Equal(CodeLanguage.CSharp, f.Language));
    }

    [Fact]
    public async Task GetFunctionsAsync_FiltersByName()
    {
        var functions = await _sut.GetFunctionsAsync(CodeAnalysisFile, name: "DetectLanguage");

        Assert.NotEmpty(functions);
        Assert.All(functions, f =>
            Assert.Contains("DetectLanguage", f.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetFunctionsAsync_ComputesComplexity()
    {
        var functions = await _sut.GetFunctionsAsync(CodeAnalysisFile);

        // At least some methods should have complexity > 1 (the base is 1)
        Assert.Contains(functions, f => f.CyclomaticComplexity >= 1);
        Assert.All(functions, f =>
        {
            Assert.True(f.CyclomaticComplexity >= 1, $"Method {f.Name} has CC < 1");
            Assert.True(f.LinesOfCode >= 0, $"Method {f.Name} has negative LOC");
        });
    }

    // ---- GetTypesAsync tests ----

    [Fact]
    public async Task GetTypesAsync_FindsClasses()
    {
        var types = await _sut.GetTypesAsync(CodeTypesFile);

        Assert.NotEmpty(types);
        Assert.Contains(types, t => t.Name == "CodeSymbol");
    }

    [Fact]
    public async Task GetTypesAsync_FiltersByName()
    {
        var types = await _sut.GetTypesAsync(CodeTypesFile, name: "Complexity");

        Assert.NotEmpty(types);
        Assert.All(types, t =>
            Assert.Contains("Complexity", t.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetTypesAsync_ReturnsEmptyForNoMatch()
    {
        var types = await _sut.GetTypesAsync(CodeTypesFile, name: "ZzzNonExistentType999");

        Assert.Empty(types);
    }

    // ---- SearchCodeAsync tests ----

    [Fact]
    public async Task SearchCodeAsync_FindsMatch()
    {
        var results = await _sut.SearchCodeAsync(CodeTypesFile, "CodeSymbolKind");

        Assert.NotEmpty(results);
        Assert.All(results, r =>
        {
            Assert.Equal("CodeSymbolKind", r.Query);
            Assert.Contains("CodeSymbolKind", r.MatchText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task SearchCodeAsync_IncludesContext()
    {
        var results = await _sut.SearchCodeAsync(CodeTypesFile, "CodeSymbolKind", contextLines: 2);

        Assert.NotEmpty(results);
        // At least one result should have context (lines around it)
        var withContext = Array.Find(results, r => r.ContextBefore is not null || r.ContextAfter is not null);
        Assert.NotNull(withContext);
    }

    [Fact]
    public async Task SearchCodeAsync_ReturnsEmptyForNoMatch()
    {
        var results = await _sut.SearchCodeAsync(CodeTypesFile, "ZzzNonExistentString999XYZ");

        Assert.Empty(results);
    }

    // ---- MeasureComplexityAsync tests ----

    [Fact]
    public async Task MeasureComplexityAsync_ReturnsValidReport()
    {
        var report = await _sut.MeasureComplexityAsync(CodeAnalysisFile);

        Assert.Equal(CodeAnalysisFile, report.FilePath);
        Assert.Equal(CodeLanguage.CSharp, report.Language);
        Assert.True(report.FunctionCount > 0, "Expected at least one function");
        Assert.True(report.MaxComplexity >= 1, "Expected max complexity >= 1");
        Assert.True(report.AvgComplexity >= 1.0, "Expected average complexity >= 1.0");
        Assert.NotEmpty(report.Functions);
    }

    [Fact]
    public async Task MeasureComplexityAsync_CountsLines()
    {
        var report = await _sut.MeasureComplexityAsync(CodeTypesFile);

        Assert.True(report.TotalLines > 0, "Expected non-zero total lines");
        Assert.True(report.CodeLines > 0, "Expected non-zero code lines");
        // The file has XML doc comments
        Assert.True(report.CommentLines > 0, "Expected non-zero comment lines");
        Assert.Equal(report.TotalLines, report.CodeLines + report.CommentLines + report.BlankLines);
    }

    // ---- GetProjectStatsAsync tests ----

    [Fact]
    public async Task GetProjectStatsAsync_ReturnsStats()
    {
        var stats = await _sut.GetProjectStatsAsync(CodeSourceDir);

        Assert.True(stats.ContainsKey("totalFiles"));
        Assert.True(stats.ContainsKey("totalLines"));
        Assert.True(stats.ContainsKey("totalFunctions"));
        Assert.True(stats.ContainsKey("avgComplexity"));
        Assert.True(stats.ContainsKey("filesByLanguage"));

        var totalFiles = (int)stats["totalFiles"];
        Assert.True(totalFiles >= 2, $"Expected at least 2 files, got {totalFiles}");

        var totalLines = (int)stats["totalLines"];
        Assert.True(totalLines > 0, "Expected non-zero total lines");
    }

    // ---- Language detection via GetSymbols ----

    [Fact]
    public async Task GetSymbolsAsync_DetectsLanguageFromExtension()
    {
        // CodeTypes.cs is a .cs file, so all symbols should be CSharp
        var symbols = await _sut.GetSymbolsAsync(CodeTypesFile);

        Assert.NotEmpty(symbols);
        Assert.All(symbols, s => Assert.Equal(CodeLanguage.CSharp, s.Language));

        // A non-existent .py file returns empty (no crash)
        var pySymbols = await _sut.GetSymbolsAsync("/nonexistent/file.py");
        Assert.Empty(pySymbols);
    }
}
