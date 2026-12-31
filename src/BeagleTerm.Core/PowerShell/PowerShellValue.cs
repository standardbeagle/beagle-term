using System.Management.Automation.Language;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Whether a line typed in bash mode is PowerShell because one of its commands starts from a value:
/// <c>$sel | Stop-Process</c>, <c>[pscustomobject]@{ Name = 'a'; Count = 1 }</c>.
///
/// <para>
/// Bash reads the first as running the program <c>$sel</c> names, which is none, so the line did nothing and still
/// succeeded, and it is the line a grid's own "Pipe to…" button starts. The second it cuts in two at the <c>;</c>.
/// </para>
/// </summary>
internal static class PowerShellValue
{
    /// <summary>The variable that holds the rows ticked in a grid. Nothing in bash sets it.</summary>
    internal const string Selection = "sel";

    /// <summary>
    /// <c>$rows | Stop-Process</c> pipes objects; <c>$CMD | grep x</c> runs what <c>$CMD</c> names and stays bash.
    /// </summary>
    private static readonly Regex Cmdlet = new(@"^(?:[a-z.]+\\)?[a-z]+-[a-z]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool In(string line)
    {
        if (!line.Contains('$') && !line.Contains('[')) return false;
        var ast = Parser.ParseInput(line, out _, out var errors);
        // What PowerShell cannot read (a here-document with such a line in its text) is not handed to it.
        if (errors.Length > 0 || ast.EndBlock is null) return false;
        return ast.EndBlock.Statements.OfType<PipelineAst>().Any(StartsFromValue);
    }

    private static bool StartsFromValue(PipelineAst pipeline) =>
        pipeline.PipelineElements[0] is CommandExpressionAst first && first.Expression switch
        {
            VariableExpressionAst variable => IsPiped(variable, pipeline),
            // `[type]@{ … }`; to bash `[` is a command only with a space after it.
            ConvertExpressionAst => true,
            _ => false,
        };

    private static bool IsPiped(VariableExpressionAst variable, PipelineAst pipeline) =>
        pipeline.PipelineElements.Count > 1
        && (string.Equals(variable.VariablePath.UserPath, Selection, StringComparison.OrdinalIgnoreCase)
            || pipeline.PipelineElements[1] is CommandAst next && next.GetCommandName() is { } name && Cmdlet.IsMatch(name));
}
