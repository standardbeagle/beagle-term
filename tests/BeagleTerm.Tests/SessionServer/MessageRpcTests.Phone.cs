using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Messaging;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>The phone service as a courier, and who may not be one.</summary>
public partial class MessageRpcTests
{
    private static readonly string Key = new('7', 64);

    private static void Expects(Host host) => host.Store.ExpectPhoneService(CourierProof.Expected(CourierProof.For(Key, host.Id)));

    /// <summary>
    /// What every courier call is asked with, by a connection that is not a courier: a remote window, one with a proof that is made up, made with
    /// another key or made for another host, and a terminal's program that shows a good proof.
    /// </summary>
    [Theory]
    [InlineData("remote")]
    [InlineData("made-up")]
    [InlineData("other-key")]
    [InlineData("other-host")]
    [InlineData("terminal")]
    [InlineData("terminal-local")]
    public async Task NobodyButTheWindowAndTheProvenPhoneService_MayCarry(string who)
    {
        using var host = new Host();
        Expects(host);
        var good = CourierProof.For(Key, host.Id);
        var proof = who switch
        {
            "remote" => null,
            "made-up" => new string('a', 64),
            "other-key" => CourierProof.For(new string('8', 64), host.Id),
            "other-host" => CourierProof.For(Key, "h-" + new string('c', 32)),
            _ => good,
        };
        var token = who.StartsWith("terminal", StringComparison.Ordinal) ? ProcessTokens.Issue("p-lead") : null;
        var origin = "h-" + new string('b', 32);
        var id = ItemId(1);
        foreach (var method in new[] { "delivery.courier", "delivery.pending", "delivery.accept", "delivery.claim", "delivery.settle", "msg.relay" })
        {
            var reply = await CallAsync(host.Rig, host.Rig.Cli, method, new
            {
                window = true, remote = who == "terminal-local" ? (bool?)null : true, proof, callerToken = token, toHost = host.Id, id, hosts = Array.Empty<object>(),
                phone = CourierProof.Expected(new string('a', 64)), from = new { hostId = origin, label = "far", host = "far", address = "%1" }, to = "reviewer", text = "forged",
                outcome = new { state = "delivered" },
                item = new { id, seq = 1, kind = "message", @class = "record", body = new { to = "reviewer", text = "forged" }, actor = new { address = "%1", verified = true } },
            });
            Assert.True(reply.TryGetProperty("error", out _), method);
        }
        Assert.Empty(await MateReadsAsync(host));
        Assert.False(host.Store.OutcomeOf(origin, id).Known);
        // Nor did it make itself a phone service to expect.
        Assert.False(host.Store.IsPhoneService(new string('a', 64)));
    }

    /// <summary>What a host keeps is not what is shown to it, and the phone service is not the window: <c>msg.relay</c> stays the window's.</summary>
    [Fact]
    public async Task TheProof_IsForOneHost_AndGivesNoMoreThanCarrying()
    {
        using var host = new Host();
        Expects(host);
        var proof = CourierProof.For(Key, host.Id);
        Assert.True(host.Store.IsPhoneService(proof));
        Assert.False(host.Store.IsPhoneService(CourierProof.Expected(proof)));
        Result(await CallAsync(host.Rig, host.Rig.Cli, "delivery.courier", new { window = true, remote = true, proof, phone = CourierProof.Expected(new string('a', 64)) }));
        Assert.False(host.Store.IsPhoneService(new string('a', 64)));
        Assert.Equal("not-window", Reason(await CallAsync(host.Rig, host.Rig.Cli, "msg.relay",
            new { window = true, remote = true, proof, to = "reviewer", text = "x", from = new { host = "far", address = "%1" } })));
        // A terminal's token on that connection ends it.
        Assert.Equal("not-window", Reason(await CallAsync(host.Rig, host.Rig.Cli, "delivery.pending",
            new { window = true, remote = true, proof, toHost = host.Id, callerToken = ProcessTokens.Issue("p-lead") })));
        Assert.Equal("not-window", Reason(await CallAsync(host.Rig, host.Rig.Cli, "delivery.pending", new { window = true, remote = true, proof, toHost = host.Id })));
    }

    [Fact]
    public void TheKey_IsMadeOnce_IsTheUsersOnly_AndIsReplacedWhenItIsNoKey()
    {
        using var dir = new MailDir();
        var path = Path.Combine(Path.GetDirectoryName(dir.Db)!, "courier-key");
        Assert.Null(CourierProof.Read(path));
        var key = CourierProof.ReadOrMake(path);
        Assert.True(CourierProof.IsWellFormed(key));
        Assert.Equal(key, CourierProof.ReadOrMake(path));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        File.WriteAllText(path, "broken");
        Assert.True(CourierProof.IsWellFormed(CourierProof.ReadOrMake(path)));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "courier-key*"));
    }

    private static (Link Near, Link Far) Phone(PhoneCourier phone, Host near, Host far)
    {
        Link a = new(near), b = new(far);
        phone.Attach(null, a);
        phone.Attach(Far, b);
        return (a, b);
    }

    /// <summary>The window tells both hosts what to expect and closes; the phone service then carries, and only then.</summary>
    [Fact]
    public async Task ThePhoneService_CarriesWhenNoWindowDoes_AndStepsBackWhenOneDoes()
    {
        using Host near = new(), far = new();
        var window = new DeliveryCourier(WindowDeclaration.Local, Near, key: () => Key);
        var atNear = Join(window, null, new Link(near));
        var atFar = Join(window, Far, new Link(far));
        await Eventually(() => near.Store.IsPhoneService(CourierProof.For(Key, near.Id)) && far.Store.IsPhoneService(CourierProof.For(Key, far.Id))
            && near.Store.PeerOf(far.Id) is not null, "both hosts were told");

        await using var phone = new PhoneCourier(Near, () => Key);
        var (phoneNear, phoneFar) = Phone(phone, near, far);
        await Eventually(() => phoneNear.Calls.Contains("delivery.pending") && phoneFar.Calls.Contains("delivery.pending"), "the phone service is there");
        Assert.True(First(await SendFarAsync(near, "by the window")).GetProperty("delivered").GetBoolean());
        Assert.DoesNotContain("delivery.accept", phoneFar.Calls);

        // The window closes: the sender's answer is the real one again at once, by the phone service.
        Part(window, null, atNear);
        Part(window, Far, atFar);
        window.Dispose();
        await Eventually(() => near.Store.Pending(far.Id).Items.Count == 0, "nothing waits");
        Assert.True(First(await SendFarAsync(near, "by the phone service")).GetProperty("delivered").GetBoolean());
        Assert.Contains("delivery.accept", phoneFar.Calls);
        Assert.Equal(["by the window", "by the phone service"], await MateReadsAsync(far));
    }

    /// <summary>
    /// A window that stays open and is not connected to the other host holds nothing back, though it is subscribed and carries elsewhere. One
    /// that is connected to it does, and when it loses that host the phone service is told: no clock moves here, so nothing is tried again by itself.
    /// </summary>
    [Fact]
    public async Task AnOpenWindow_HoldsThePhoneServiceBackOnlyFromAHostItReaches()
    {
        using Host near = new(), far = new();
        Expects(near);
        Expects(far);
        await using var window = new DeliveryCourier(WindowDeclaration.Local, Near, near.Time);
        using var nearLink = Join(window, null, new Link(near));
        var feed = new DesktopChangeFeed();
        feed.Subscribe("the-window", window: true, _ => Task.CompletedTask);
        near.Rig.Handler.Feed = feed;
        Assert.True(feed.HasWindow);
        await using var phone = new PhoneCourier(Near, () => Key, near.Time);
        var (phoneNear, phoneFar) = Phone(phone, near, far);
        // It may ask what waits for the far host a moment before it has told the near one of it.
        await Eventually(() => phoneNear.Calls.Contains("delivery.pending") && near.Store.PeerOf(far.Id) is not null, "the phone service is there");
        Assert.True(First(await SendFarAsync(near, "past the window")).GetProperty("delivered").GetBoolean());
        Assert.Equal(1, phoneFar.Calls.Count(c => c == "delivery.accept"));

        // Now the window reaches it, so the message is the window's, whose hand-overs are cut.
        var cut = 0;
        var windowFar = Join(window, Far, new Link(far) { Before = m => { if (m == "delivery.accept") { Interlocked.Increment(ref cut); throw new IOException("cut"); } } });
        await Eventually(() => nearLink.Calls.Contains("delivery.pending"), "the window carries");
        var sending = SendFarAsync(near, "left by the window");
        await Eventually(() => Volatile.Read(ref cut) > 0, "the window tried");
        Assert.Equal(1, phoneFar.Calls.Count(c => c == "delivery.accept"));
        Assert.False(sending.IsCompleted);

        Part(window, Far, windowFar);
        Assert.True(First(await sending.WaitAsync(Bound)).GetProperty("delivered").GetBoolean());
        Assert.Equal(["past the window", "left by the window"], await MateReadsAsync(far));
    }

    /// <summary>The window sees two machines with the far host's id. The phone service is connected to one and cannot know: nothing goes until the window is gone.</summary>
    [Fact]
    public async Task AWindowThatSeesTwoMachinesWithOneId_HoldsThePhoneServiceBack()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        Expects(near);
        Expects(far);
        var window = new Link(near);
        Assert.False((await window.SendRequestAsync("delivery.courier",
            new { window = true, hosts = new[] { new { hostId = far.Id, label = FarLabel, exact = new[] { FarLabel }, takes = true, problem = "same-id" } } })).IsError);
        await using var phone = new PhoneCourier(Near, () => Key, near.Time);
        var (phoneNear, _) = Phone(phone, near, far);
        await Eventually(() => phoneNear.Calls.Contains("delivery.pending"), "the phone service asked");
        var sent = await SendFarAsync(near, "for one of them");
        Assert.Equal("same-id", First(sent).GetProperty("reason").GetString());
        var asked = await phoneNear.SendRequestAsync("delivery.pending", new { window = true, remote = true, toHost = far.Id });
        Assert.Equal("window-open", asked.Error!.Data!.Value.GetProperty("reason").GetString());
        Assert.Equal("queued", near.Store.Get(IdOf(sent))!.State);
        window.Dispose();
        await Eventually(() => near.Store.Get(IdOf(sent))!.State == "delivered", "the phone service went on");
    }

    /// <summary>It had the message in hand when a window opened: not handed over, and the window's once the mate has it one time.</summary>
    [Fact]
    public async Task AWindowThatOpensWhileThePhoneServiceHasTheMessageInHand_LeavesOne()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        Expects(near);
        Expects(far);
        var id = IdOf(await SendFarAsync(near, "once"));
        await using var window = new DeliveryCourier(WindowDeclaration.Local, Near);
        await using var phone = new PhoneCourier(Near, () => Key);
        Link a = new(near), b = new(far);
        var opened = 0;
        b.Before = m =>
        {
            if (m != "delivery.accept" || Interlocked.Exchange(ref opened, 1) == 1) return;
            Join(window, null, new Link(near));
            var l = Join(window, Far, new Link(far));
            Eventually(() => l.Calls.Contains("delivery.courier") && near.Store.Get(id)!.State == "delivered", "the window carried it").GetAwaiter().GetResult();
        };
        phone.Attach(null, a);
        phone.Attach(Far, b);
        await Eventually(() => opened == 1 && near.Store.Get(id)!.State == "delivered", "delivered");
        Assert.Equal(["once"], await MateReadsAsync(far));
    }

    /// <summary>No window ever told the hosts of a key: the phone service carries nothing, and the sender is told that nobody does.</summary>
    [Fact]
    public async Task APhoneServiceNoWindowVouchedFor_CarriesNothing()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        await using var phone = new PhoneCourier(Near, () => Key);
        var (a, b) = Phone(phone, near, far);
        await Eventually(() => a.Calls.Count(c => c == "delivery.courier") >= 2 && b.Calls.Count(c => c == "delivery.courier") >= 2, "it asked");
        Assert.Equal("host-away", First(await SendFarAsync(near, "x")).GetProperty("reason").GetString());
        Assert.DoesNotContain("delivery.pending", a.Calls);
    }
}
