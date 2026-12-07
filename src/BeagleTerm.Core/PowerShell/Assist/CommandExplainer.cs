using System.Management.Automation;
using System.Management.Automation.Language;

namespace BeagleTerm.PowerShell.Assist;

/// <summary>What a command line does, stage by stage: each command, what it is, its synopsis, and every argument
/// with the parameter PowerShell binds it to and that parameter's help.</summary>
public sealed class CommandExplanation
{
    public List<ExplainedStage> Stages { get; init; } = [];
    /// <summary>Parse errors, with their position: a line that does not parse is explained as far as it goes.</summary>
    public List<string> Errors { get; init; } = [];
}

public sealed class ExplainedStage
{
    public required string Text { get; init; }
    /// <summary>The command's name, or null for an expression stage (<c>1..10</c>, <c>$x</c>).</summary>
    public string? Command { get; init; }
    public string? CommandType { get; init; }
    public string? AliasOf { get; init; }
    public string? Module { get; init; }
    public string? Synopsis { get; init; }
    /// <summary>The pipe into this stage: what the previous stage's objects bind to, when PowerShell can say.</summary>
    public string? PipelineInput { get; init; }
    public List<ExplainedArgument> Arguments { get; init; } = [];
}

public sealed class ExplainedArgument
{
    /// <summary>The parameter it binds to (resolved through aliases and position), or null when it binds to none.</summary>
    public string? Parameter { get; init; }
    public required string Text { get; init; }
    public bool Positional { get; init; }
    public string? Type { get; init; }
    public string? Description { get; init; }
}

/// <summary>
/// Explains a command line with PowerShell's own parser and static binder plus the command help the session has
/// (<see cref="CommandHelpReader"/>). Reads only — nothing in the line is run. The caller holds the exec gate and has
/// set the thread's default runspace (binding resolves the commands).
/// </summary>
public static class CommandExplainer
{
    public const int MaxStages = 16;
    public const int MaxLineChars = 16 * 1024;

    public static CommandExplanation Explain(string line, CommandHelpReader help, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > MaxLineChars) return new CommandExplanation();
        var ast = Parser.ParseInput(line, out _, out var errors);
        var result = new CommandExplanation
        {
            Errors = errors.Take(5).Select(e => $"{e.Extent.StartLineNumber}:{e.Extent.StartColumnNumber}: {e.Message}").ToList(),
        };

        foreach (var pipeline in ast.FindAll(a => a is PipelineAst { Parent: NamedBlockAst or StatementBlockAst }, searchNestedScriptBlocks: false)
                     .Cast<PipelineAst>())
        {
            for (var i = 0; i < pipeline.PipelineElements.Count; i++)
            {
                if (result.Stages.Count >= MaxStages) return result;
                ct.ThrowIfCancellationRequested();
                var element = pipeline.PipelineElements[i];
                result.Stages.Add(element is CommandAst command
                    ? ExplainCommand(command, help, piped: i > 0, ct)
                    : new ExplainedStage { Text = Clip(element.Extent.Text) });
            }
        }
        return result;
    }

    private static ExplainedStage ExplainCommand(CommandAst command, CommandHelpReader help, bool piped, CancellationToken ct)
    {
        var name = command.GetCommandName();
        var info = name is null ? null : help.ReadCommand(name, ct);

        StaticBindingResult? binding = null;
        try { binding = StaticParameterBinder.BindCommand(command, resolve: true); }
        catch (Exception) { }

        var parameters = info?.ParameterSets.SelectMany(s => s.Parameters)
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, ParameterHelp>(StringComparer.OrdinalIgnoreCase);

        var arguments = new List<ExplainedArgument>();
        if (binding is not null)
        {
            foreach (var (parameter, bound) in binding.BoundParameters)
            {
                parameters.TryGetValue(parameter, out var p);
                var valueAst = bound.Value;
                var index = valueAst is null ? -1 : command.CommandElements.IndexOf(valueAst);
                var isNamed = valueAst is CommandParameterAst || valueAst?.Parent is CommandParameterAst
                    || (index > 0 && command.CommandElements[index - 1] is CommandParameterAst { Argument: null });
                arguments.Add(new ExplainedArgument
                {
                    Parameter = parameter,
                    Text = Clip(valueAst is CommandParameterAst cpa ? cpa.Extent.Text : valueAst?.Extent.Text ?? ""),
                    Positional = !isNamed,
                    Type = p?.Type,
                    Description = p?.Description,
                });
            }
            foreach (var (_, unbound) in binding.BindingExceptions)
            {
                arguments.Add(new ExplainedArgument { Text = Clip(unbound.CommandElement?.Extent.Text ?? ""), Description = Clip(unbound.BindingException?.Message) });
            }
        }

        string? pipelineInput = null;
        if (piped && info is not null)
        {
            var byValue = info.ParameterSets.SelectMany(s => s.Parameters).Where(p => p.ValueFromPipeline)
                .Select(p => "-" + p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            pipelineInput = byValue.Count == 0 ? "takes no pipeline input" : $"objects bind to {string.Join(" or ", byValue.Take(4))}";
        }

        return new ExplainedStage
        {
            Text = Clip(command.Extent.Text),
            Command = info?.Name ?? name,
            CommandType = info?.CommandType,
            AliasOf = info?.AliasOf,
            Module = info?.Module,
            Synopsis = info?.Synopsis,
            PipelineInput = pipelineInput,
            Arguments = arguments,
        };
    }

    private static string Clip(string? text) => CommandHelpReader.Clip(text, 400) ?? "";
}
