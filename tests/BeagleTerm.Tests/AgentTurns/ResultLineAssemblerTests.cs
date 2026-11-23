using System.Text;
using BeagleTerm.Agents;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// The /claude result-line test (B11): a turn ends on a line whose TOP-LEVEL <c>type</c> is
/// <c>result</c>, however the read loop chunked it.
/// </summary>
public class ResultLineAssemblerTests
{
    private sealed class Run
    {
        public readonly List<string?> Results = [];
        public int Overflows;
        public readonly ResultLineAssembler Assembler;
        public Run(int max = ResultLineAssembler.DefaultMaxLineBytes, bool midStream = false)
            => Assembler = new ResultLineAssembler(max, midStream);
        public Run Feed(string s)
        {
            Assembler.Feed(Encoding.UTF8.GetBytes(s), Results.Add, () => Overflows++);
            return this;
        }
    }

    [Theory]
    [InlineData("{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false}", AgentTurnOutcomes.Done)]
    [InlineData("{\"type\":\"result\",\"subtype\":\"error_during_execution\",\"is_error\":true}", AgentTurnOutcomes.Failed)]
    [InlineData("{\"type\":\"result\",\"subtype\":\"success\"}", AgentTurnOutcomes.Done)]
    [InlineData("{\"subtype\":\"error_max_turns\",\"type\":\"result\"}", null)]
    [InlineData("{\"type\":\"result\",\"is_error\":\"yes\"}", null)]
    public void AResultLine_EndsATurn_WithTheOutcomeItStates(string line, string? outcome)
    {
        Assert.True(ResultLineAssembler.TryReadResult(Encoding.UTF8.GetBytes(line), out var got));
        Assert.Equal(outcome, got);
    }

    [Theory]
    [InlineData("{\"type\":\"assistant\",\"message\":{\"type\":\"result\"}}")]
    [InlineData("{\"type\":\"user\",\"content\":\"{\\\"type\\\":\\\"result\\\"}\"}")]
    [InlineData("{\"message\":{\"type\":\"result\"},\"type\":\"system\"}")]
    [InlineData("{\"type\":[\"result\"]}")]
    [InlineData("{\"type\":\"result\"")]
    [InlineData("plain text \"type\":\"result\"")]
    [InlineData("")]
    public void ANestedOrBrokenResult_IsNotOne(string line)
    {
        Assert.False(ResultLineAssembler.TryReadResult(Encoding.UTF8.GetBytes(line), out _));
    }

    [Fact]
    public void ALineIsJudgedFromItsFirstBrace_WithOneTrailingCarriageReturnRemoved()
    {
        // A PTY-era stream: ANSI noise before the JSON, CRLF after it.
        var run = new Run().Feed("\u001b[?25l{\"type\":\"result\",\"is_error\":false}\r\n");
        Assert.Equal([AgentTurnOutcomes.Done], run.Results);
    }

    [Fact]
    public void ALineSplitAcrossReads_AndLinesSharingARead_AreEachJudgedOnce()
    {
        var run = new Run()
            .Feed("{\"type\":\"assistant\"}\n{\"type\":\"res")
            .Feed("ult\",\"is_er")
            .Feed("ror\":true}\n{\"type\":\"result\",\"subtype\":\"success\"}\n{\"type\":\"sys");
        Assert.Equal([AgentTurnOutcomes.Failed, AgentTurnOutcomes.Done], run.Results);
        Assert.True(run.Assembler.TailBytes > 0); // the unterminated line is held, not judged
    }

    [Fact]
    public void ALineOverTheCap_IsReportedOnce_AndDiscardedToTheNextNewline()
    {
        var run = new Run(max: 40)
            .Feed("{\"type\":\"result\",\"padding\":\"")
            .Feed(new string('x', 40))
            .Feed(new string('y', 40) + "\"}\n{\"type\":\"result\",\"is_error\":false}\n");
        Assert.Equal(1, run.Overflows);
        Assert.Equal([AgentTurnOutcomes.Done], run.Results);
        Assert.Equal(0, run.Assembler.TailBytes);
    }

    [Fact]
    public void ACompleteLineOverTheCapInOneRead_IsReported_NotJudged()
    {
        var run = new Run(max: 16).Feed("{\"type\":\"result\",\"is_error\":false}\n");
        Assert.Equal(1, run.Overflows);
        Assert.Empty(run.Results);
    }

    [Fact]
    public void StartedMidStream_TheFirstPartialLineIsNeverJudged()
    {
        var run = new Run(midStream: true)
            .Feed("ult\",\"is_error\":false}\n")
            .Feed("{\"type\":\"result\",\"is_error\":true}\n");
        Assert.Equal([AgentTurnOutcomes.Failed], run.Results);
    }
}
