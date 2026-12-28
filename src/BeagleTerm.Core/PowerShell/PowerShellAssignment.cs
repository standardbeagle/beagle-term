using System.Management.Automation.Language;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Whether a line typed in bash mode is PowerShell because it assigns to a variable:
/// <c>$t = Read-Host 'token'; "got $($t.Length)"</c>.
///
/// <para>
/// Bash reads <c>$t = …</c> as running the command <c>$t</c> names with the argument <c>=</c>, which nobody means, so
/// such a line is valid bash. Alone it was never taken for bash (<see cref="PowerShellHost.IsGenuineBashTranspilation"/>),
/// but one <c>$( )</c> further on makes the transpiler use a ps-bash helper, and then the whole line ran as bash:
/// "The term '=' is not recognized", with the variable never set and the prompt never asked.
/// </para>
/// </summary>
internal static class PowerShellAssignment
{
    internal static bool In(string line)
    {
        if (!line.Contains('$') || !line.Contains('=')) return false;
        // Bash joins a line that ends in a backslash to the next: `test \⏎ $a = b` compares, it assigns nothing.
        var joined = line.Replace("\\\r\n", "  ").Replace("\\\n", " ");
        var ast = Parser.ParseInput(joined, out _, out var errors);
        // What PowerShell cannot read (a here-document with such a line in its text) is not handed to it.
        if (errors.Length > 0) return false;
        // `NAME=value` and `test $a = b` are commands to PowerShell's parser, and quoted text is text, so neither counts.
        return ast.Find(node => node is AssignmentStatementAst, searchNestedScriptBlocks: true) is not null;
    }
}
