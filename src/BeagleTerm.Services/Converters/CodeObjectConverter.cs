using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

internal sealed class CodeObjectConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var (kind, widget) = GetObjectKind(psObject);
        if (kind == null)
            return null;

        var displayName = GetDisplayName(psObject);
        var (columns, columnValues) = GetTableColumns(psObject);

        // The complexity report is one object whose widget reads its Functions list; the cell
        // conversion sent at most ten of them as "@{Name=...}" text. Symbols, functions, types and
        // search results are one object per row, and keep the cell conversion.
        return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues,
            structuredPayload: kind == ObjectKind.CodeComplexityReport);
    }

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Contains("BeagleCodeSymbol"))
            return (ObjectKind.CodeSymbolEntry, "codeGrid");
        if (psObject.TypeNames.Contains("BeagleCodeFunction"))
            return (ObjectKind.CodeFunctionEntry, "codeGrid");
        if (psObject.TypeNames.Contains("BeagleCodeType"))
            return (ObjectKind.CodeTypeEntry, "codeGrid");
        if (psObject.TypeNames.Contains("BeagleCodeSearchResult"))
            return (ObjectKind.CodeSearchResult, "codeGrid");
        if (psObject.TypeNames.Contains("BeagleCodeComplexity"))
            return (ObjectKind.CodeComplexityReport, "codeGrid");

        return (null, null);
    }

    private static string GetDisplayName(PSObject psObject)
    {
        if (psObject.TypeNames.Contains("BeagleCodeSymbol"))
        {
            var name = GetPsProperty(psObject, "Name") ?? "?";
            var kind = GetPsProperty(psObject, "Kind") ?? "?";
            var file = GetPsProperty(psObject, "FilePath") ?? "";
            var fileName = System.IO.Path.GetFileName(file);
            var line = GetPsProperty(psObject, "Line") ?? "?";
            return $"{kind} {name} ({fileName}:{line})";
        }

        if (psObject.TypeNames.Contains("BeagleCodeFunction"))
        {
            var name = GetPsProperty(psObject, "Name") ?? "?";
            var complexity = GetPsProperty(psObject, "CyclomaticComplexity") ?? "?";
            var file = GetPsProperty(psObject, "FilePath") ?? "";
            var fileName = System.IO.Path.GetFileName(file);
            var line = GetPsProperty(psObject, "Line") ?? "?";
            return $"{name}() cc={complexity} ({fileName}:{line})";
        }

        if (psObject.TypeNames.Contains("BeagleCodeType"))
        {
            var name = GetPsProperty(psObject, "Name") ?? "?";
            var kind = GetPsProperty(psObject, "Kind") ?? "?";
            var members = GetPsProperty(psObject, "MemberCount") ?? "0";
            return $"{kind} {name} ({members} members)";
        }

        if (psObject.TypeNames.Contains("BeagleCodeSearchResult"))
        {
            var file = GetPsProperty(psObject, "FilePath") ?? "?";
            var fileName = System.IO.Path.GetFileName(file);
            var line = GetPsProperty(psObject, "Line") ?? "?";
            var match = GetPsProperty(psObject, "MatchText") ?? "";
            var truncated = match.Length > 60 ? match[..60] + "..." : match;
            return $"{fileName}:{line} {truncated}";
        }

        if (psObject.TypeNames.Contains("BeagleCodeComplexity"))
        {
            var file = GetPsProperty(psObject, "FilePath") ?? "?";
            var fileName = System.IO.Path.GetFileName(file);
            var totalLines = GetPsProperty(psObject, "TotalLines") ?? "?";
            var maxC = GetPsProperty(psObject, "MaxComplexity") ?? "?";
            return $"{fileName}: {totalLines} lines, max cc={maxC}";
        }

        return "code object";
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(PSObject psObject)
    {
        if (psObject.TypeNames.Contains("BeagleCodeSymbol"))
            return (
                [
                    new ColumnDef { Name = "Name", Label = "Name", Width = 30 },
                    new ColumnDef { Name = "Kind", Label = "Kind", Width = 12 },
                    new ColumnDef { Name = "Language", Label = "Lang", Width = 12 },
                    new ColumnDef { Name = "FilePath", Label = "File", Width = 40 },
                    new ColumnDef { Name = "Line", Label = "Line", Width = 6 },
                    new ColumnDef { Name = "Visibility", Label = "Visibility", Width = 10 },
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "Kind") ?? "",
                    GetPsProperty(psObject, "Language") ?? "",
                    GetPsProperty(psObject, "FilePath") ?? "",
                    GetPsProperty(psObject, "Line") ?? "",
                    GetPsProperty(psObject, "Visibility") ?? "",
                ]);

        if (psObject.TypeNames.Contains("BeagleCodeFunction"))
            return (
                [
                    new ColumnDef { Name = "Name", Label = "Name", Width = 30 },
                    new ColumnDef { Name = "Language", Label = "Lang", Width = 12 },
                    new ColumnDef { Name = "FilePath", Label = "File", Width = 40 },
                    new ColumnDef { Name = "Line", Label = "Line", Width = 6 },
                    new ColumnDef { Name = "CyclomaticComplexity", Label = "CC", Width = 5 },
                    new ColumnDef { Name = "LinesOfCode", Label = "LOC", Width = 6 },
                    new ColumnDef { Name = "ParameterCount", Label = "Params", Width = 7 },
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "Language") ?? "",
                    GetPsProperty(psObject, "FilePath") ?? "",
                    GetPsProperty(psObject, "Line") ?? "",
                    GetPsProperty(psObject, "CyclomaticComplexity") ?? "",
                    GetPsProperty(psObject, "LinesOfCode") ?? "",
                    GetPsProperty(psObject, "ParameterCount") ?? "",
                ]);

        if (psObject.TypeNames.Contains("BeagleCodeType"))
            return (
                [
                    new ColumnDef { Name = "Name", Label = "Name", Width = 30 },
                    new ColumnDef { Name = "Kind", Label = "Kind", Width = 12 },
                    new ColumnDef { Name = "Language", Label = "Lang", Width = 12 },
                    new ColumnDef { Name = "FilePath", Label = "File", Width = 40 },
                    new ColumnDef { Name = "Line", Label = "Line", Width = 6 },
                    new ColumnDef { Name = "MemberCount", Label = "Members", Width = 8 },
                    new ColumnDef { Name = "MethodCount", Label = "Methods", Width = 8 },
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "Kind") ?? "",
                    GetPsProperty(psObject, "Language") ?? "",
                    GetPsProperty(psObject, "FilePath") ?? "",
                    GetPsProperty(psObject, "Line") ?? "",
                    GetPsProperty(psObject, "MemberCount") ?? "",
                    GetPsProperty(psObject, "MethodCount") ?? "",
                ]);

        if (psObject.TypeNames.Contains("BeagleCodeSearchResult"))
            return (
                [
                    new ColumnDef { Name = "FilePath", Label = "File", Width = 40 },
                    new ColumnDef { Name = "Line", Label = "Line", Width = 6 },
                    new ColumnDef { Name = "MatchText", Label = "Match", Width = 60 },
                    new ColumnDef { Name = "EnclosingSymbol", Label = "Symbol", Width = 20 },
                    new ColumnDef { Name = "Language", Label = "Lang", Width = 12 },
                ],
                [
                    GetPsProperty(psObject, "FilePath") ?? "",
                    GetPsProperty(psObject, "Line") ?? "",
                    GetPsProperty(psObject, "MatchText") ?? "",
                    GetPsProperty(psObject, "EnclosingSymbol") ?? "",
                    GetPsProperty(psObject, "Language") ?? "",
                ]);

        if (psObject.TypeNames.Contains("BeagleCodeComplexity"))
            return (
                [
                    new ColumnDef { Name = "FilePath", Label = "File", Width = 40 },
                    new ColumnDef { Name = "Language", Label = "Lang", Width = 12 },
                    new ColumnDef { Name = "TotalLines", Label = "Lines", Width = 7 },
                    new ColumnDef { Name = "CodeLines", Label = "Code", Width = 7 },
                    new ColumnDef { Name = "FunctionCount", Label = "Funcs", Width = 6 },
                    new ColumnDef { Name = "MaxComplexity", Label = "Max CC", Width = 7 },
                    new ColumnDef { Name = "AvgComplexity", Label = "Avg CC", Width = 7 },
                ],
                [
                    GetPsProperty(psObject, "FilePath") ?? "",
                    GetPsProperty(psObject, "Language") ?? "",
                    GetPsProperty(psObject, "TotalLines") ?? "",
                    GetPsProperty(psObject, "CodeLines") ?? "",
                    GetPsProperty(psObject, "FunctionCount") ?? "",
                    GetPsProperty(psObject, "MaxComplexity") ?? "",
                    GetPsProperty(psObject, "AvgComplexity") ?? "",
                ]);

        return ([], []);
    }
}
