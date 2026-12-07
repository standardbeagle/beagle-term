using System.Management.Automation.Language;

namespace BeagleTerm.PowerShell.Xray;

/// <summary>
/// Decides whether a command line can be X-rayed, and rewrites it so the real run records what each stage emits.
///
/// <para>
/// <b>Capture during the real run, never a re-run.</b> The rewrite inserts a pass-through tap
/// (<see cref="XrayTapCommand"/>, <c>Invoke-BeagleXrayTap</c>) BETWEEN the stages of the one pipeline the line
/// runs. The tap writes every object on unchanged (no enumeration of a collection that arrived as one object), so
/// the pipeline the user typed is the pipeline that runs, once. The last stage is never followed by a tap: its
/// output is the command's own output, recorded by the engine as it streams. That keeps every command's "am I
/// last?" (<c>$MyInvocation.PipelinePosition</c> against <c>PipelineLength</c>) exactly as typed — a bash builtin
/// that formats differently at the end of a pipeline would otherwise change its output.
/// </para>
/// <para>
/// <b>Narrow on purpose.</b> Only a line that is ONE plain pipeline of two or more stages is rewritten; statements
/// that produce no output (an assignment, the exit-code capture suffix, ps-bash's signal-poll trailer) may follow
/// it. Anything else — two pipelines, a chain (<c>&amp;&amp;</c>), a background job, a parse error — runs untouched
/// and simply has no X-ray. A boundary next to a command that is not PowerShell (a native program, a command
/// named by an expression) is never tapped: native-to-native pipes carry bytes, and a tap between them would turn
/// that stream into lines.
/// </para>
/// </summary>
public sealed class PipelineXrayPlan
{
    /// <summary>The tap cmdlet's name; it is registered in every local runspace (<see cref="XrayTapCommand"/>).</summary>
    public const string TapCommandName = "Invoke-BeagleXrayTap";

    /// <summary>The line to run: the original with a tap after every capturable stage.</summary>
    public required string Instrumented { get; init; }

    /// <summary>Each stage's text as typed (or as transpiled), in order.</summary>
    public required IReadOnlyList<string> StageTexts { get; init; }

    /// <summary>
    /// Whether each stage's output is recorded: by a tap after it, or — for the last stage — by the engine.
    /// A stage beside a native program is not.
    /// </summary>
    public required IReadOnlyList<bool> Captured { get; init; }

    /// <summary>
    /// What a command is, as far as tapping goes. <paramref name="name"/> is the command name as typed
    /// (an alias included); true when it is PowerShell (cmdlet, function, filter, script), false for a native
    /// program or a name that resolves to nothing.
    /// </summary>
    public delegate bool IsPowerShellCommand(string name);

    /// <summary>
    /// The plan for <paramref name="script"/>, or null when it is not one plain multi-stage pipeline (or nothing
    /// in it can be tapped).
    /// </summary>
    public static PipelineXrayPlan? TryCreate(string script, IsPowerShellCommand isPowerShell)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(isPowerShell);
        if (script.Length == 0 || script.Length > MaxScriptChars) return null;

        var ast = Parser.ParseInput(script, out _, out var errors);
        if (errors.Length > 0) return null;
        if (ast.ParamBlock is not null || ast.BeginBlock is not null || ast.ProcessBlock is not null
            || ast.DynamicParamBlock is not null || ast.EndBlock is null)
            return null;
        if (ast.EndBlock.Traps is { Count: > 0 }) return null;

        PipelineAst? pipeline = null;
        foreach (var statement in ast.EndBlock.Statements)
        {
            switch (statement)
            {
                case PipelineAst p when pipeline is null:
                    pipeline = p;
                    break;
                case AssignmentStatementAst:
                    // Produces nothing (the exit-code capture suffix is one of these).
                    break;
                case IfStatementAst ifs when IsSignalPollTrailer(ifs):
                    break;
                default:
                    return null;
            }
        }

        if (pipeline is null || pipeline.Background || pipeline.PipelineElements.Count < 2) return null;
        var elements = pipeline.PipelineElements;
        if (elements.Count > MaxStages) return null;

        var tappable = new bool[elements.Count];
        for (var i = 0; i < elements.Count; i++) tappable[i] = IsTappable(elements[i], isPowerShell);

        var captured = new bool[elements.Count];
        // Insert from the end, so earlier offsets stay valid.
        var text = script;
        var anyTap = false;
        for (var i = elements.Count - 2; i >= 0; i--)
        {
            if (!tappable[i] || !tappable[i + 1]) continue;
            var at = elements[i].Extent.EndOffset;
            text = text.Insert(at, $" | {TapCommandName} {i}");
            captured[i] = true;
            anyTap = true;
        }
        if (!anyTap) return null;
        // The last stage's output is the command's output; the engine records it as it streams.
        captured[^1] = true;

        return new PipelineXrayPlan
        {
            Instrumented = text,
            StageTexts = elements.Select(e => e.Extent.Text).ToArray(),
            Captured = captured,
        };
    }

    /// <summary>Longer lines are not parsed for an X-ray: a pasted script is not a pipeline to inspect.</summary>
    internal const int MaxScriptChars = 64 * 1024;

    /// <summary>More stages than this are run untouched (the strip has room for this many).</summary>
    internal const int MaxStages = 32;

    private static bool IsTappable(CommandBaseAst element, IsPowerShellCommand isPowerShell)
    {
        switch (element)
        {
            case CommandExpressionAst:
                // `1..10`, `$list`, `(Get-Process)`, `@(...)`: an expression emits objects into the pipeline.
                return true;
            case CommandAst command:
                // `& $x`, `& (Resolve-BashCommand …)`: what runs is decided when it runs — maybe a native program.
                if (command.InvocationOperator == TokenKind.Dot) return false;
                var name = command.GetCommandName();
                if (string.IsNullOrEmpty(name)) return false;
                try { return isPowerShell(name); }
                catch { return false; }
            default:
                return false;
        }
    }

    // `if ([PsBash.Cmdlets.ShellSignalPoll]::Pending) { Invoke-BashPendingSignals }` — ps-bash's bookkeeping.
    private static bool IsSignalPollTrailer(IfStatementAst ifs) =>
        ifs.ElseClause is null && ifs.Clauses.Count == 1
        && ifs.Clauses[0].Item1.Extent.Text.Contains("ShellSignalPoll", StringComparison.Ordinal);
}
