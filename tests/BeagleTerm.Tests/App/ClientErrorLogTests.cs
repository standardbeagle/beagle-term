using System.Text.Json;
using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The page reports uncaught errors, unhandled rejections and caught render failures through
/// <c>diag:clientError</c> (<see cref="PerfMessageHandler"/>), so a window that stops responding
/// leaves its cause in the GUI's debug log. The text is the page's own: it is bounded, kept to one
/// line, and rate limited whatever the page sends.
/// </summary>
public class ClientErrorLogTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Writes_the_kind_and_the_message_on_one_line()
    {
        var line = PerfMessageHandler.FormatClientError(Parse("""
            {"kind":"render","message":"[rail] TypeError: x is undefined\n    at effect (Rail.svelte:10)\r\n    at flush","suppressed":0}
            """));

        Assert.Equal(
            "[ClientError] render: [rail] TypeError: x is undefined |     at effect (Rail.svelte:10) |     at flush",
            line);
    }

    [Fact]
    public void Says_how_many_the_page_held_back()
    {
        var line = PerfMessageHandler.FormatClientError(Parse("""{"kind":"error","message":"boom","suppressed":7}"""));
        Assert.Equal("[ClientError] error (page held back 7): boom", line);
    }

    [Fact]
    public void Strips_control_characters_and_bounds_the_length()
    {
        var long_ = new string('a', PerfMessageHandler.ClientErrorMaxChars * 3);
        var line = PerfMessageHandler.FormatClientError(Parse(
            $$"""{"kind":"unhandledrejection","message":"x\u001b[31mred\u0000{{long_}}"}"""));

        Assert.NotNull(line);
        Assert.DoesNotContain('\u001b', line);
        Assert.DoesNotContain('\0', line);
        Assert.DoesNotContain('\n', line);
        Assert.Contains("x[31mred", line);
        Assert.True(line!.Length < PerfMessageHandler.ClientErrorMaxChars + 64);
    }

    [Fact]
    public void Ignores_an_unknown_kind_or_a_payload_that_is_not_a_report()
    {
        Assert.Null(PerfMessageHandler.FormatClientError(Parse("""{"kind":"console.log","message":"hi"}""")));
        Assert.Null(PerfMessageHandler.FormatClientError(Parse("""{"kind":3,"message":"hi"}""")));
        Assert.Null(PerfMessageHandler.FormatClientError(Parse("""{"message":"hi"}""")));
        Assert.Null(PerfMessageHandler.FormatClientError(Parse("[]")));
    }

    [Fact]
    public void Keeps_a_burst_and_counts_what_it_drops_onto_the_next_line()
    {
        PerfMessageHandler.ResetClientErrorSlot();
        try
        {
            for (var i = 0; i < PerfMessageHandler.ClientErrorBurst; i++)
            {
                Assert.True(PerfMessageHandler.TakeClientErrorSlot(1_000 + i, out var d));
                Assert.Equal(0, d);
            }
            Assert.False(PerfMessageHandler.TakeClientErrorSlot(2_000, out _));
            Assert.False(PerfMessageHandler.TakeClientErrorSlot(2_001, out _));

            Assert.True(PerfMessageHandler.TakeClientErrorSlot(1_000 + PerfMessageHandler.ClientErrorWindowMs, out var dropped));
            Assert.Equal(2, dropped);
        }
        finally
        {
            PerfMessageHandler.ResetClientErrorSlot();
        }
    }
}
