namespace BeagleTerm.PowerShell.Code;

/// <summary>
/// Kind of code symbol extracted by regex-based analysis
/// </summary>
public enum CodeSymbolKind
{
    Namespace,
    Class,
    Interface,
    Struct,
    Enum,
    Record,
    Function,
    Method,
    Property,
    Field,
    Constructor,
    Event,
    Module,
    Import,
    Variable,
    Constant,
    Unknown,
}

/// <summary>
/// Programming language detected by file extension
/// </summary>
public enum CodeLanguage
{
    CSharp,
    TypeScript,
    JavaScript,
    Python,
    Go,
    Rust,
    Java,
    Unknown,
}

/// <summary>
/// Field to sort symbol listings by
/// </summary>
public enum CodeSortField
{
    Name,
    Kind,
    File,
    Line,
    Complexity,
    References,
}

/// <summary>
/// A code symbol extracted from source via regex-based analysis
/// </summary>
public record CodeSymbol
{
    public required string Name { get; init; }
    public string? FullyQualifiedName { get; init; }
    public required CodeSymbolKind Kind { get; init; }
    public CodeLanguage Language { get; init; }
    public required string FilePath { get; init; }
    public int Line { get; init; }
    public int Column { get; init; }
    public int? EndLine { get; init; }
    public string? Visibility { get; init; }
    public bool IsStatic { get; init; }
    public bool IsAbstract { get; init; }
    public bool IsDeprecated { get; init; }
    public string? SourceText { get; init; }
    public int? ReferenceCount { get; init; }
}

/// <summary>
/// A function or method with complexity metrics
/// </summary>
public record FunctionSymbol
{
    public required string Name { get; init; }
    public string? FullyQualifiedName { get; init; }
    public CodeSymbolKind Kind { get; init; } = CodeSymbolKind.Method;
    public CodeLanguage Language { get; init; }
    public required string FilePath { get; init; }
    public int Line { get; init; }
    public int Column { get; init; }
    public int? EndLine { get; init; }
    public string? Visibility { get; init; }
    public bool IsStatic { get; init; }
    public bool IsAsync { get; init; }
    public int ParameterCount { get; init; }
    public string? ReturnType { get; init; }
    public int CyclomaticComplexity { get; init; }
    public int? CognitiveComplexity { get; init; }
    public int NestingDepth { get; init; }
    public int LinesOfCode { get; init; }
    public string? Signature { get; init; }
}

/// <summary>
/// A type definition (class, interface, struct, enum, record) with member counts
/// </summary>
public record TypeSymbol
{
    public required string Name { get; init; }
    public string? FullyQualifiedName { get; init; }
    public CodeSymbolKind Kind { get; init; } = CodeSymbolKind.Class;
    public CodeLanguage Language { get; init; }
    public required string FilePath { get; init; }
    public int Line { get; init; }
    public int Column { get; init; }
    public int? EndLine { get; init; }
    public string? Visibility { get; init; }
    public bool IsStatic { get; init; }
    public bool IsAbstract { get; init; }
    public string? TypeKind { get; init; }
    public int MemberCount { get; init; }
    public int MethodCount { get; init; }
    public int PropertyCount { get; init; }
    public int FieldCount { get; init; }
    public string? BaseType { get; init; }
    public string[] Interfaces { get; init; } = [];
}

/// <summary>
/// A grep-style search match with surrounding context
/// </summary>
public record SearchResult
{
    public required string Query { get; init; }
    public required string FilePath { get; init; }
    public int Line { get; init; }
    public int Column { get; init; }
    public required string MatchText { get; init; }
    public string? ContextBefore { get; init; }
    public string? ContextAfter { get; init; }
    public string? EnclosingSymbol { get; init; }
    public CodeLanguage Language { get; init; }
}

/// <summary>
/// Per-file complexity report with line counts and function-level metrics
/// </summary>
public record ComplexityReport
{
    public required string FilePath { get; init; }
    public CodeLanguage Language { get; init; }
    public int TotalLines { get; init; }
    public int CodeLines { get; init; }
    public int CommentLines { get; init; }
    public int BlankLines { get; init; }
    public int FunctionCount { get; init; }
    public int MaxComplexity { get; init; }
    public double AvgComplexity { get; init; }
    public FunctionComplexity[] Functions { get; init; } = [];
}

/// <summary>
/// Complexity metrics for a single function
/// </summary>
public record FunctionComplexity
{
    public required string Name { get; init; }
    public int Line { get; init; }
    public int CyclomaticComplexity { get; init; }
    public int NestingDepth { get; init; }
    public int LinesOfCode { get; init; }
    public string? Signature { get; init; }
}
