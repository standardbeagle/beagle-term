using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell.Code;

/// <summary>
/// Provides lightweight regex-based code analysis: symbol extraction, complexity metrics,
/// and grep-style search. All async methods accept CancellationToken and return error-safe results.
/// </summary>
public sealed partial class CodeAnalysisService
{
    private const int MaxFileSizeBytes = 1_048_576; // 1 MB
    private const int BinaryCheckLength = 1024;

    private static readonly HashSet<string> SkipDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", "node_modules", "bin", "obj", ".vs", ".idea",
        "__pycache__", ".mypy_cache", "target", "dist", "build", ".next",
    };

    private static readonly Dictionary<string, CodeLanguage> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = CodeLanguage.CSharp,
        [".ts"] = CodeLanguage.TypeScript,
        [".tsx"] = CodeLanguage.TypeScript,
        [".js"] = CodeLanguage.JavaScript,
        [".jsx"] = CodeLanguage.JavaScript,
        [".py"] = CodeLanguage.Python,
        [".go"] = CodeLanguage.Go,
        [".rs"] = CodeLanguage.Rust,
        [".java"] = CodeLanguage.Java,
    };

    // C# patterns
    [GeneratedRegex(@"(?:(?:public|private|protected|internal)\s+)?(?:static\s+)?(?:abstract\s+)?(?:sealed\s+)?(?:partial\s+)?(?:class|interface|struct|enum|record)\s+(\w+)", RegexOptions.Compiled)]
    private static partial Regex CSharpTypePattern();

    [GeneratedRegex(@"(?:(?:public|private|protected|internal)\s+)?(?:static\s+)?(?:async\s+)?(?:virtual\s+)?(?:override\s+)?(?:abstract\s+)?(?:\w+(?:<[^>]+>)?(?:\[\])?(?:\?)?)\s+(\w+)\s*\(([^)]*)\)", RegexOptions.Compiled)]
    private static partial Regex CSharpMethodPattern();

    [GeneratedRegex(@"(?:(?:public|private|protected|internal)\s+)?(?:static\s+)?(?:\w+(?:<[^>]+>)?(?:\[\])?(?:\?)?)\s+(\w+)\s*\{\s*(?:get|set)", RegexOptions.Compiled)]
    private static partial Regex CSharpPropertyPattern();

    // TypeScript/JavaScript patterns
    [GeneratedRegex(@"(?:export\s+)?(?:default\s+)?(?:abstract\s+)?(?:class|interface|enum)\s+(\w+)", RegexOptions.Compiled)]
    private static partial Regex TsTypePattern();

    [GeneratedRegex(@"(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s+(\w+)\s*\(([^)]*)\)", RegexOptions.Compiled)]
    private static partial Regex TsFunctionPattern();

    [GeneratedRegex(@"(?:export\s+)?(?:const|let|var)\s+(\w+)\s*=\s*(?:async\s+)?\(", RegexOptions.Compiled)]
    private static partial Regex TsArrowFunctionPattern();

    [GeneratedRegex(@"(?:export\s+)?(?:const|let|var)\s+(\w+)\s*[:=]", RegexOptions.Compiled)]
    private static partial Regex TsVariablePattern();

    // Python patterns
    [GeneratedRegex(@"^(?:class|def)\s+(\w+)", RegexOptions.Compiled)]
    private static partial Regex PythonSymbolPattern();

    [GeneratedRegex(@"^(\w+)\s*=", RegexOptions.Compiled)]
    private static partial Regex PythonModuleVarPattern();

    // Complexity keywords (branching constructs)
    [GeneratedRegex(@"\b(?:if|else\s+if|elif|for|foreach|while|switch|case|catch|&&|\|\|)\b", RegexOptions.Compiled)]
    private static partial Regex ComplexityKeywordPattern();

    /// <summary>
    /// Scans files in path recursively and extracts code symbols using regex patterns.
    /// </summary>
    public async Task<CodeSymbol[]> GetSymbolsAsync(
        string path,
        string? kind = null,
        string? name = null,
        CodeLanguage? language = null,
        CodeSortField sort = CodeSortField.Name,
        bool descending = false,
        CancellationToken ct = default)
    {
        var symbols = new List<CodeSymbol>();

        await foreach (var filePath in ScanFilesAsync(path, language, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var lang = DetectLanguage(filePath);
            var lines = await ReadFileLinesAsync(filePath, ct).ConfigureAwait(false);
            if (lines is null)
                continue;

            symbols.AddRange(ExtractSymbols(filePath, lines, lang));
        }

        IEnumerable<CodeSymbol> filtered = symbols;

        if (kind is not null)
        {
            if (Enum.TryParse<CodeSymbolKind>(kind, ignoreCase: true, out var parsedKind))
                filtered = filtered.Where(s => s.Kind == parsedKind);
        }

        if (name is not null)
            filtered = filtered.Where(s =>
                s.Name.Contains(name, StringComparison.OrdinalIgnoreCase));

        return SortSymbols(filtered, sort, descending).ToArray();
    }

    /// <summary>
    /// Extracts functions and methods with basic complexity metrics.
    /// </summary>
    public async Task<FunctionSymbol[]> GetFunctionsAsync(
        string path,
        string? name = null,
        CodeLanguage? language = null,
        CancellationToken ct = default)
    {
        var functions = new List<FunctionSymbol>();

        await foreach (var filePath in ScanFilesAsync(path, language, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var lang = DetectLanguage(filePath);
            var text = await ReadFileTextAsync(filePath, ct).ConfigureAwait(false);
            if (text is null)
                continue;

            var lines = text.Split('\n');
            functions.AddRange(ExtractFunctions(filePath, lines, text, lang));
        }

        if (name is not null)
            functions = functions.Where(f =>
                f.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();

        return functions.ToArray();
    }

    /// <summary>
    /// Extracts type definitions (class, interface, struct, enum, record) with member counts.
    /// </summary>
    public async Task<TypeSymbol[]> GetTypesAsync(
        string path,
        string? name = null,
        CodeLanguage? language = null,
        CancellationToken ct = default)
    {
        var types = new List<TypeSymbol>();

        await foreach (var filePath in ScanFilesAsync(path, language, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var lang = DetectLanguage(filePath);
            var text = await ReadFileTextAsync(filePath, ct).ConfigureAwait(false);
            if (text is null)
                continue;

            var lines = text.Split('\n');
            types.AddRange(ExtractTypes(filePath, lines, text, lang));
        }

        if (name is not null)
            types = types.Where(t =>
                t.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();

        return types.ToArray();
    }

    /// <summary>
    /// Grep-style file content search with context lines before and after matches.
    /// </summary>
    public async Task<SearchResult[]> SearchCodeAsync(
        string path,
        string query,
        int contextLines = 2,
        CodeLanguage? language = null,
        CancellationToken ct = default)
    {
        var results = new List<SearchResult>();

        await foreach (var filePath in ScanFilesAsync(path, language, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var lines = await ReadFileLinesAsync(filePath, ct).ConfigureAwait(false);
            if (lines is null)
                continue;

            var lang = DetectLanguage(filePath);

            for (var i = 0; i < lines.Length; i++)
            {
                var col = lines[i].IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (col < 0)
                    continue;

                var beforeStart = Math.Max(0, i - contextLines);
                var afterEnd = Math.Min(lines.Length - 1, i + contextLines);

                string? contextBefore = null;
                if (beforeStart < i)
                    contextBefore = string.Join('\n', lines[beforeStart..i]);

                string? contextAfter = null;
                if (i < afterEnd)
                    contextAfter = string.Join('\n', lines[(i + 1)..(afterEnd + 1)]);

                results.Add(new SearchResult
                {
                    Query = query,
                    FilePath = filePath,
                    Line = i + 1,
                    Column = col + 1,
                    MatchText = lines[i].Trim(),
                    ContextBefore = contextBefore,
                    ContextAfter = contextAfter,
                    Language = lang,
                });
            }
        }

        return results.ToArray();
    }

    /// <summary>
    /// Per-file analysis: total lines, code/comment/blank line counts, and per-function complexity.
    /// </summary>
    public async Task<ComplexityReport> MeasureComplexityAsync(
        string filePath,
        CancellationToken ct = default)
    {
        var lang = DetectLanguage(filePath);
        var text = await ReadFileTextAsync(filePath, ct).ConfigureAwait(false);

        if (text is null)
        {
            return new ComplexityReport
            {
                FilePath = filePath,
                Language = lang,
            };
        }

        var lines = text.Split('\n');
        var totalLines = lines.Length;
        var blankLines = 0;
        var commentLines = 0;
        var inBlockComment = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                blankLines++;
                continue;
            }

            if (inBlockComment)
            {
                commentLines++;
                if (trimmed.Contains("*/"))
                    inBlockComment = false;
                continue;
            }

            if (trimmed.StartsWith("/*", StringComparison.Ordinal))
            {
                commentLines++;
                inBlockComment = !trimmed.Contains("*/");
                continue;
            }

            if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                (trimmed.StartsWith('#') && lang == CodeLanguage.Python))
            {
                commentLines++;
            }
        }

        var codeLines = totalLines - blankLines - commentLines;
        var functions = ExtractFunctions(filePath, lines, text, lang);

        var maxComplexity = functions.Length > 0 ? functions.Max(f => f.CyclomaticComplexity) : 0;
        var avgComplexity = functions.Length > 0 ? functions.Average(f => f.CyclomaticComplexity) : 0;

        var functionComplexities = functions.Select(f => new FunctionComplexity
        {
            Name = f.Name,
            Line = f.Line,
            CyclomaticComplexity = f.CyclomaticComplexity,
            NestingDepth = f.NestingDepth,
            LinesOfCode = f.LinesOfCode,
            Signature = f.Signature,
        }).ToArray();

        return new ComplexityReport
        {
            FilePath = filePath,
            Language = lang,
            TotalLines = totalLines,
            CodeLines = codeLines,
            CommentLines = commentLines,
            BlankLines = blankLines,
            FunctionCount = functions.Length,
            MaxComplexity = maxComplexity,
            AvgComplexity = avgComplexity,
            Functions = functionComplexities,
        };
    }

    /// <summary>
    /// Aggregates project stats: total files, files per language, total lines, total functions, avg complexity.
    /// </summary>
    public async Task<Dictionary<string, object>> GetProjectStatsAsync(
        string path,
        CancellationToken ct = default)
    {
        var stats = new Dictionary<string, object>();
        var fileCounts = new Dictionary<string, int>();
        var totalFiles = 0;
        var totalLines = 0;
        var totalFunctions = 0;
        var totalComplexity = 0;

        await foreach (var filePath in ScanFilesAsync(path, language: null, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            totalFiles++;

            var lang = DetectLanguage(filePath);
            var langName = lang.ToString();
            fileCounts[langName] = fileCounts.GetValueOrDefault(langName) + 1;

            var text = await ReadFileTextAsync(filePath, ct).ConfigureAwait(false);
            if (text is null)
                continue;

            var lines = text.Split('\n');
            totalLines += lines.Length;

            var functions = ExtractFunctions(filePath, lines, text, lang);
            totalFunctions += functions.Length;
            totalComplexity += functions.Sum(f => f.CyclomaticComplexity);
        }

        stats["totalFiles"] = totalFiles;
        stats["filesByLanguage"] = fileCounts;
        stats["totalLines"] = totalLines;
        stats["totalFunctions"] = totalFunctions;
        stats["avgComplexity"] = totalFunctions > 0
            ? Math.Round((double)totalComplexity / totalFunctions, 2)
            : 0.0;

        return stats;
    }


    private static CodeLanguage DetectLanguage(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return ExtensionMap.GetValueOrDefault(ext, CodeLanguage.Unknown);
    }

    private static async IAsyncEnumerable<string> ScanFilesAsync(
        string path,
        CodeLanguage? language,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (File.Exists(path))
        {
            if (language is null || DetectLanguage(path) == language.Value)
                yield return path;
            yield break;
        }

        if (!Directory.Exists(path))
            yield break;

        var stack = new Stack<string>();
        stack.Push(path);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            string[] files;
            try
            {
                files = Directory.GetFiles(dir);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                var lang = DetectLanguage(file);
                if (lang == CodeLanguage.Unknown)
                    continue;

                if (language is not null && lang != language.Value)
                    continue;

                yield return file;
            }

            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(dir);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var sub in dirs)
            {
                var dirName = Path.GetFileName(sub);
                if (dirName.StartsWith('.') || SkipDirectories.Contains(dirName))
                    continue;

                stack.Push(sub);
            }
        }
    }

    private static async Task<string[]?> ReadFileLinesAsync(string filePath, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > MaxFileSizeBytes)
                return null;

            var lines = await File.ReadAllLinesAsync(filePath, ct).ConfigureAwait(false);

            if (lines.Length > 0 && IsBinaryContent(lines[0]))
                return null;

            return lines;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadFileTextAsync(string filePath, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > MaxFileSizeBytes)
                return null;

            var text = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);

            if (text.Length > BinaryCheckLength)
            {
                if (IsBinaryContent(text[..BinaryCheckLength]))
                    return null;
            }
            else if (IsBinaryContent(text))
            {
                return null;
            }

            return text;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsBinaryContent(string content)
    {
        var checkLength = Math.Min(content.Length, BinaryCheckLength);
        for (var i = 0; i < checkLength; i++)
        {
            if (content[i] == '\0')
                return true;
        }
        return false;
    }

    private static List<CodeSymbol> ExtractSymbols(string filePath, string[] lines, CodeLanguage lang)
    {
        return lang switch
        {
            CodeLanguage.CSharp => ExtractCSharpSymbols(filePath, lines),
            CodeLanguage.TypeScript or CodeLanguage.JavaScript => ExtractTsSymbols(filePath, lines, lang),
            CodeLanguage.Python => ExtractPythonSymbols(filePath, lines),
            _ => [],
        };
    }

    private static List<CodeSymbol> ExtractCSharpSymbols(string filePath, string[] lines)
    {
        var symbols = new List<CodeSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            // Skip comments and empty lines
            if (string.IsNullOrWhiteSpace(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                trimmed.StartsWith('*'))
                continue;

            var typeMatch = CSharpTypePattern().Match(trimmed);
            if (typeMatch.Success)
            {
                var name = typeMatch.Groups[1].Value;
                var kind = ParseCSharpTypeKind(trimmed);
                var visibility = ExtractVisibility(trimmed);

                symbols.Add(new CodeSymbol
                {
                    Name = name,
                    Kind = kind,
                    Language = CodeLanguage.CSharp,
                    FilePath = filePath,
                    Line = i + 1,
                    Column = line.Length - line.TrimStart().Length + 1,
                    Visibility = visibility,
                    IsStatic = trimmed.Contains("static ", StringComparison.Ordinal),
                    IsAbstract = trimmed.Contains("abstract ", StringComparison.Ordinal),
                });
                continue;
            }

            var methodMatch = CSharpMethodPattern().Match(trimmed);
            if (methodMatch.Success)
            {
                var name = methodMatch.Groups[1].Value;

                // Skip control-flow keywords that match the method pattern
                if (name is "if" or "for" or "foreach" or "while" or "switch" or "catch" or "using" or "return" or "lock" or "throw")
                    continue;

                var visibility = ExtractVisibility(trimmed);

                symbols.Add(new CodeSymbol
                {
                    Name = name,
                    Kind = CodeSymbolKind.Method,
                    Language = CodeLanguage.CSharp,
                    FilePath = filePath,
                    Line = i + 1,
                    Column = line.Length - line.TrimStart().Length + 1,
                    Visibility = visibility,
                    IsStatic = trimmed.Contains("static ", StringComparison.Ordinal),
                    IsAbstract = trimmed.Contains("abstract ", StringComparison.Ordinal),
                });
                continue;
            }

            var propMatch = CSharpPropertyPattern().Match(trimmed);
            if (propMatch.Success)
            {
                var name = propMatch.Groups[1].Value;
                var visibility = ExtractVisibility(trimmed);

                symbols.Add(new CodeSymbol
                {
                    Name = name,
                    Kind = CodeSymbolKind.Property,
                    Language = CodeLanguage.CSharp,
                    FilePath = filePath,
                    Line = i + 1,
                    Column = line.Length - line.TrimStart().Length + 1,
                    Visibility = visibility,
                    IsStatic = trimmed.Contains("static ", StringComparison.Ordinal),
                });
            }
        }

        return symbols;
    }

    private static List<CodeSymbol> ExtractTsSymbols(string filePath, string[] lines, CodeLanguage lang)
    {
        var symbols = new List<CodeSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            if (string.IsNullOrWhiteSpace(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                trimmed.StartsWith('*'))
                continue;

            var typeMatch = TsTypePattern().Match(trimmed);
            if (typeMatch.Success)
            {
                var name = typeMatch.Groups[1].Value;
                var kind = ParseTsTypeKind(trimmed);
                var isExport = trimmed.Contains("export", StringComparison.Ordinal);

                symbols.Add(new CodeSymbol
                {
                    Name = name,
                    Kind = kind,
                    Language = lang,
                    FilePath = filePath,
                    Line = i + 1,
                    Column = line.Length - line.TrimStart().Length + 1,
                    Visibility = isExport ? "export" : null,
                    IsAbstract = trimmed.Contains("abstract ", StringComparison.Ordinal),
                });
                continue;
            }

            var funcMatch = TsFunctionPattern().Match(trimmed);
            if (funcMatch.Success)
            {
                symbols.Add(new CodeSymbol
                {
                    Name = funcMatch.Groups[1].Value,
                    Kind = CodeSymbolKind.Function,
                    Language = lang,
                    FilePath = filePath,
                    Line = i + 1,
                    Column = line.Length - line.TrimStart().Length + 1,
                    Visibility = trimmed.Contains("export", StringComparison.Ordinal) ? "export" : null,
                });
                continue;
            }

            var arrowMatch = TsArrowFunctionPattern().Match(trimmed);
            if (arrowMatch.Success)
            {
                symbols.Add(new CodeSymbol
                {
                    Name = arrowMatch.Groups[1].Value,
                    Kind = CodeSymbolKind.Function,
                    Language = lang,
                    FilePath = filePath,
                    Line = i + 1,
                    Column = line.Length - line.TrimStart().Length + 1,
                    Visibility = trimmed.Contains("export", StringComparison.Ordinal) ? "export" : null,
                });
                continue;
            }

            // Only match module-level variables (no leading whitespace)
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                var varMatch = TsVariablePattern().Match(trimmed);
                if (varMatch.Success)
                {
                    var name = varMatch.Groups[1].Value;
                    if (name is not "if" and not "for" and not "while" and not "return")
                    {
                        symbols.Add(new CodeSymbol
                        {
                            Name = name,
                            Kind = trimmed.Contains("const ", StringComparison.Ordinal) ? CodeSymbolKind.Constant : CodeSymbolKind.Variable,
                            Language = lang,
                            FilePath = filePath,
                            Line = i + 1,
                            Column = 1,
                            Visibility = trimmed.Contains("export", StringComparison.Ordinal) ? "export" : null,
                        });
                    }
                }
            }
        }

        return symbols;
    }

    private static List<CodeSymbol> ExtractPythonSymbols(string filePath, string[] lines)
    {
        var symbols = new List<CodeSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
                continue;

            var symMatch = PythonSymbolPattern().Match(trimmed);
            if (symMatch.Success)
            {
                var name = symMatch.Groups[1].Value;
                var kind = trimmed.StartsWith("class", StringComparison.Ordinal) ? CodeSymbolKind.Class : CodeSymbolKind.Function;

                symbols.Add(new CodeSymbol
                {
                    Name = name,
                    Kind = kind,
                    Language = CodeLanguage.Python,
                    FilePath = filePath,
                    Line = i + 1,
                    Column = line.Length - line.TrimStart().Length + 1,
                });
                continue;
            }

            // Module-level variables only (no indentation)
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                var varMatch = PythonModuleVarPattern().Match(trimmed);
                if (varMatch.Success)
                {
                    var name = varMatch.Groups[1].Value;
                    if (name != "_" && !name.StartsWith("__", StringComparison.Ordinal))
                    {
                        symbols.Add(new CodeSymbol
                        {
                            Name = name,
                            Kind = name == name.ToUpperInvariant() ? CodeSymbolKind.Constant : CodeSymbolKind.Variable,
                            Language = CodeLanguage.Python,
                            FilePath = filePath,
                            Line = i + 1,
                            Column = 1,
                        });
                    }
                }
            }
        }

        return symbols;
    }

    private static FunctionSymbol[] ExtractFunctions(string filePath, string[] lines, string text, CodeLanguage lang)
    {
        return lang switch
        {
            CodeLanguage.CSharp => ExtractCSharpFunctions(filePath, lines, text),
            CodeLanguage.TypeScript or CodeLanguage.JavaScript => ExtractTsFunctions(filePath, lines, text, lang),
            CodeLanguage.Python => ExtractPythonFunctions(filePath, lines),
            _ => [],
        };
    }

    private static FunctionSymbol[] ExtractCSharpFunctions(string filePath, string[] lines, string text)
    {
        var functions = new List<FunctionSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();

            if (string.IsNullOrWhiteSpace(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                trimmed.StartsWith('*'))
                continue;

            var match = CSharpMethodPattern().Match(trimmed);
            if (!match.Success)
                continue;

            var name = match.Groups[1].Value;
            if (name is "if" or "for" or "foreach" or "while" or "switch" or "catch" or "using" or "return" or "lock" or "throw")
                continue;

            var parameters = match.Groups[2].Value;
            var paramCount = string.IsNullOrWhiteSpace(parameters) ? 0 : parameters.Split(',').Length;
            var body = ExtractBraceBody(lines, i);

            functions.Add(new FunctionSymbol
            {
                Name = name,
                Kind = CodeSymbolKind.Method,
                Language = CodeLanguage.CSharp,
                FilePath = filePath,
                Line = i + 1,
                Column = lines[i].Length - trimmed.Length + 1,
                EndLine = body.EndLine > 0 ? body.EndLine : null,
                Visibility = ExtractVisibility(trimmed),
                IsStatic = trimmed.Contains("static ", StringComparison.Ordinal),
                IsAsync = trimmed.Contains("async ", StringComparison.Ordinal),
                ParameterCount = paramCount,
                CyclomaticComplexity = CountComplexity(body.Text) + 1,
                NestingDepth = CountNestingDepth(body.Text),
                LinesOfCode = body.LineCount,
                Signature = trimmed.TrimEnd('{').Trim(),
            });
        }

        return functions.ToArray();
    }

    private static FunctionSymbol[] ExtractTsFunctions(string filePath, string[] lines, string text, CodeLanguage lang)
    {
        var functions = new List<FunctionSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();

            if (string.IsNullOrWhiteSpace(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                trimmed.StartsWith('*'))
                continue;

            string? name = null;
            var paramCount = 0;
            var isAsync = false;

            var funcMatch = TsFunctionPattern().Match(trimmed);
            if (funcMatch.Success)
            {
                name = funcMatch.Groups[1].Value;
                var parameters = funcMatch.Groups[2].Value;
                paramCount = string.IsNullOrWhiteSpace(parameters) ? 0 : parameters.Split(',').Length;
                isAsync = trimmed.Contains("async ", StringComparison.Ordinal);
            }
            else
            {
                var arrowMatch = TsArrowFunctionPattern().Match(trimmed);
                if (arrowMatch.Success)
                {
                    name = arrowMatch.Groups[1].Value;
                    isAsync = trimmed.Contains("async", StringComparison.Ordinal);
                }
            }

            if (name is null)
                continue;

            var body = ExtractBraceBody(lines, i);

            functions.Add(new FunctionSymbol
            {
                Name = name,
                Kind = CodeSymbolKind.Function,
                Language = lang,
                FilePath = filePath,
                Line = i + 1,
                Column = lines[i].Length - trimmed.Length + 1,
                EndLine = body.EndLine > 0 ? body.EndLine : null,
                Visibility = trimmed.Contains("export", StringComparison.Ordinal) ? "export" : null,
                IsAsync = isAsync,
                ParameterCount = paramCount,
                CyclomaticComplexity = CountComplexity(body.Text) + 1,
                NestingDepth = CountNestingDepth(body.Text),
                LinesOfCode = body.LineCount,
                Signature = trimmed.TrimEnd('{').Trim(),
            });
        }

        return functions.ToArray();
    }

    private static FunctionSymbol[] ExtractPythonFunctions(string filePath, string[] lines)
    {
        var functions = new List<FunctionSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();

            if (!trimmed.StartsWith("def ", StringComparison.Ordinal))
                continue;

            var match = PythonSymbolPattern().Match(trimmed);
            if (!match.Success)
                continue;

            var name = match.Groups[1].Value;
            var indent = lines[i].Length - trimmed.Length;

            // Count body lines (indented more than the def line)
            var bodyLines = 0;
            var bodyText = new List<string>();
            for (var j = i + 1; j < lines.Length; j++)
            {
                var nextLine = lines[j];
                if (string.IsNullOrWhiteSpace(nextLine))
                {
                    bodyLines++;
                    bodyText.Add(nextLine);
                    continue;
                }

                var nextIndent = nextLine.Length - nextLine.TrimStart().Length;
                if (nextIndent <= indent)
                    break;

                bodyLines++;
                bodyText.Add(nextLine);
            }

            var bodyContent = string.Join('\n', bodyText);
            var isAsync = trimmed.Contains("async ", StringComparison.Ordinal) ||
                          (i > 0 && lines[i - 1].TrimStart().StartsWith("async", StringComparison.Ordinal));

            // Extract params from def line
            var parenStart = trimmed.IndexOf('(');
            var parenEnd = trimmed.IndexOf(')');
            var paramCount = 0;
            if (parenStart >= 0 && parenEnd > parenStart)
            {
                var paramStr = trimmed[(parenStart + 1)..parenEnd];
                if (!string.IsNullOrWhiteSpace(paramStr))
                {
                    paramCount = paramStr.Split(',').Length;
                    // Exclude 'self' and 'cls' from parameter count
                    if (paramStr.TrimStart().StartsWith("self", StringComparison.Ordinal) ||
                        paramStr.TrimStart().StartsWith("cls", StringComparison.Ordinal))
                        paramCount--;
                }
            }

            functions.Add(new FunctionSymbol
            {
                Name = name,
                Kind = CodeSymbolKind.Function,
                Language = CodeLanguage.Python,
                FilePath = filePath,
                Line = i + 1,
                Column = indent + 1,
                EndLine = bodyLines > 0 ? i + 1 + bodyLines : null,
                IsAsync = isAsync,
                ParameterCount = Math.Max(0, paramCount),
                CyclomaticComplexity = CountComplexity(bodyContent) + 1,
                NestingDepth = CountPythonNestingDepth(bodyText, indent),
                LinesOfCode = bodyLines,
                Signature = trimmed.TrimEnd(':').Trim(),
            });
        }

        return functions.ToArray();
    }

    private static List<TypeSymbol> ExtractTypes(string filePath, string[] lines, string text, CodeLanguage lang)
    {
        return lang switch
        {
            CodeLanguage.CSharp => ExtractCSharpTypes(filePath, lines),
            CodeLanguage.TypeScript or CodeLanguage.JavaScript => ExtractTsTypes(filePath, lines, lang),
            CodeLanguage.Python => ExtractPythonTypes(filePath, lines),
            _ => [],
        };
    }

    private static List<TypeSymbol> ExtractCSharpTypes(string filePath, string[] lines)
    {
        var types = new List<TypeSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();

            if (string.IsNullOrWhiteSpace(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                trimmed.StartsWith('*'))
                continue;

            var match = CSharpTypePattern().Match(trimmed);
            if (!match.Success)
                continue;

            var name = match.Groups[1].Value;
            var kind = ParseCSharpTypeKind(trimmed);
            var body = ExtractBraceBody(lines, i);

            // Count members inside the type body
            var methodCount = 0;
            var propertyCount = 0;
            var fieldCount = 0;

            if (body.Text.Length > 0)
            {
                var bodyLines = body.Text.Split('\n');
                foreach (var bodyLine in bodyLines)
                {
                    var bodyTrimmed = bodyLine.TrimStart();
                    if (CSharpMethodPattern().IsMatch(bodyTrimmed))
                    {
                        var methodName = CSharpMethodPattern().Match(bodyTrimmed).Groups[1].Value;
                        if (methodName is not "if" and not "for" and not "foreach" and not "while" and not "switch" and not "catch" and not "using" and not "return" and not "lock" and not "throw")
                            methodCount++;
                    }
                    else if (CSharpPropertyPattern().IsMatch(bodyTrimmed))
                    {
                        propertyCount++;
                    }
                    else if (bodyTrimmed.Contains(';') && !bodyTrimmed.StartsWith("//", StringComparison.Ordinal))
                    {
                        // Simple heuristic: lines with semicolons that aren't methods/properties could be fields
                        if (bodyTrimmed.Contains("private ", StringComparison.Ordinal) ||
                            bodyTrimmed.Contains("protected ", StringComparison.Ordinal) ||
                            bodyTrimmed.Contains("internal ", StringComparison.Ordinal) ||
                            bodyTrimmed.Contains("public ", StringComparison.Ordinal) ||
                            bodyTrimmed.Contains("readonly ", StringComparison.Ordinal))
                        {
                            if (!bodyTrimmed.Contains('('))
                                fieldCount++;
                        }
                    }
                }
            }

            // Extract base type and interfaces
            string? baseType = null;
            var interfaces = Array.Empty<string>();
            var colonIdx = trimmed.IndexOf(':');
            if (colonIdx > 0)
            {
                var inheritance = trimmed[(colonIdx + 1)..].Trim().TrimEnd('{').Trim();
                var parts = inheritance.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length > 0)
                {
                    baseType = parts[0].Trim();
                    if (parts.Length > 1)
                        interfaces = parts[1..].Select(p => p.Trim()).ToArray();
                }
            }

            types.Add(new TypeSymbol
            {
                Name = name,
                Kind = kind,
                Language = CodeLanguage.CSharp,
                FilePath = filePath,
                Line = i + 1,
                Column = lines[i].Length - trimmed.Length + 1,
                EndLine = body.EndLine > 0 ? body.EndLine : null,
                Visibility = ExtractVisibility(trimmed),
                IsStatic = trimmed.Contains("static ", StringComparison.Ordinal),
                IsAbstract = trimmed.Contains("abstract ", StringComparison.Ordinal),
                TypeKind = kind.ToString().ToLowerInvariant(),
                MemberCount = methodCount + propertyCount + fieldCount,
                MethodCount = methodCount,
                PropertyCount = propertyCount,
                FieldCount = fieldCount,
                BaseType = baseType,
                Interfaces = interfaces,
            });
        }

        return types;
    }

    private static List<TypeSymbol> ExtractTsTypes(string filePath, string[] lines, CodeLanguage lang)
    {
        var types = new List<TypeSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();

            if (string.IsNullOrWhiteSpace(trimmed) ||
                trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                trimmed.StartsWith('*'))
                continue;

            var match = TsTypePattern().Match(trimmed);
            if (!match.Success)
                continue;

            var name = match.Groups[1].Value;
            var kind = ParseTsTypeKind(trimmed);
            var body = ExtractBraceBody(lines, i);

            var methodCount = 0;
            var propertyCount = 0;

            if (body.Text.Length > 0)
            {
                var bodyLines = body.Text.Split('\n');
                foreach (var bodyLine in bodyLines)
                {
                    var bodyTrimmed = bodyLine.TrimStart();
                    if (string.IsNullOrWhiteSpace(bodyTrimmed))
                        continue;

                    if (bodyTrimmed.Contains('(') && !bodyTrimmed.StartsWith("//", StringComparison.Ordinal))
                        methodCount++;
                    else if (bodyTrimmed.Contains(':') && !bodyTrimmed.StartsWith("//", StringComparison.Ordinal))
                        propertyCount++;
                }
            }

            types.Add(new TypeSymbol
            {
                Name = name,
                Kind = kind,
                Language = lang,
                FilePath = filePath,
                Line = i + 1,
                Column = lines[i].Length - trimmed.Length + 1,
                EndLine = body.EndLine > 0 ? body.EndLine : null,
                Visibility = trimmed.Contains("export", StringComparison.Ordinal) ? "export" : null,
                IsAbstract = trimmed.Contains("abstract ", StringComparison.Ordinal),
                TypeKind = kind.ToString().ToLowerInvariant(),
                MemberCount = methodCount + propertyCount,
                MethodCount = methodCount,
                PropertyCount = propertyCount,
            });
        }

        return types;
    }

    private static List<TypeSymbol> ExtractPythonTypes(string filePath, string[] lines)
    {
        var types = new List<TypeSymbol>();

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();

            if (!trimmed.StartsWith("class ", StringComparison.Ordinal))
                continue;

            var match = PythonSymbolPattern().Match(trimmed);
            if (!match.Success)
                continue;

            var name = match.Groups[1].Value;
            var indent = lines[i].Length - trimmed.Length;
            var methodCount = 0;
            var propertyCount = 0;
            var endLine = i + 1;

            for (var j = i + 1; j < lines.Length; j++)
            {
                var nextLine = lines[j];
                if (string.IsNullOrWhiteSpace(nextLine))
                {
                    endLine = j + 1;
                    continue;
                }

                var nextIndent = nextLine.Length - nextLine.TrimStart().Length;
                if (nextIndent <= indent)
                    break;

                endLine = j + 1;
                var nextTrimmed = nextLine.TrimStart();

                if (nextTrimmed.StartsWith("def ", StringComparison.Ordinal))
                    methodCount++;
                else if (nextTrimmed.Contains("@property", StringComparison.Ordinal))
                    propertyCount++;
            }

            // Extract base class
            string? baseType = null;
            var parenStart = trimmed.IndexOf('(');
            var parenEnd = trimmed.IndexOf(')');
            if (parenStart >= 0 && parenEnd > parenStart)
            {
                baseType = trimmed[(parenStart + 1)..parenEnd].Trim();
                if (string.IsNullOrEmpty(baseType))
                    baseType = null;
            }

            types.Add(new TypeSymbol
            {
                Name = name,
                Kind = CodeSymbolKind.Class,
                Language = CodeLanguage.Python,
                FilePath = filePath,
                Line = i + 1,
                Column = indent + 1,
                EndLine = endLine,
                TypeKind = "class",
                MemberCount = methodCount + propertyCount,
                MethodCount = methodCount,
                PropertyCount = propertyCount,
                BaseType = baseType,
            });
        }

        return types;
    }

    private static CodeSymbolKind ParseCSharpTypeKind(string line)
    {
        if (line.Contains(" interface ", StringComparison.Ordinal) || line.StartsWith("interface ", StringComparison.Ordinal))
            return CodeSymbolKind.Interface;
        if (line.Contains(" struct ", StringComparison.Ordinal) || line.StartsWith("struct ", StringComparison.Ordinal))
            return CodeSymbolKind.Struct;
        if (line.Contains(" enum ", StringComparison.Ordinal) || line.StartsWith("enum ", StringComparison.Ordinal))
            return CodeSymbolKind.Enum;
        if (line.Contains(" record ", StringComparison.Ordinal) || line.StartsWith("record ", StringComparison.Ordinal))
            return CodeSymbolKind.Record;
        return CodeSymbolKind.Class;
    }

    private static CodeSymbolKind ParseTsTypeKind(string line)
    {
        if (line.Contains("interface ", StringComparison.Ordinal))
            return CodeSymbolKind.Interface;
        if (line.Contains("enum ", StringComparison.Ordinal))
            return CodeSymbolKind.Enum;
        return CodeSymbolKind.Class;
    }

    private static string? ExtractVisibility(string line)
    {
        if (line.Contains("public ", StringComparison.Ordinal))
            return "public";
        if (line.Contains("private ", StringComparison.Ordinal))
            return "private";
        if (line.Contains("protected ", StringComparison.Ordinal))
            return "protected";
        if (line.Contains("internal ", StringComparison.Ordinal))
            return "internal";
        return null;
    }

    private static (string Text, int LineCount, int EndLine) ExtractBraceBody(string[] lines, int startLine)
    {
        // Find the opening brace
        var braceDepth = 0;
        var foundOpen = false;
        var bodyStart = -1;
        var bodyEnd = -1;

        for (var i = startLine; i < lines.Length; i++)
        {
            var line = lines[i];
            for (var c = 0; c < line.Length; c++)
            {
                if (line[c] == '{')
                {
                    braceDepth++;
                    if (!foundOpen)
                    {
                        foundOpen = true;
                        bodyStart = i + 1;
                    }
                }
                else if (line[c] == '}')
                {
                    braceDepth--;
                    if (braceDepth == 0 && foundOpen)
                    {
                        bodyEnd = i;
                        goto Done;
                    }
                }
            }
        }

    Done:
        if (!foundOpen || bodyStart < 0 || bodyEnd < 0 || bodyStart > bodyEnd)
            return ("", 0, 0);

        var bodyLines = lines[bodyStart..bodyEnd];
        return (string.Join('\n', bodyLines), bodyLines.Length, bodyEnd + 1);
    }

    private static int CountComplexity(string source)
    {
        return ComplexityKeywordPattern().Matches(source).Count;
    }

    private static int CountNestingDepth(string source)
    {
        var maxDepth = 0;
        var currentDepth = 0;

        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '{')
            {
                currentDepth++;
                if (currentDepth > maxDepth)
                    maxDepth = currentDepth;
            }
            else if (source[i] == '}')
            {
                currentDepth--;
            }
        }

        return maxDepth;
    }

    private static int CountPythonNestingDepth(List<string> bodyLines, int baseIndent)
    {
        var maxDepth = 0;

        foreach (var line in bodyLines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var indent = line.Length - line.TrimStart().Length;
            var relativeDepth = (indent - baseIndent) / 4; // Assume 4-space indentation
            if (relativeDepth > maxDepth)
                maxDepth = relativeDepth;
        }

        return maxDepth;
    }

    private static IEnumerable<CodeSymbol> SortSymbols(
        IEnumerable<CodeSymbol> symbols, CodeSortField sort, bool descending)
    {
        IOrderedEnumerable<CodeSymbol> ordered = sort switch
        {
            CodeSortField.Name => symbols.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
            CodeSortField.Kind => symbols.OrderBy(s => s.Kind),
            CodeSortField.File => symbols.OrderBy(s => s.FilePath, StringComparer.OrdinalIgnoreCase),
            CodeSortField.Line => symbols.OrderBy(s => s.Line),
            CodeSortField.References => symbols.OrderBy(s => s.ReferenceCount ?? 0),
            _ => symbols.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
        };

        return descending ? ordered.Reverse() : ordered;
    }
}
