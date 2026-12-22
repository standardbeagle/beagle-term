using System.Text;
using BeagleTerm.SessionServer.Checks;

namespace BeagleTerm.SessionServer.Work;

/// <summary>
/// How many tests failed or errors were found in the output of a run this daemon did not watch: a background command
/// is kept by the window's backend, so its Checks run does not exist here. Read by the Checks panel's own parser, so
/// the dock and the panel never count one tool in two ways.
/// </summary>
internal sealed record WorkFindings(int Failed, int Errors)
{
    /// <summary>The end of an output is where a tool sums up; more than this is not read.</summary>
    internal const int MaxOutputChars = 64 * 1024;

    /// <param name="cut">Part of the output is missing from the front. Only a tool's own summary counts then.</param>
    public static WorkFindings? Read(string? command, string output, bool cut, IReadOnlyList<ConfiguredRecognizer>? recognizers = null)
    {
        var words = WorkKindRule.CommandWords(command);
        if (words.Count == 0 || CheckRecognizer.Recognize(words[0], words.Skip(1).ToList(), recognizers) is not { } check) return null;
        if (output.Length > MaxOutputChars)
        {
            output = output[^MaxOutputChars..];
            cut = true;
        }
        var parser = new CheckOutputParser(check.Families, check.Parser is { Type: Projects.RecognizerParser.JsonLines } json ? json.Fields : null);
        var lines = new CheckLineAssembler(parser.Line);
        lines.Feed(Encoding.UTF8.GetBytes(output));
        lines.Flush();
        parser.Finish();
        var counts = parser.Counts;
        var failed = cut && !parser.HasTestSummary ? 0 : counts.Failed;
        var errors = cut && !parser.HasErrorSummary ? 0 : counts.Errors;
        return failed > 0 || errors > 0 ? new WorkFindings(failed, errors) : null;
    }
}
