using System.Text.Json;
using BeagleTerm.SessionServer;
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
        public long Through;
        public TypingField? Field() => new("h", 2, 3, 2, 80, 24, "❯ h", Box: true, Inside: false) { Message = true };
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
}
