using System.Management.Automation.Language;

namespace BeagleTerm.PowerShell.Forms;

/// <summary>
/// The reverse of <see cref="CommandLineBuilder"/>: a typed command line as the command it runs and the values its
/// parameters were given, so "Form" on a line already typed (or already run) opens prefilled. Binding is PowerShell's
/// own (<see cref="StaticParameterBinder"/>), so a positional argument lands on the parameter it really binds to.
/// Literals come back as values; anything else as <c>{ "$expr": "…" }</c>, the text as typed.
/// </summary>
public static class CommandLineValues
{
    public sealed record Parsed(string Command, Dictionary<string, object?> Values, bool FromSelection);

    /// <summary>
    /// The first command of <paramref name="line"/> and its values; null when the line holds no command. Resolving
    /// positional binding reads the command's metadata, so the caller holds the gate and has set the default runspace.
    /// </summary>
    public static Parsed? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > 16 * 1024) return null;
        var ast = Parser.ParseInput(line, out _, out _);
        if (ast.EndBlock?.Statements.FirstOrDefault() is not PipelineAst pipeline) return null;

        // `$sel | Cmd …`: the form's pipeline parameter takes the selection.
        var fromSelection = pipeline.PipelineElements.Count == 2
            && pipeline.PipelineElements[0] is CommandExpressionAst { Expression: VariableExpressionAst v }
            && string.Equals(v.VariablePath.UserPath, "sel", StringComparison.OrdinalIgnoreCase);
        var command = pipeline.PipelineElements.OfType<CommandAst>().FirstOrDefault();
        if (command?.GetCommandName() is not { Length: > 0 } name) return null;

        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        StaticBindingResult? binding = null;
        try { binding = StaticParameterBinder.BindCommand(command, resolve: true); }
        catch (Exception) { /* unresolvable: no values, the form still opens */ }
        if (binding is not null)
        {
            foreach (var (parameter, bound) in binding.BoundParameters)
            {
                if (bound.ConstantValue is bool b && bound.Value is CommandParameterAst) values[parameter] = b; // a switch
                else values[parameter] = ValueOf(bound.Value);
            }
        }
        return new Parsed(name, values, fromSelection);
    }

    internal static object? ValueOf(Ast? ast) => ast switch
    {
        null => true,
        CommandParameterAst { Argument: null } => true,
        CommandParameterAst { Argument: { } arg } => ValueOf(arg),
        StringConstantExpressionAst s => s.Value,
        ConstantExpressionAst { Value: int or long or double or decimal } c => c.Value,
        VariableExpressionAst { VariablePath.UserPath: var p } when p.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
        VariableExpressionAst { VariablePath.UserPath: var p } when p.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
        ArrayLiteralAst a when a.Elements.All(e => e is StringConstantExpressionAst or ConstantExpressionAst) =>
            a.Elements.Select(ValueOf).ToList(),
        _ => new Dictionary<string, object?> { ["$expr"] = ast.Extent.Text },
    };
}
