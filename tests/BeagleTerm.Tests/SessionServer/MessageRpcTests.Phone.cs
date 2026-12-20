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
    public async Task ThePhoneService_CarriesWhileNoWindowIsOpen_AndStepsBackWhileOneIs()
    {
        using Host near = new(), far = new();
        var window = new DeliveryCourier(WindowDeclaration.Local, Near, key: () => Key);
        var atNear = Join(window, null, new Link(near));
        var atFar = Join(window, Far, new Link(far));
        await Eventually(() => near.Store.IsPhoneService(CourierProof.For(Key, near.Id)) && far.Store.IsPhoneService(CourierProof.For(Key, far.Id))
            && near.Store.PeerOf(far.Id) is not null, "both hosts were told");

        using var phone = new PhoneCourier(Near, () => Key);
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

    /// <summary>It had the message in hand when a window opened: not handed over, and the window's once the mate has it one time.</summary>
    [Fact]
    public async Task AWindowThatOpensWhileThePhoneServiceHasTheMessageInHand_LeavesOne()
    {
        using Host near = new(), far = new();
        Heard(near, far);
        Expects(near);
        Expects(far);
        var id = IdOf(await SendFarAsync(near, "once"));
        using var window = new DeliveryCourier(WindowDeclaration.Local, Near);
        using var phone = new PhoneCourier(Near, () => Key);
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
        using var phone = new PhoneCourier(Near, () => Key);
        var (a, b) = Phone(phone, near, far);
        await Eventually(() => a.Calls.Count(c => c == "delivery.courier") >= 2 && b.Calls.Count(c => c == "delivery.courier") >= 2, "it asked");
        Assert.Equal("host-away", First(await SendFarAsync(near, "x")).GetProperty("reason").GetString());
        Assert.DoesNotContain("delivery.pending", a.Calls);
    }
}
