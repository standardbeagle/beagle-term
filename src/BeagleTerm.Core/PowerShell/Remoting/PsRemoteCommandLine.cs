using System.Management.Automation.Language;

namespace BeagleTerm.PowerShell.Remoting;

/// <summary>
/// A typed command line as plain command invocations, for an endpoint that runs commands only.
///
/// <para>
/// A JEA endpoint (session type RestrictedRemoteServer) runs in <c>NoLanguage</c> mode: it accepts a
/// pipeline built with <c>AddCommand</c> / <c>AddParameter</c> / <c>AddArgument</c> and refuses ANY
/// script — <c>AddScript("Get-Date")</c> included, with "The syntax is not supported by this
/// runspace". So the line is parsed HERE, with this machine's parser (which needs no runspace), and
/// sent as invocations. What can be sent that way: a pipeline of commands whose arguments are
/// literals — barewords, quoted strings without expansion, numbers, <c>$true</c> / <c>$false</c> /
/// <c>$null</c>, and comma lists of those. Anything else is the language the endpoint forbids, and is
/// refused here with the reason rather than sent to be refused there.
/// </para>
///
/// <para>
/// A parameter given without <c>:</c> takes the literal after it as its value (<c>-Format o</c>);
/// without one it is a switch. A switch directly followed by a positional argument therefore needs
/// the colon form (<c>-Force:$true C:\</c>): the endpoint's parameter metadata is not consulted.
/// </para>
/// </summary>
public static class PsRemoteCommandLine
{
    /// <summary>One command of the pipeline: its name, then each parameter (null name = positional).</summary>
    public sealed record Invocation(string Command, IReadOnlyList<(string? Name, object? Value, bool IsSwitch)> Arguments);

    /// <summary>The pipeline <paramref name="line"/> stands for, or a <see cref="PsRemoteException"/> saying why it cannot be sent.</summary>
    public static IReadOnlyList<Invocation> Parse(string line, string hostLabel)
    {
        var ast = Parser.ParseInput(line ?? "", out _, out var errors);
        if (errors.Length > 0) throw Refuse(hostLabel, $"it does not parse ({errors[0].Message.TrimEnd('.')})");
        if (ast.BeginBlock is not null || ast.ProcessBlock is not null || ast.DynamicParamBlock is not null
            || ast.ParamBlock is not null)
            throw Refuse(hostLabel, "it declares a script");
        var statements = ast.EndBlock?.Statements ?? [];
        if (statements.Count == 0) throw Refuse(hostLabel, "there is no command in it");
        if (statements.Count > 1) throw Refuse(hostLabel, "it has more than one statement (';' or a new line)");
        if (statements[0] is not PipelineAst pipeline)
            throw Refuse(hostLabel, "it is not a command");

        var result = new List<Invocation>(pipeline.PipelineElements.Count);
        foreach (var element in pipeline.PipelineElements)
        {
            if (element is not CommandAst command)
                throw Refuse(hostLabel, $"'{element.Extent.Text}' is an expression, not a command");
            if (command.InvocationOperator != TokenKind.Unknown)
                throw Refuse(hostLabel, "it uses the call operator (& or .)");
            if (command.Redirections.Count > 0)
                throw Refuse(hostLabel, "it redirects output");
            if (command.CommandElements[0] is not StringConstantExpressionAst name)
                throw Refuse(hostLabel, "the command name is not a plain word");

            var args = new List<(string?, object?, bool)>();
            var elements = command.CommandElements;
            for (var i = 1; i < elements.Count; i++)
            {
                if (elements[i] is CommandParameterAst parameter)
                {
                    if (parameter.Argument is not null)
                        args.Add((parameter.ParameterName, Literal(parameter.Argument, hostLabel), false));
                    else if (i + 1 < elements.Count && elements[i + 1] is not CommandParameterAst)
                        args.Add((parameter.ParameterName, Literal(elements[++i], hostLabel), false));
                    else
                        args.Add((parameter.ParameterName, null, true));
                }
                else
                {
                    args.Add((null, Literal(elements[i], hostLabel), false));
                }
            }
            result.Add(new Invocation(name.Value, args));
        }
        return result;
    }

    /// <summary>Builds <paramref name="line"/> onto <paramref name="ps"/> as invocations only — never a script.</summary>
    public static void AddTo(System.Management.Automation.PowerShell ps, string line, string hostLabel)
    {
        foreach (var invocation in Parse(line, hostLabel))
        {
            ps.AddCommand(invocation.Command);
            foreach (var (name, value, isSwitch) in invocation.Arguments)
            {
                if (name is null) ps.AddArgument(value);
                else if (isSwitch) ps.AddParameter(name);
                else ps.AddParameter(name, value);
            }
        }
    }

    private static object? Literal(Ast ast, string hostLabel) => ast switch
    {
        StringConstantExpressionAst s => s.Value,
        ConstantExpressionAst c => c.Value,
        VariableExpressionAst v when v.VariablePath.IsUnqualified && v.VariablePath.UserPath.ToLowerInvariant() is var n
            && n is "true" or "false" or "null" => n switch { "true" => true, "false" => false, _ => null },
        ArrayLiteralAst list => list.Elements.Select(e => Literal(e, hostLabel)).ToArray(),
        _ => throw Refuse(hostLabel, $"'{ast.Extent.Text}' is not a literal value"),
    };

    private static PsRemoteException Refuse(string hostLabel, string why) => new(PsRemoteFailure.Unsupported,
        $"The endpoint on {hostLabel} runs commands only (a JEA / no-language endpoint), and this line cannot be " +
        $"sent as one: {why}. Type a command with literal arguments, e.g. Get-Date -Format o.");
}
