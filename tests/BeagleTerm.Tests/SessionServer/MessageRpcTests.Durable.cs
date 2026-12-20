using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Messaging;

/// <summary>Mail through the RPCs over a file: a restart, a lost reply, a retry, a disk that takes nothing.</summary>
public partial class MessageRpcTests
{
    private sealed class MailDir : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("bt-mail-rpc-").FullName;
        public string Db => Path.Combine(_dir, "posts.db");
        public ProcessMailboxes Open() => new(new MailboxStore(Db));
        public void Dispose() => Directory.Delete(_dir, recursive: true);
    }

    private static string[] Texts(JsonElement recv) =>
        Result(recv).GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!).ToArray();

    private static Task<JsonElement> SendToMateAsync(Rig rig, string text, string? retryOf = null) =>
        CallAsync(rig, "msg.send", new { to = rig.MatePane, text, from = rig.LeadPane, retryOf });

    [Fact]
    public async Task Mail_SurvivesARestart_WithItsReceiptThreadAndReplyTarget()
    {
        using var dir = new MailDir();
        var before = NewRig(mailboxes: dir.Open());
        var id = Result(await SendToMateAsync(before, "one")).GetProperty("messageId").GetString()!;
        await SendToMateAsync(before, "two");

        var after = NewRig(mailboxes: dir.Open());
        Assert.Equal(["one", "two"], Texts(await CallAsync(after, after.Other, "msg.recv", new { @as = after.MatePane })));
        Assert.Empty(Texts(await CallAsync(after, after.Other, "msg.recv", new { @as = after.MatePane })));

        // A reply names the old message; it still finds its sender and thread.
        var reply = Result(await CallAsync(after, after.Other, "msg.send", new { text = "done", replyTo = id, from = after.MatePane }));
        Assert.Equal(id, reply.GetProperty("thread").GetString());
        Assert.Equal(["done"], Texts(await CallAsync(after, "msg.recv", new { @as = after.LeadPane })));
    }

    [Fact]
    public async Task ARetryOfTheSameId_IsAnsweredDelivered_AndStoredOnce_AlsoAfterARestart()
    {
        using var dir = new MailDir();
        var rig = NewRig(mailboxes: dir.Open());
        var id = Result(await SendToMateAsync(rig, "once")).GetProperty("messageId").GetString()!;

        var again = await SendToMateAsync(rig, "once", retryOf: id);
        Assert.Equal(id, Result(again).GetProperty("messageId").GetString());
        Assert.True(Delivery(again, rig.MatePane).GetProperty("delivered").GetBoolean());
        Assert.True(Delivery(again, rig.MatePane).GetProperty("duplicate").GetBoolean());

        var next = NewRig(mailboxes: dir.Open());
        Assert.Equal(id, Result(await SendToMateAsync(next, "once", retryOf: id)).GetProperty("messageId").GetString());
        Assert.Equal(["once"], Texts(await CallAsync(next, next.Other, "msg.recv", new { @as = next.MatePane })));
    }

    [Fact]
    public async Task AMessageThatCannotBeSaved_IsRefused_WithAReasonAndNoPath()
    {
        using var dir = new MailDir();
        Directory.CreateDirectory(dir.Db); // a directory where the file belongs
        var rig = NewRig(mailboxes: dir.Open());

        var reply = await SendToMateAsync(rig, "x");
        var d = Delivery(reply, rig.MatePane);
        Assert.False(d.GetProperty("delivered").GetBoolean());
        Assert.Equal("not-saved", d.GetProperty("reason").GetString());
        Assert.DoesNotContain(dir.Db, reply.GetRawText());
        Assert.Equal(0, rig.Handler.Mailboxes.Count(rig.MatePane));
    }

    [Fact]
    public async Task AReaderWithoutAcks_GetsEachMessageOnce()
    {
        using var dir = new MailDir();
        var rig = NewRig(mailboxes: dir.Open());
        await SendToMateAsync(rig, "hello");
        Assert.Equal(["hello"], Texts(await CallAsync(rig, rig.Other, "msg.recv", new { @as = rig.MatePane })));
        Assert.Empty(Texts(await CallAsync(rig, rig.Other, "msg.recv", new { @as = rig.MatePane })));
        Assert.Equal(0, dir.Open().HeldCount);
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("gone");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("gone");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw new IOException("gone");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => throw new IOException("gone");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplyThatCouldNotBeWritten_LeavesTheMailUnread(bool willAck)
    {
        using var dir = new MailDir();
        var rig = NewRig(mailboxes: dir.Open());
        await SendToMateAsync(rig, "hello");

        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(new BrokenStream(), new UTF8Encoding(false)) { AutoFlush = true })
        {
            Callers = rig.Other.Client.Callers,
        };
        var args = new Dictionary<string, object> { ["as"] = rig.MatePane, ["willAck"] = willAck, [ProcessTokens.Param] = ProcessTokens.Issue("p-mate") };
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "msg.recv", args))!;
        await rig.Handler.HandleAsync("msg.recv", client, request, CancellationToken.None);

        Assert.True(client.IsFaulted);
        Assert.Equal(["hello"], Texts(await CallAsync(rig, rig.Other, "msg.recv", new { @as = rig.MatePane })));
    }

    [Fact]
    public async Task AReaderThatWillAck_ButWhoseConnectionEnds_LeavesTheMailForTheNext_AndAcksViaRecv()
    {
        using var dir = new MailDir();
        var rig = NewRig(mailboxes: dir.Open());
        var id = Result(await SendToMateAsync(rig, "hello")).GetProperty("messageId").GetString()!;

        Assert.Equal(["hello"], Texts(await CallAsync(rig, rig.Other, "msg.recv", new { @as = rig.MatePane, willAck = true })));
        Assert.Empty(Texts(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane, willAck = true })));
        rig.Handler.CleanupClient(rig.Other.Client.Id);

        Assert.Equal(["hello"], Texts(await CallAsync(rig, "msg.recv", new { @as = rig.MatePane, willAck = true })));
        var ack = Result(await CallAsync(rig, "msg.ack", new { @as = rig.MatePane, ids = new[] { id }, via = "recv" }));
        Assert.Equal(1, ack.GetProperty("acked").GetInt32());
        Assert.Equal("recv", rig.Handler.Mailboxes.Receipts(id)!.Single().Via);
        Assert.Equal(0, dir.Open().HeldCount);
    }

    [Fact]
    public async Task DuringAHandOver_ASendAndAReadAreRefused_SayingSo()
    {
        var rig = NewRig();
        await SendToMateAsync(rig, "before");
        rig.Handler.Mailboxes.Freeze();
        Assert.Equal("upgrading", Delivery(await SendToMateAsync(rig, "during"), rig.MatePane).GetProperty("reason").GetString());
        Assert.Equal("upgrading", Reason(await CallAsync(rig, rig.Other, "msg.recv", new { @as = rig.MatePane })));
    }
}
