using System.Text.Json;
using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The page's input-latency probe reports to the debug log through <c>diag:inputLatency</c>
/// (<see cref="PerfMessageHandler"/>). The line carries numbers only — a client's text never reaches
/// the log — and is rate limited whatever the page sends.
/// </summary>
public class InputLatencyLogTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Formats_the_summary_and_the_page_context()
    {
        var line = PerfMessageHandler.FormatInputLatency(Parse("""
            {"count":40,"p50Ms":35,"p95Ms":410,"maxMs":900,
             "terminals":{"live":1,"visible":1,"hidden":6},"heldBytes":12345,"lostTerminals":2,
             "longTasks":7,"longTaskMs":640,"longTaskMaxMs":180}
            """));

        Assert.Equal(
            "[InputLatency] keystroke->echo p50=35ms p95=410ms max=900ms n=40 | terminals live=1 visible=1 hidden=6 " +
            "heldBytes=12345 lost=2 | longTasks=7 total=640ms max=180ms",
            line);
    }

    [Fact]
    public void Reads_numbers_only_and_clamps_them()
    {
        var line = PerfMessageHandler.FormatInputLatency(Parse("""
            {"p95Ms":200,"p50Ms":"<script>","maxMs":-5,"count":1e30,"terminals":"x"}
            """));

        Assert.NotNull(line);
        Assert.DoesNotContain("<script>", line);
        Assert.Contains("p50=0ms", line);
        Assert.Contains("max=0ms", line);
        Assert.Contains("n=1000000000", line);
        Assert.Contains("live=0", line);
    }

    [Fact]
    public void Ignores_a_payload_that_is_not_a_summary()
    {
        Assert.Null(PerfMessageHandler.FormatInputLatency(Parse("""{"count":3}""")));
        Assert.Null(PerfMessageHandler.FormatInputLatency(Parse("[]")));
    }

    [Fact]
    public void Writes_at_most_one_line_per_interval()
    {
        PerfMessageHandler.ResetInputLatencySlot();
        try
        {
            Assert.True(PerfMessageHandler.TakeInputLatencySlot(1_000));
            Assert.False(PerfMessageHandler.TakeInputLatencySlot(1_000 + PerfMessageHandler.InputLatencyLogIntervalMs - 1));
            Assert.True(PerfMessageHandler.TakeInputLatencySlot(1_000 + PerfMessageHandler.InputLatencyLogIntervalMs));
        }
        finally
        {
            PerfMessageHandler.ResetInputLatencySlot();
        }
    }
}
