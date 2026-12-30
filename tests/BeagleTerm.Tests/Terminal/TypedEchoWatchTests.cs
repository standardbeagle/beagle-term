using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary><see cref="TypedEchoWatch"/> looking while a key has its number and is not written yet. The clock is the test's.</summary>
public sealed class TypedEchoWatchTests
{
    /// <summary>An agent's box that holds an h, and an agent that reads nothing more. It draws the same picture again and again.</summary>
    private sealed class StarvedAgent : ITypedTerminal
    {
        public int Bytes;
        public string Text = "h";
        public long Through;
        public TypingField? Field() => new(Text, 2, 2 + Text.Length, 2, 80, 24, "❯ " + Text, Box: true, Inside: false) { Message = true };
        public int? Unread() => Bytes;
        public bool EchoesItself() => false;
        public string Shows() => "box";
        public string? Place(string? typist = null) => "100.runs";

        public Task TellAsync(string notification)
        {
            using var said = JsonDocument.Parse(notification);
            Through = said.RootElement.GetProperty("params").GetProperty("through").GetInt64();
            return Task.CompletedTask;
        }
    }

    private static TypedName Name(long seq) => new("page", 1, seq, false);

    [Fact]
    public async Task AKeyLookedForBeforeItsWrite_IsNotTakenForRead_WhenAnotherFollowsAtOnce()
    {
        var clock = new FakeTimeProvider();
        var agent = new StarvedAgent();
        var watch = new TypedEchoWatch("starved", agent, clock);

        watch.Typed(Name(1), "e"u8);
        await watch.LookAsync(drew: true); // the terminal has nothing unread: the key is not in it yet
        agent.Bytes = 1;
        watch.Settled(Name(1));
        watch.Typed(Name(2), "l"u8);
        agent.Bytes = 2;
        watch.Settled(Name(2));
        for (var i = 0; i < 50; i++)
        {
            await watch.LookAsync(drew: true);
            clock.Advance(TimeSpan.FromMilliseconds(50));
        }

        Assert.Equal(0, agent.Through);
        Assert.Equal(0, watch.ShownTo("page")!.Value.Through);
        Assert.True(watch.Pending);
        watch.End();
    }

    /// <summary>
    /// The program reads a space and draws before the session server has noted that its write is over. The box proves no space, so
    /// that draw is all there is to go by; the clock stands, so the look that finds it is the one the end of the write brings.
    /// </summary>
    [Fact]
    public async Task AnAnswerThatCameBeforeTheWriteWasNoted_IsNotLost()
    {
        var agent = new StarvedAgent();
        var watch = new TypedEchoWatch("answers", agent, new FakeTimeProvider());

        watch.Typed(Name(1), " "u8);
        await watch.LookAsync(drew: true);
        Assert.Equal(0, agent.Through);
        watch.Settled(Name(1));

        using var hang = TestTimeouts.HangToken();
        while (watch.Pending)
        {
            Assert.False(hang.IsCancellationRequested, "the draw was forgotten");
            await Task.Delay(5);
        }
        Assert.Equal(1, watch.ShownTo("page")!.Value.Through);
        watch.End();
    }

    /// <summary>The draw that shows one letter is not the answer to the space behind it, which had its number and was not written yet.</summary>
    [Fact]
    public async Task ADrawThatShowedOneKey_IsNotTheAnswerToTheNext()
    {
        var agent = new StarvedAgent();
        var watch = new TypedEchoWatch("answers-one", agent, new FakeTimeProvider());

        watch.Typed(Name(1), "e"u8);
        watch.Settled(Name(1));
        watch.Typed(Name(2), " "u8);
        agent.Text = "he";
        await watch.LookAsync(drew: true);
        Assert.Equal(1, agent.Through);
        watch.Settled(Name(2));
        await watch.LookAsync(drew: false);
        Assert.Equal(1, agent.Through);

        await watch.LookAsync(drew: true);
        Assert.Equal(2, agent.Through);
        watch.End();
    }

    /// <summary>The terminal was seen to hold the key, so its program's answer counts though the write has not returned.</summary>
    [Fact]
    public async Task AKeySeenInTheTerminal_IsAnsweredBeforeItsWriteReturns()
    {
        var agent = new StarvedAgent();
        var watch = new TypedEchoWatch("reads-early", agent, new FakeTimeProvider());

        watch.Typed(Name(1), " "u8);
        agent.Bytes = 1;
        await watch.LookAsync(drew: false);
        agent.Bytes = 0;
        await watch.LookAsync(drew: true);

        Assert.Equal(1, agent.Through);
        Assert.False(watch.Pending);
        watch.End();
    }

    /// <summary>Bytes that were unread before the key, or that another typed since, are no sign of it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherUnreadBytes_AreNoSignThatTheKeyIsWritten(bool another)
    {
        var agent = new StarvedAgent { Bytes = another ? 0 : 1 };
        var watch = new TypedEchoWatch("others", agent, new FakeTimeProvider());

        watch.Typed(Name(1), " "u8);
        if (another)
        {
            watch.TypedByAnother(acts: false);
            agent.Bytes = 1;
        }
        await watch.LookAsync(drew: false);
        agent.Bytes = 0;
        await watch.LookAsync(drew: true);

        Assert.Equal(0, agent.Through);
        Assert.True(watch.Pending);
        watch.End();
    }

    /// <summary>Its write is over, so nothing unread means again that the program has read it.</summary>
    [Fact]
    public async Task AKeyThatWasWrittenReadAndIgnored_IsGivenUp()
    {
        var clock = new FakeTimeProvider();
        var agent = new StarvedAgent();
        var watch = new TypedEchoWatch("ignores", agent, clock);

        watch.Typed(Name(1), "e"u8);
        watch.Settled(Name(1));
        for (var i = 0; i < 10; i++)
        {
            await watch.LookAsync(drew: true);
            clock.Advance(TimeSpan.FromMilliseconds(50));
        }

        Assert.Equal(1, agent.Through);
        Assert.False(watch.Pending);
        watch.End();
    }

    /// <summary>A shell at its prompt that has read all there is.</summary>
    private sealed class Shell : ITypedTerminal
    {
        public TypingField? Field() => new("$ jum", 0, 5, 0, 80, 24, "$ jum", Box: false, Inside: false);
        public int? Unread() => 0;
        public bool EchoesItself() => false;
        public string Shows() => "shown";
        public string? Place(string? typist = null) => "100.runs";
        public List<string> Told { get; } = [];
        public Task TellAsync(string notification)
        {
            Told.Add(notification);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// The answer to Ctrl+U was made before the shell drew its empty line, and is written behind the word that it did. The window
    /// believes the last it hears, and would draw none of the next letters until one is echoed.
    /// </summary>
    [Fact]
    public async Task AWordThatOvertookTheAnswer_IsSaidAgain()
    {
        var shell = new Shell();
        var watch = new TypedEchoWatch("overtaken", shell, new FakeTimeProvider());
        watch.Typed(Name(1), "\x15"u8);
        watch.Settled(Name(1));
        watch.Answering("unknown");
        await watch.LookAsync(drew: true);
        Assert.Contains("\"shown\"", Assert.Single(shell.Told));

        await watch.AnsweredAsync("unknown");
        Assert.Equal(2, shell.Told.Count);
        Assert.Equal(shell.Told[0], shell.Told[1]);
        await watch.AnsweredAsync("shown");
        Assert.Equal(2, shell.Told.Count);
        watch.End();
    }

    /// <summary>
    /// The link takes nothing for a moment, so the read loop is held up with what the shell drew before, and the echo of the last key
    /// is unread. That is no shell that hides what is typed.
    /// </summary>
    [Fact]
    public async Task AnEchoNobodyCouldRead_IsNotMissing()
    {
        var clock = new FakeTimeProvider();
        var watch = new TypedEchoWatch("held-up", new Shell(), clock);
        watch.Listens(true);
        watch.Typed(Name(1), "p"u8);
        watch.Settled(Name(1));
        watch.Listens(false);
        await watch.LookAsync(drew: true);

        clock.Advance(TimeSpan.FromSeconds(5));
        await watch.LookAsync(drew: false);
        Assert.True(watch.Pending);
        Assert.False(watch.LineHides);

        watch.Listens(true);
        await watch.LookAsync(drew: false);
        Assert.False(watch.LineHides);
        clock.Advance(TypedEcho.SettlePrompt);
        await watch.LookAsync(drew: false);
        Assert.True(watch.LineHides);
        watch.End();
    }
}
