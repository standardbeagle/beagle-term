using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary><see cref="Announcements"/>: one at a time, in order, and never a wait for the thread that is saying one.</summary>
public sealed class AnnouncementsTests
{
    [Fact]
    public void WhatIsAddedWhileOneIsSaid_IsSaidAfterIt_ByTheThreadThatIsSaying()
    {
        var feed = new Announcements("test");
        var said = new List<string>();
        feed.Say(() =>
        {
            // Another thread's announcement, made while this one is being said: that thread does not wait.
            var other = new Thread(() => feed.Say(() => said.Add("second")));
            other.Start();
            Assert.True(other.Join(TestTimeouts.Hang), "the other thread waited");
            said.Add("first");
        });

        Assert.Equal(["first", "second"], said);
    }

    [Fact]
    public void OneThatFails_DoesNotStopTheNext()
    {
        var feed = new Announcements("test");
        var said = 0;
        feed.Say(() => throw new InvalidOperationException());
        feed.Say(() => said++);

        Assert.Equal(1, said);
    }
}
