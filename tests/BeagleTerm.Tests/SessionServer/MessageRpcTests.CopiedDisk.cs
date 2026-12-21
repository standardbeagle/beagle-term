using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>Two machines with one BeagleTerm id, because a disk was copied.</summary>
public partial class MessageRpcTests
{
    [Fact]
    public async Task TwoMachinesWithOneId_AskTheUser_AndANewIdLetsWhatWaitedGo()
    {
        using Host near = new(), far = new();
        var copied = near.Id;
        // The far machine is a copy of the near one.
        File.WriteAllText(Path.Combine(far.Folder, "host-id"), copied);
        far.Restart();
        Assert.Equal(near.Id, far.Id);
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        far.Rig.Handler.SameIdElsewhere = asked.Enqueue;
        var instance = 0;
        await using var courier = new DeliveryCourier(WindowDeclaration.Local, Near);
        Join(courier, null, new Link(near) { Instance = "i" + ++instance });
        var link = new Link(far) { Instance = "i" + ++instance };
        link.NotificationReceived += (_, e) => { if (e.Method == "delivery.hostChanged") courier.HostChanged(Far); };
        Join(courier, Far, link);
        await Eventually(() => asked.Any(a => a is not null), "the user is asked");

        // Sent while nobody can say which is which: it is kept for the machine it was sent to.
        await Eventually(() => near.Store.Find(FarLabel, new HashSet<string>()).Count == 1, "the far machine is known by its name");
        var waits = First(await SendFarAsync(near, "meanwhile"));
        Assert.Equal("same-id", waits.GetProperty("reason").GetString());

        Assert.True(far.Rig.Handler.TakeNewHostId());
        Assert.NotEqual(copied, far.Id);
        await Eventually(() => near.Store.PeerOf(far.Id) is not null && asked.Last() is null, "both are known, and the question is taken back");
        Assert.True(First(await SendFarAsync(near, "to the copy")).GetProperty("delivered").GetBoolean());
        await Eventually(() => near.Store.Pending(far.Id).Items.Count == 0 && near.Store.Pending(near.Id).Items.Count == 0, "nothing waits");
        Assert.Equal(["meanwhile", "to the copy"], (await MateReadsAsync(far)).Order(StringComparer.Ordinal));
        Assert.Empty(await MateReadsAsync(near));
        var kept = far.Id;
        far.Restart();
        Assert.Equal(kept, far.Id);
    }
}
