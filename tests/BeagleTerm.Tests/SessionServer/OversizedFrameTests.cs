using System.Text;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// One frame too large to send is refused alone and said, never a dropped client; and what a desktop stores is
/// bounded in total where it is recorded, so the restore that reads it all back cannot outgrow a frame.
/// </summary>
public sealed class OversizedFrameTests : IAsyncDisposable
{
    private readonly MemoryStream _output = new();
    private readonly SessionStore _store = TempStore.Create();

    public async ValueTask DisposeAsync()
    {
        _store.Dispose();
        await Task.CompletedTask;
    }

    private string[] Frames() =>
        Encoding.UTF8.GetString(_output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// A notification larger than the client's whole write budget used to fault the client: every terminal and
    /// chat on that connection was cut for one oversized frame. Now it is skipped, logged, and replaced by a small
    /// <c>$/frameTooLarge</c> that names it, and the connection carries on.
    /// </summary>
    [Fact]
    public async Task ANotificationLargerThanTheBudget_IsRefusedAlone_AndSaysSo()
    {
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
        {
            PendingWriteByteBudget = 400,
        };

        var huge = "{\"jsonrpc\":\"2.0\",\"method\":\"sm.output\",\"params\":{\"text\":\"" + new string('x', 300) + "\"}}";
        await client.WriteLineAsync(huge, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        await client.WriteLineAsync("{\"n\":2}", CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.False(client.IsFaulted, "one oversized frame must not cut the connection");
        var frames = Frames();
        Assert.Equal(2, frames.Length);
        using var notice = JsonDocument.Parse(frames[0]);
        Assert.Equal("$/frameTooLarge", notice.RootElement.GetProperty("method").GetString());
        var p = notice.RootElement.GetProperty("params");
        Assert.Equal("sm.output", p.GetProperty("method").GetString());
        Assert.True(p.GetProperty("bytes").GetInt64() > 400);
        Assert.Equal(400, p.GetProperty("limit").GetInt64());
        Assert.Equal("{\"n\":2}", frames[1]);
    }

    /// <summary>
    /// Each payload was capped (4 MB) but a desktop's total was not, and restore sends every desktop's attachments
    /// in one reply. The total is now checked where it is recorded, with a reason, so the reply stays readable.
    /// </summary>
    [Fact]
    public async Task AttachmentPayloads_OverTheDesktopTotal_AreRefusedWhereTheyAreRecorded()
    {
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        var desktops = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false)) { MaxDesktopPayloadBytes = 200 };

        async Task<JsonElement> Call(string method, object payload)
        {
            _output.SetLength(0);
            await desktops.HandleAsync(method, client,
                new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None);
            return Frames().Select(f => JsonDocument.Parse(f).RootElement)
                .Last(r => r.TryGetProperty("result", out _) || r.TryGetProperty("error", out _)).Clone();
        }

        var text = new string('p', 80);
        await Call("desktop.create", new { id = "d1", name = "d1" });
        Assert.False((await Call("desktop.recordAttachment",
            new { desktopId = "d1", id = "w1", kind = "widget", payload = new { text } })).TryGetProperty("error", out _));
        // Re-recording the same attachment replaces its payload; it is not counted twice.
        Assert.False((await Call("desktop.recordAttachment",
            new { desktopId = "d1", id = "w1", kind = "widget", payload = new { text } })).TryGetProperty("error", out _));
        Assert.False((await Call("desktop.recordAttachment",
            new { desktopId = "d1", id = "w2", kind = "widget", payload = new { text } })).TryGetProperty("error", out _));

        var over = await Call("desktop.recordAttachment", new { desktopId = "d1", id = "w3", kind = "widget", payload = new { text } });

        Assert.True(over.TryGetProperty("error", out var error), over.ToString());
        Assert.Contains("200", error.GetProperty("message").GetString());
        Assert.Contains("this desktop", error.GetProperty("message").GetString());

        // A command line counts too: it is sent with every change to its desktop.
        var line = await Call("desktop.addProcess",
            new { desktopId = "d1", process = new { id = "p1", name = "x", type = "pty", command = "x", args = new[] { text } } });
        Assert.Equal("too-large", line.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        // A re-record without a payload keeps the one it has, so that one is counted.
        var kept = await Call("desktop.recordAttachment", new { desktopId = "d1", id = "w1", kind = "widget", command = text });
        Assert.Equal("too-large", kept.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        // Moved in, a process can take a desktop over the total. What does not grow it is still kept.
        await Call("desktop.create", new { id = "d2", name = "d2" });
        await Call("desktop.addProcess",
            new { desktopId = "d2", process = new { id = "p2", name = "x", type = "pty", command = "xyz", args = new[] { text } } });
        Assert.False((await Call("desktop.moveProcess", new { processId = "p2", toDesktopId = "d1" })).TryGetProperty("error", out _));
        Assert.False((await Call("desktop.updateProcess", new { processId = "p2", command = "x" })).TryGetProperty("error", out _));
        Assert.True((await Call("desktop.updateProcess", new { processId = "p2", command = "xy" })).TryGetProperty("error", out _));
    }
}
