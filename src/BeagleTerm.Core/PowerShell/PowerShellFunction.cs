using System.Management.Automation.Language;
using System.Text.RegularExpressions;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Whether a line typed in bash mode defines a PowerShell function: <c>function cdsp { claude --verbose @args }</c>.
///
/// <para>
/// <c>function NAME { … }</c> is spelled alike in both languages, and ps-bash reads it as bash even where bash would
/// not. What it makes of it is many commands around the program (positional parameters, its stdin), so the function no
/// longer looked like a wrapper and the program got no terminal; and <c>@args</c> became that word, so what the user
/// typed after the name never reached the program.
/// </para>
/// </summary>
internal static class PowerShellFunction
{
    /// <param name="line">The line as typed.</param>
    /// <param name="transpiled">What ps-bash made of it.</param>
    internal static bool Defines(string line, string transpiled)
    {
        if (!line.Contains("function", StringComparison.OrdinalIgnoreCase)) return false;
        // `X=1`, `export`, `( … )`: PowerShell has no such commands, whatever else the line holds.
        if (CommandAliasResolver.StartsWithAssignment(line) || PowerShellHost.UsesBashShellState(transpiled)) return false;

        var ast = Parser.ParseInput(line, out _, out var errors);
        // `f() { …; }`, `cmd < file`, `if …; then`: PowerShell cannot read it, so it is not PowerShell.
        if (errors.Length > 0) return false;
        var functions = ast.FindAll(node => node is FunctionDefinitionAst, searchNestedScriptBlocks: true)
            .Cast<FunctionDefinitionAst>().ToList();

        // A body bash would not see the end of is PowerShell's, unless it runs a command of ps-bash's own:
        // `function ll { ls -la }` is bash with its `;` forgotten, which ps-bash allows.
        return functions.Any(f => PassesArgumentsOn(f, line))
            || !PowerShellHost.UsesBashCommand(transpiled) && functions.Any(f => !ClosesInBash(f, line) || ReadsArgs(f, line));
    }

    /// <summary>
    /// <c>@args</c> or <c>@PSBoundParameters</c> as a word of its own (<c>npm i @args/parser</c> is a package). To bash
    /// it is plain text, but nobody hands a program that word: it is how PowerShell passes the caller's arguments on.
    /// </summary>
    private static bool PassesArgumentsOn(FunctionDefinitionAst function, string line) =>
        function.Body.Find(node => node is VariableExpressionAst { Splatted: true } splat
            && (splat.VariablePath.UserPath.Equals("args", StringComparison.OrdinalIgnoreCase)
                || splat.VariablePath.UserPath.Equals("PSBoundParameters", StringComparison.OrdinalIgnoreCase))
            && (char.IsWhiteSpace(line[splat.Extent.EndOffset]) || ";|&)}>".Contains(line[splat.Extent.EndOffset])),
            searchNestedScriptBlocks: true) is not null;

    /// <summary>
    /// <c>$args</c> as a word of its own: the caller's arguments in PowerShell. To bash it is a variable like any other,
    /// one nobody set, unless the line itself names it (<c>args="a b"</c>, <c>read args</c>, <c>for args in …</c>).
    /// </summary>
    private static bool ReadsArgs(FunctionDefinitionAst function, string line) =>
        !BareArgsWord.IsMatch(line)
        && function.Body.Find(node => node is VariableExpressionAst { Splatted: false, Parent: CommandAst } variable
            && variable.Extent.Text == "$args", searchNestedScriptBlocks: true) is not null;

    private static readonly Regex BareArgsWord = new(@"(?<![\w$@{./-])args(?![\w./-])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Whether bash would see the body end. There <c>}</c> closes it only where a command can start; after a
    /// command's words (<c>{ claude --verbose }</c>), with no <c>;</c> or new line between, it is one more argument.
    /// </summary>
    private static bool ClosesInBash(FunctionDefinitionAst function, string line)
    {
        var last = function.Body.EndBlock?.Statements.LastOrDefault();
        if (last is not PipelineAst { PipelineElements: [.., CommandAst] }) return true;
        return line.AsSpan()[last.Extent.EndOffset..(function.Body.Extent.EndOffset - 1)].IndexOfAny(";&\n") >= 0;
    }
}
