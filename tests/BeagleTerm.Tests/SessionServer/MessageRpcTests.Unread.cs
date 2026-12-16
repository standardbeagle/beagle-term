using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>
/// The daemon owns "read": it publishes how many messages wait unread in a terminal's mailbox
/// (<c>mail.unread</c> on <c>process.activity</c> and the listing), every way of reading takes the count down,
/// and the user looking at the messages (<c>msg.waiting</c>) takes nothing from the agent.
/// </summary>
public partial class MessageRpcTests
{
    private static int? PushedUnread(Peer window, string processId)
    {
        int? unread = null;
        foreach (var f in Frames(window))
        {
            if (!f.TryGetProperty("method", out var m) || m.GetString() != "process.activity") continue;
            var p = f.GetProperty("params");
            if (p.GetProperty("processId").GetString() == processId && p.TryGetProperty("mail", out var mail) && mail.ValueKind == JsonValueKind.Object)
                unread = mail.GetProperty("unread").GetInt32();
        }
        return unread;
    }

    private static async Task<int> ListedUnreadAsync(Rig rig, string processId)
    {
        rig.Cli.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(8, "process.listActivity", new { }))!;
        await rig.Processes.HandleAsync("process.listActivity", rig.Cli.Client, request, CancellationToken.None);
        return Result(Frames(rig.Cli)[0]).GetProperty("processes").EnumerateArray()
            .Single(r => r.GetProperty("processId").GetString() == processId).GetProperty("mail").GetProperty("unread").GetInt32();
    }

    private static Task<JsonElement> SendMailAsync(Rig rig, string text) =>
        CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text });

    [Theory]
    [InlineData("recv")]
    [InlineData("ack")]
    [InlineData("hook")]
    public async Task UnreadMail_IsPushedToTheWindow_AndGoesWhenTheAgentReadsIt(string how)
    {
        var rig = NewRig(windowDeclared: true);
        var pub = new ActivityPublisher(rig.Processes);
        await SendMailAsync(rig, "one");
        await SendMailAsync(rig, "two");
        pub.Poll(DateTime.UtcNow);
        Assert.Equal(2, PushedUnread(rig.Window, "p-mate"));
        Assert.Equal(2, await ListedUnreadAsync(rig, "p-mate"));
        Assert.Equal(0, await ListedUnreadAsync(rig, "p-lead"));

        if (how == "recv") await CallAsync(rig, "msg.recv", new { @as = rig.MatePane });
        else await CallAsync(rig, "msg.ack", new { @as = rig.MatePane, all = true, via = how });

        pub.Poll(DateTime.UtcNow);
        Assert.Equal(0, PushedUnread(rig.Window, "p-mate"));
        Assert.Equal(0, await ListedUnreadAsync(rig, "p-mate"));
    }

    [Fact]
    public async Task ArrivingAndReading_AskForATick_ButLookingDoesNot()
    {
        var rig = NewRig(windowDeclared: true);
        var nudges = 0;
        rig.Processes.ActivityNudge = () => nudges++;

        await SendMailAsync(rig, "one");
        Assert.Equal(1, nudges);
        await CallAsync(rig, "msg.recv", new { @as = rig.MatePane, peek = true });
        await CallAsync(rig, rig.Window, "msg.waiting", new { processId = "p-mate" });
        Assert.Equal(1, nudges);
        await CallAsync(rig, "msg.recv", new { @as = rig.MatePane });
        Assert.Equal(2, nudges);
    }

    [Fact]
    public async Task AWindowThatLoadsLater_IsToldTheCountAsItStands()
    {
        var rig = NewRig(windowDeclared: true);
        var pub = new ActivityPublisher(rig.Processes);
        await SendMailAsync(rig, "one");
        pub.Poll(DateTime.UtcNow);
        Assert.True(rig.Other.Client.TryDeclareWindow());

        pub.Poll(DateTime.UtcNow);

        Assert.Equal(1, PushedUnread(rig.Other, "p-mate"));
    }

    [Fact]
    public async Task TheUserLooking_SeesTheMessages_AndTheAgentStillReceivesThem()
    {
        var rig = NewRig(windowDeclared: true);
        await SendMailAsync(rig, "one");
        await SendMailAsync(rig, "two");

        var seen = Result(await CallAsync(rig, rig.Window, "msg.waiting", new { processId = "p-mate", max = 1 }));
        Assert.Equal(2, seen.GetProperty("unread").GetInt32());
        // Bounded to the newest.
        var shown = Assert.Single(seen.GetProperty("messages").EnumerateArray());
        Assert.Equal("two", shown.GetProperty("text").GetString());
        Assert.Equal(rig.LeadPane, shown.GetProperty("from").GetProperty("address").GetString());

        Assert.Equal(2, Result(await CallAsync(rig, rig.Window, "msg.waiting", new { processId = "p-mate" })).GetProperty("unread").GetInt32());
        var got = Result(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane })).GetProperty("messages");
        Assert.Equal(2, got.GetArrayLength());
    }

    [Fact]
    public async Task OnlyAWindow_OrTheTerminalItself_SeesWhatWaits()
    {
        var rig = NewRig(windowDeclared: true);
        await SendMailAsync(rig, "one");

        Assert.Equal("not-you", Reason(await CallAsync(rig, "msg.waiting", new { processId = "p-mate", from = rig.LeadPane })));
        Assert.Equal("not-you", Reason(await CallAsync(rig, "msg.waiting", new { processId = "p-mate" })));
        Assert.Equal(1, Result(await CallAsync(rig, "msg.waiting", new { processId = "p-mate", from = rig.MatePane })).GetProperty("unread").GetInt32());
        Assert.Equal("no-recipient", Reason(await CallAsync(rig, rig.Window, "msg.waiting", new { processId = "p-nobody" })));
    }

    [Fact]
    public async Task TypedMessages_AreOnTheScreen_AndNeverCountAsUnread()
    {
        var rig = NewRig(windowDeclared: true);
        await CallAsync(rig, "msg.send", new { from = rig.LeadPane, to = rig.MatePane, text = "typed", mode = "typed", interrupt = true, submit = false });
        Assert.Equal(0, await ListedUnreadAsync(rig, "p-mate"));
    }

    /// <summary>The wire an older window reads is unchanged: it ignores <c>mail</c>, and still hears each arrival.</summary>
    [Fact]
    public async Task AnOlderWindow_StillHearsEachMessage_AndEveryFieldItReads()
    {
        var rig = NewRig(windowDeclared: true);
        var pub = new ActivityPublisher(rig.Processes);
        await SendMailAsync(rig, "one");
        pub.Poll(DateTime.UtcNow);

        var message = await NotificationAsync(rig.Window, "process.message");
        Assert.Equal("p-mate", message.GetProperty("toProcessId").GetString());
        Assert.Equal("one", message.GetProperty("text").GetString());
        var frame = Frames(rig.Window).Last(f => f.GetProperty("method").GetString() == "process.activity"
            && f.GetProperty("params").GetProperty("processId").GetString() == "p-mate").GetProperty("params");
        foreach (var field in new[] { "state", "name", "nameSource", "held" }) Assert.True(frame.TryGetProperty(field, out _), field);
    }
}
