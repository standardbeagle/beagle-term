using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using Command = PsBash.Core.Parser.Ast.Command;

namespace BeagleTerm.PowerShell.Xray;

/// <summary>
/// Names the stages of an X-rayed bash line as the user typed them. What runs is its translation
/// (<c>Invoke-BashLs '-la'</c>), which the user never saw; the report carries that text until it is named here.
/// </summary>
public static class XrayTypedStages
{
    /// <summary>
    /// <paramref name="report"/> with the stage texts of <paramref name="typedBash"/>, the bash line its command was
    /// translated from. Unchanged when that line is not one plain pipeline of as many stages as ran (the translation
    /// can add a stage of its own): which typed stage is which is never guessed.
    /// </summary>
    public static XrayReport NamedAsTyped(this XrayReport report, string typedBash)
    {
        if (Split(typedBash) is not { } typed || typed.Count != report.Stages.Count) return report;
        return report with { Stages = report.Stages.Select((stage, i) => stage with { Text = typed[i] }).ToList() };
    }

    /// <summary>
    /// The text of each stage of a bash line, or null when it is not one plain pipeline. ps-bash's own parser and lexer
    /// read it, as they do for the translation, so a <c>|</c> in quotes or in <c>$( … )</c> separates nothing.
    /// </summary>
    internal static IReadOnlyList<string>? Split(string line)
    {
        if (line.Length > PipelineXrayPlan.MaxScriptChars) return null;
        List<BashToken> tokens;
        int stageCount;
        try
        {
            if (BashParser.Parse(line) is not Command.Pipeline { Negated: false, Time: PipelineTime.None } pipeline
                || !pipeline.Commands.All(c => c is Command.Simple))
                return null;
            stageCount = pipeline.Commands.Length;
            tokens = BashLexer.Tokenize(line);
        }
        catch (Exception)
        {
            return null; // not a line ps-bash can read: the names stay those of what ran
        }

        var stages = new List<string>(stageCount);
        int start = -1, end = -1;
        foreach (var token in tokens)
        {
            switch (token.Kind)
            {
                case BashTokenKind.Pipe or BashTokenKind.PipeAmp or BashTokenKind.Eof:
                    if (start < 0) return null;
                    stages.Add(line[start..end]);
                    start = -1;
                    break;
                case BashTokenKind.Newline:
                    break; // after a `|` the line goes on
                case BashTokenKind.Semi or BashTokenKind.Amp:
                    return null;
                default:
                    // A here-document's body is no part of the stage's own line, and a token the lexer rewrote
                    // ($LINENO) does not say where it ends.
                    if (token.HasHereDocBodySpan || string.CompareOrdinal(line, token.Position, token.Value, 0, token.Value.Length) != 0)
                        return null;
                    if (start < 0) start = token.Position;
                    end = token.Position + token.Value.Length;
                    break;
            }
        }
        return stages.Count == stageCount ? stages : null;
    }
}
