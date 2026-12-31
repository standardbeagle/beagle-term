using System.Management.Automation.Language;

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

    internal static bool In(string line)
    {
        if (!line.Contains('$') && !line.Contains('[')) return false;
        // Bash joins a line that ends in a backslash to the next: `curl \⏎ $URL | …` starts from no value.
        var joined = line.Replace("\\\r\n", "  ").Replace("\\\n", " ");
        var ast = Parser.ParseInput(joined, out _, out var errors);
        // What PowerShell cannot read (a here-document with such a line in its text) is not handed to it.
        if (errors.Length > 0 || ast.EndBlock is null) return false;
        return ast.EndBlock.Statements.SelectMany(Pipelines).Any(StartsFromValue);
    }

    /// <summary>A statement's pipelines: <c>a &amp;&amp; b</c> has two.</summary>
    private static IEnumerable<PipelineAst> Pipelines(StatementAst statement) => statement switch
    {
        PipelineAst pipeline => [pipeline],
        PipelineChainAst chain => Pipelines(chain.LhsPipelineChain).Append(chain.RhsPipeline),
        _ => [],
    };

    private static bool StartsFromValue(PipelineAst pipeline) =>
        pipeline.PipelineElements[0] is CommandExpressionAst first && first.Expression switch
        {
            // `[type]@{ … }`, alone or as a list; to bash `[` is a command only with a space after it.
            ConvertExpressionAst => true,
            ArrayLiteralAst list => list.Elements[0] is ConvertExpressionAst,
            var expression => VariableOf(expression) is { } variable && IsPiped(variable, pipeline),
        };

    /// <summary>The variable an expression reads from: <c>$sel</c>, <c>$sel[0]</c>, <c>$sel.Name</c>.</summary>
    private static VariableExpressionAst? VariableOf(ExpressionAst expression) => expression switch
    {
        VariableExpressionAst variable => variable,
        IndexExpressionAst index => VariableOf(index.Target),
        MemberExpressionAst member => VariableOf(member.Expression),
        _ => null,
    };

    /// <summary>
    /// <c>$rows | Stop-Process</c> pipes objects; <c>$CMD | grep x</c> and <c>$CMD | clang-format</c> run what
    /// <c>$CMD</c> names and stay bash.
    /// </summary>
    private static bool IsPiped(VariableExpressionAst variable, PipelineAst pipeline) =>
        pipeline.PipelineElements.Count > 1
        && (string.Equals(variable.VariablePath.UserPath, Selection, StringComparison.OrdinalIgnoreCase)
            || pipeline.PipelineElements[1] is CommandAst next && next.GetCommandName() is { } name
               && CommandAliasResolver.IsPowerShellCmdletName(name[(name.LastIndexOf('\\') + 1)..]));
}
