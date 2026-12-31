using System.Management.Automation.Language;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Whether a line typed in bash mode is PowerShell because it pipes into a cmdlet with a script block or a list:
/// <c>ls | Where-Object { $_.Length -gt 5 }</c>, <c>ls | Select-Object Name, Length</c>.
///
/// <para>
/// To bash the braces are two plain words, so such a line is valid bash, and transpiled it handed the cmdlet a "{":
/// "A positional parameter cannot be found". ps-bash up to 0.14 refused it as a syntax error, which is what made it run
/// as PowerShell. Nobody means bash by it, and saying so is BeagleTerm's part, not the transpiler's.
/// A comma is a plain character to bash too: <c>Name, Length</c> became the two words "Name," and "Length", and
/// <c>Name,Length</c> one property of that name.
/// </para>
/// </summary>
internal static class PowerShellStage
{
    /// <summary>A cmdlet made for objects, or a short name bash has no use for: any brace outside quotes says it.</summary>
    private static readonly Regex ObjectCmdlet = new(
        @"^(?:[a-z.]+\\)?(?:" + PowerShellHost.ObjectCmdletNames + @"|Invoke-Command)$|^(?:%|\?|where|foreach)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Names of bash commands too, and any other Verb-Noun name (<c>Rename-Item -NewName { … }</c>; programs have such
    /// names as well): only a brace that is a word of its own (<c>sort {a,b}.txt</c> is bash).
    /// </summary>
    private static readonly Regex MaybeBash = new("^(?:sort|group|select|[a-z]+-[a-z]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool In(string line)
    {
        if (!line.Contains('|') || !(line.Contains('{') || line.Contains(','))) return false;
        // PowerShell's own parser tells a script block from a brace in quotes or in a word.
        var ast = Parser.ParseInput(line, out _, out var errors);
        // What PowerShell cannot read (a here-document with such a line in its text) is not handed to it.
        if (errors.Length > 0) return false;
        return ast.FindAll(node => node is PipelineAst, searchNestedScriptBlocks: true)
            .Cast<PipelineAst>()
            .SelectMany(pipeline => pipeline.PipelineElements.Skip(1).OfType<CommandAst>())
            .Any(stage => (TakesScriptBlock(stage) || TakesList(stage)) && !IsAfterEscapedPipe(line, stage));
    }

    private static bool TakesScriptBlock(CommandAst command)
    {
        if (command.GetCommandName() is not { } name) return false;
        var anyBrace = ObjectCmdlet.IsMatch(name);
        if (!anyBrace && !MaybeBash.IsMatch(name)) return false;
        return command.CommandElements.Skip(1)
            .SelectMany(e => e.FindAll(node => node is ScriptBlockExpressionAst or HashtableAst, searchNestedScriptBlocks: false))
            .Any(braces => anyBrace || braces is ScriptBlockExpressionAst && char.IsWhiteSpace(braces.Extent.Text[1]));
    }

    /// <summary><c>Select-Object Name, Length</c>, <c>Sort-Object -Property CPU,Id</c>: only a cmdlet made for objects.</summary>
    private static bool TakesList(CommandAst command) =>
        command.GetCommandName() is { } name && ObjectCmdlet.IsMatch(name)
        && command.CommandElements.Skip(1).Any(e => e is ArrayLiteralAst or CommandParameterAst { Argument: ArrayLiteralAst });

    /// <summary><c>echo a \| Where-Object { b }</c>: to bash that is no pipe, and to PowerShell <c>\</c> is an argument.</summary>
    private static bool IsAfterEscapedPipe(string line, CommandAst stage)
    {
        var pipe = line.LastIndexOf('|', stage.Extent.StartOffset - 1);
        return pipe > 0 && line[pipe - 1] == '\\';
    }
}
