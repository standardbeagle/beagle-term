using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.StatusItems;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.StatusItems;

/// <summary>
/// Rich status items (docs/features/status-items.md, "Rich items"): icon, meter, short/long variants, segments with
/// their own tone, tooltip and click, and a structured tooltip — each part checked and bounded by the daemon, and a
/// plain item exactly what it was.
/// </summary>
public class StatusItemRichTests
{
    private sealed record Peer(ServerClient Client, MemoryStream Sink)
    {
        public string Text => Encoding.UTF8.GetString(Sink.ToArray());
    }

    private static Peer NewPeer()
    {
        var sink = new MemoryStream();
        return new Peer(new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true }), sink);
    }

    private static async Task Call(StatusRpcHandler h, Peer p, string method, string json)
    {
        using var doc = JsonDocument.Parse(json);
        await h.HandleAsync(method, p.Client, new JsonRpcRequest(1, method, doc.RootElement.Clone()), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
    }

    private sealed class Terminal : IDisposable
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Token { get; }
        public Terminal() => Token = ProcessTokens.Issue(Id);
        public void Dispose() => ProcessTokens.Revoke(Id);
    }

    private static string Set(Terminal t, string key, string text, string extra = "") =>
        $$"""{"callerToken":"{{t.Token}}","key":"{{key}}","text":{{JsonSerializer.Serialize(text)}}{{extra}}}""";

    private const string Rich = """
        ,"icon":"✻","short":"0%","long":"Claude 0% left · resets in 4d","meter":{"value":0.25,"max":1},
        "segments":[
          {"text":"✻ 0%","tone":"bad","title":"alice: out","click":"ai-usage --open alice","meter":{"value":100,"max":100}},
          {"text":"◎ 86%","icon":"◎"}
        ],
        "tooltip":[
          {"heading":"10 accounts on 7 hosts","note":"click for the full table"},
          {"heading":"✻ Claude · alice","rows":[{"label":"week","value":"0% left · resets in 4d 7h","tone":"bad","meter":{"value":100,"max":100}}]},
          {"heading":"","rows":[],"note":""}
        ]
        """;

    [Fact]
    public async Task ARichSet_KeepsEveryPart_AndTheWindowHearsThem()
    {
        using var h = new StatusRpcHandler();
        using var t = new Terminal();
        var window = NewPeer();
        await Call(h, window, "status.list", """{"subscribe":true,"window":true}""");

        await Call(h, NewPeer(), "status.set", Set(t, "usage", "✻ 0% ◎ 86%", Rich));

        var item = Assert.Single(h.Store.List());
        var rich = Assert.IsType<StatusItemRich>(item.Rich);
        Assert.Equal(("✻", "0%", "Claude 0% left · resets in 4d"), (rich.Icon, rich.Short, rich.Long));
        Assert.Equal(new StatusMeter(0.25, 1), rich.Meter);
        Assert.Equal(2, rich.Segments.Count);
        Assert.Equal(("✻ 0%", "bad", "alice: out", "ai-usage --open alice"),
            (rich.Segments[0].Text, rich.Segments[0].Tone, rich.Segments[0].Title, rich.Segments[0].Click));
        Assert.Equal("◎", rich.Segments[1].Icon);
        // The empty third section is dropped, not shown as a blank box.
        Assert.Equal(2, rich.Tooltip.Count);
        Assert.Equal("week", rich.Tooltip[1].Rows[0].Label);
        Assert.Equal(new StatusMeter(100, 100), rich.Tooltip[1].Rows[0].Meter);

        Assert.Contains("\"segments\":[", window.Text);
        Assert.Contains("\"heading\":\"10 accounts on 7 hosts\"", window.Text);
        Assert.Contains("\"short\":\"0%\"", window.Text);
    }

    [Fact]
    public async Task APlainSet_IsWhatItWas_WithNoRichParts()
    {
        using var h = new StatusRpcHandler();
        using var t = new Terminal();
        await Call(h, NewPeer(), "status.set", Set(t, "usage", "$1.00", ""","title":"spend" """));
        var item = Assert.Single(h.Store.List());
        Assert.Null(item.Rich);
        var wire = JsonSerializer.Serialize(item.Wire());
        Assert.Contains("\"segments\":null", wire);
        Assert.Contains("\"tooltip\":null", wire);
    }

    [Fact]
    public void TheDaemon_AdvertisesRichItems()
    {
        using var h = new StatusRpcHandler();
        Assert.Contains(StatusItemRich.FeatureName, h.RegisteredFeatures);
    }

    [Theory]
    [InlineData(""","segments":[{"text":"a","click":"rm -rf /\nreboot"}]""", "segments[0].click")]
    [InlineData(""","segments":[{"text":""}]""", "segments[0].text")]
    [InlineData(""","segments":[{"text":"a","tone":"purple"}]""", "segments[0].tone")]
    [InlineData(""","segments":[{"text":"1"},{"text":"2"},{"text":"3"},{"text":"4"},{"text":"5"},{"text":"6"},{"text":"7"}]""", "segments")]
    [InlineData(""","segments":"a b c" """, "segments")]
    [InlineData(""","meter":{"value":1,"max":0}""", "meter")]
    [InlineData(""","meter":{"value":"half"}""", "meter")]
    [InlineData(""","icon":"abc" """, "icon")]
    [InlineData(""","tooltip":{"heading":"x"}""", "tooltip")]
    [InlineData(""","tooltip":[{"rows":[{"value":"no label"}]}]""", "tooltip[0].rows[0].label")]
    [InlineData(""","tooltip":[{"rows":[{"label":"a","tone":"loud"}]}]""", "tooltip[0].rows[0].tone")]
    [InlineData(""","short":42""", "short")]
    public async Task ARichPart_ThatIsWrong_RefusesTheSetNamingTheField(string extra, string field)
    {
        using var h = new StatusRpcHandler();
        using var t = new Terminal();
        var p = NewPeer();
        await Call(h, p, "status.set", Set(t, "usage", "x", extra));
        Assert.Empty(h.Store.List());
        Assert.Contains("\"reason\":\"bad-rich\"", p.Text);
        Assert.Contains($"\"field\":{JsonSerializer.Serialize(field)}", p.Text);
    }

    [Fact]
    public async Task EveryString_IsCleanedText_NeverMarkupOrEscapes_AndBounded()
    {
        using var h = new StatusRpcHandler();
        using var t = new Terminal();
        var longValue = new string('v', 500);
        await Call(h, NewPeer(), "status.set", Set(t, "usage", "x",
            $$""","tooltip":[{"heading":"\u001b[31m<b>red</b>\u001b[0m","rows":[{"label":"a\nb","value":"{{longValue}}"}]}]"""));
        var section = Assert.Single(Assert.Single(h.Store.List()).Rich!.Tooltip);
        Assert.Equal("<b>red</b>", section.Heading);
        Assert.Equal("a", section.Rows[0].Label);
        Assert.Equal(StatusItemRich.MaxRowValueChars, section.Rows[0].Value!.Length);
    }

    [Fact]
    public async Task TheSameRichSetAgain_TellsNoWindow_AndAChangedTooltipDoes()
    {
        using var h = new StatusRpcHandler();
        using var t = new Terminal();
        var changes = 0;
        h.Store.Changed += () => changes++;
        await Call(h, NewPeer(), "status.set", Set(t, "usage", "x", Rich));
        await Call(h, NewPeer(), "status.set", Set(t, "usage", "x", Rich));
        Assert.Equal(1, changes);
        await Call(h, NewPeer(), "status.set", Set(t, "usage", "x", Rich.Replace("10 accounts", "11 accounts")));
        Assert.Equal(2, changes);
        // Dropping every rich part makes it plain again, and that is a change too.
        await Call(h, NewPeer(), "status.set", Set(t, "usage", "x"));
        Assert.Equal(3, changes);
        Assert.Null(Assert.Single(h.Store.List()).Rich);
    }
}
