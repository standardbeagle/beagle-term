using System.Management.Automation.Language;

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
        var ast = Parser.ParseInput(line, out _, out var errors);
        // `f() { …; }`, `cmd < file`, `if …; then`: PowerShell cannot read it, so it is not PowerShell.
        if (errors.Length > 0) return false;
        var functions = ast.FindAll(node => node is FunctionDefinitionAst, searchNestedScriptBlocks: true)
            .Cast<FunctionDefinitionAst>().ToList();
        if (functions.Count == 0) return false;

        // Handing on the caller's arguments this way is PowerShell's alone, whatever else is in the body.
        if (functions.Any(f => PassesArgumentsOn(f, line))) return true;

        // A bash command in the body (`function ll { ls -la }`) says bash, as it does outside a function.
        if (PowerShellHost.UsesBashBuiltin(transpiled)) return false;

        return functions.Any(f => !ClosesInBash(f)) || LeftAlone(ast, transpiled);
    }

    /// <summary><c>@args</c> or <c>@PSBoundParameters</c> as a word of its own (<c>npm i @args/parser</c> is a package).</summary>
    private static bool PassesArgumentsOn(FunctionDefinitionAst function, string line) =>
        function.Body.Find(node => node is VariableExpressionAst { Splatted: true } splat
            && (splat.VariablePath.UserPath.Equals("args", StringComparison.OrdinalIgnoreCase)
                || splat.VariablePath.UserPath.Equals("PSBoundParameters", StringComparison.OrdinalIgnoreCase))
            && (splat.Extent.EndOffset >= line.Length || " \t\r\n;|&)}".Contains(line[splat.Extent.EndOffset])),
            searchNestedScriptBlocks: true) is not null;

    /// <summary>
    /// Whether bash would see the body end: there <c>}</c> closes it only where a command can start, and after a word
    /// (<c>{ claude --verbose }</c>) it is one more argument. ps-bash closes it anyway.
    /// </summary>
    private static bool ClosesInBash(FunctionDefinitionAst function)
    {
        var body = function.Body.Extent.Text.AsSpan()[..^1].TrimEnd(" \t\r");
        return body.Length == 0 || ";&\n{})".Contains(body[^1]);
    }

    /// <summary>
    /// Whether ps-bash changed no word of any command and only put its stdin handling around each: both languages
    /// then run the same programs with the same arguments, and PowerShell's reading is the one a terminal can follow.
    /// </summary>
    private static bool LeftAlone(ScriptBlockAst ast, string transpiled) =>
        ast.FindAll(node => node is CommandAst, searchNestedScriptBlocks: true)
            .All(command => transpiled.Contains($"try {{ {command.Extent.Text} }} finally", StringComparison.Ordinal));
}
