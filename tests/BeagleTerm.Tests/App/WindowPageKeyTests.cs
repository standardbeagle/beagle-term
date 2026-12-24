using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <see cref="WindowPageKey"/>: only a message that carries the window's key is dispatched, and only the top page is
/// told the key (the native channel's outbound side has no other destination).
/// </summary>
public sealed class WindowPageKeyTests
{
    private const string Hello = """{"type":"window:hello","payload":{"correlationId":"h1"}}""";
    private const string Act = """{"type":"surface:act","payload":{"id":"s1"}}""";
    private readonly List<string> _log = [];
    private readonly WindowPageKey _page;

    public WindowPageKeyTests() => _page = new WindowPageKey(_log.Add);

    private static string HalfOf(string json)
    {
        var root = JsonDocument.Parse(json).RootElement;
        return (root.TryGetProperty("payload", out var payload) ? payload : root).GetProperty("half").GetString()!;
    }

    private string OriginHalf => HalfOf(_page.OriginHalf!);
    private string TopHalf => HalfOf(_page.Reply);
    private string Key => OriginHalf + TopHalf;

    [Fact]
    public void AMessageWithoutTheKey_IsRefused_BeforeAndAfterThePageHasIt()
    {
        Assert.Null(_page.Admit(Act, out var due));
        Assert.False(due);
        _page.Admit(Hello, out _);
        Assert.Null(_page.Admit(Act, out _));
        Assert.Equal(2, _page.Refused);
    }

    [Fact]
    public void AMessageWithTheKey_IsAdmitted_WithoutIt()
    {
        Assert.Equal(Act, _page.Admit($"{Key} {Act}", out var due));
        Assert.False(due);
        Assert.Equal("", _page.Admit($"{Key} ", out _));
        Assert.Equal(0, _page.Refused);
    }

    [Fact]
    public void AnythingButTheExactKey_IsRefused()
    {
        var wrong = (Key[0] == '0' ? '1' : '0') + Key[1..];
        foreach (var raw in new[] { "", " ", Key, Key + Act, $" {Key} {Act}", $"{wrong} {Act}", $"{Key.ToUpperInvariant()}x {Act}",
                     $"{Key[..^1]} {Act}", $"{Key[..^1]}é {Act}" })
            Assert.Null(_page.Admit(raw, out _));
        Assert.Equal(9, _page.Refused);
    }

    [Fact]
    public void AHello_IsAnsweredWithTheKey_AndIsNeverDispatched()
    {
        Assert.Null(_page.Admit(Hello, out var due));
        Assert.True(due);
        Assert.Equal(0, _page.Refused);
    }

    [Fact]
    public void AReloadedPage_GetsTheSameKey()
    {
        var before = Key;
        _page.Admit(Hello, out _);
        _page.ReplyTaken();
        _page.Admit(Hello, out var due);
        Assert.True(due);
        Assert.Equal(before, Key);
    }

    [Fact]
    public void ManyHellos_QueueOneReply()
    {
        var due = 0;
        for (var i = 0; i < 1000; i++)
        {
            _page.Admit(Hello, out var one);
            if (one) due++;
        }
        Assert.Equal(1, due);
    }

    [Fact]
    public void AHelloCannotCarryMore()
    {
        Assert.Null(_page.Admit(Hello[..^1] + new string(' ', 400) + "}", out var due));
        Assert.False(due);
    }

    [Fact]
    public void Refusals_AreCountedInTheLog_NotQuoted_AndTheKeyIsNeverInIt()
    {
        for (var i = 0; i < 1000; i++) _page.Admit($"{Key[..^1]} secret-body", out _);
        Assert.Equal(10, _log.Count); // 1, 2, 4 … 512
        Assert.All(_log, line =>
        {
            Assert.DoesNotContain("secret-body", line);
            Assert.DoesNotContain(Key[..16], line);
        });
    }

    [Fact]
    public void EachWindow_HasItsOwnKey() => Assert.NotEqual(_page.Reply, new WindowPageKey(_log.Add).Reply);

    [Fact]
    public void NeitherHalf_IsTheKey()
    {
        foreach (var half in new[] { OriginHalf, TopHalf })
            Assert.Null(_page.Admit($"{half} {Act}", out _));
        Assert.Null(_page.Admit($"{TopHalf}{OriginHalf} {Act}", out _));
        Assert.Equal(3, _page.Refused);
        Assert.DoesNotContain(OriginHalf, _page.Reply);
        Assert.DoesNotContain(TopHalf, _page.OriginHalf!);
    }

    [Fact]
    public void AWindowOnADevServersUrl_HasTheTopHalfAlone()
    {
        var dev = new WindowPageKey(_log.Add, ownOrigin: false);
        Assert.Null(dev.OriginHalf);
        Assert.False(JsonDocument.Parse(dev.Reply).RootElement.GetProperty("payload").GetProperty("originHalf").GetBoolean());
        Assert.Equal(Act, dev.Admit($"{HalfOf(dev.Reply)} {Act}", out _));
        Assert.Null(dev.Admit(Act, out _));
    }

    /// <summary>The window as the transport sees it: its UI thread runs work at once, and what is sent is kept with the logging it was sent under.</summary>
    private sealed class FakeChannel : PhotinoTransport.INativeChannel
    {
        private readonly System.Threading.Channels.Channel<(string Message, int Verbosity)> _sent =
            System.Threading.Channels.Channel.CreateUnbounded<(string, int)>();
        public Exception? Throws;
        public int LogVerbosity { get; set; } = 2;
        public void Invoke(Action work) => work();
        public void Send(string message)
        {
            var failure = Throws;
            Throws = null;
            _sent.Writer.TryWrite((message, LogVerbosity));
            if (failure is not null) throw failure;
        }
        public Task<(string Message, int Verbosity)> Next() => _sent.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task TheTransport_AnswersEachHello_AndSilencesPhotinosLogForTheAnswerOnly()
    {
        var channel = new FakeChannel();
        using var transport = new PhotinoTransport(channel);

        transport.OnMessageReceived(null, Hello);
        Assert.Equal((transport.PageKey.Reply, 0), await channel.Next());
        transport.Send("next");
        Assert.Equal(("next", 2), await channel.Next());

        transport.OnMessageReceived(null, Hello); // the answer was lost, or the page was loaded again
        Assert.Equal((transport.PageKey.Reply, 0), await channel.Next());
    }

    [Fact]
    public async Task AnAnswerThatCouldNotBeSent_RestoresTheLog_AndTheNextHelloIsAnswered()
    {
        var channel = new FakeChannel { Throws = new InvalidOperationException("no page") };
        using var transport = new PhotinoTransport(channel);

        transport.OnMessageReceived(null, Hello);
        await channel.Next();
        transport.Send("next"); // in order: the failed send is over
        Assert.Equal(("next", 2), await channel.Next());

        transport.OnMessageReceived(null, Hello);
        Assert.Equal((transport.PageKey.Reply, 0), await channel.Next());
    }

    [Fact]
    public async Task TheTransport_DispatchesOnlyWhatCarriesTheKey()
    {
        using var transport = new PhotinoTransport(new FakeChannel());
        var dispatched = System.Threading.Channels.Channel.CreateUnbounded<string>();
        transport.MessageReceived += message => dispatched.Writer.TryWrite(message);

        transport.OnMessageReceived(null, Act);
        transport.OnMessageReceived(null, $"{HalfOf(transport.PageKey.Reply)} {Act}"); // all that a foreign top page can hear
        // Dispatch keeps the order, so anything let through above would be read first.
        transport.OnMessageReceived(null, $"{HalfOf(transport.PageKey.OriginHalf!)}{HalfOf(transport.PageKey.Reply)} last");

        Assert.Equal("last", await dispatched.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang));
        Assert.Equal(2, transport.PageKey.Refused);
    }
}
