using System.Text.Json;
using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// The GUI backend carries the page's <c>autoContinue: {text, cut}</c> to the daemon on a resume (AC3) and only bounds it:
/// the daemon decides whether to send it.
/// </summary>
public class AutoContinueParamTests
{
    private static JsonElement Payload(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void AWellFormedAsk_IsCarriedTrimmed()
    {
        var ask = AutoContinueParam.From(Payload("""{"autoContinue":{"text":"  continue ","cut":"daemon-a"}}"""));
        Assert.Equal(new AutoContinueParam("continue", "daemon-a"), ask);
        Assert.Equal("""{"text":"continue","cut":"daemon-a"}""", JsonSerializer.Serialize(ask!.ToWire()));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"autoContinue":"continue"}""")]
    [InlineData("""{"autoContinue":{"text":"continue"}}""")]
    [InlineData("""{"autoContinue":{"text":"   ","cut":"d"}}""")]
    [InlineData("""{"autoContinue":{"text":"continue","cut":""}}""")]
    [InlineData("""{"autoContinue":{"text":7,"cut":"d"}}""")]
    public void AnythingElse_IsDropped(string json) => Assert.Null(AutoContinueParam.From(Payload(json)));

    [Fact]
    public void OverTheDaemonsCaps_IsDropped()
    {
        var longText = new string('x', AutoContinueParam.MaxTextChars + 1);
        var longCut = new string('c', AutoContinueParam.MaxCutChars + 1);
        Assert.Null(AutoContinueParam.From(Payload("{\"autoContinue\":{\"text\":\"" + longText + "\",\"cut\":\"d\"}}")));
        Assert.Null(AutoContinueParam.From(Payload("{\"autoContinue\":{\"text\":\"go\",\"cut\":\"" + longCut + "\"}}")));
    }
}
