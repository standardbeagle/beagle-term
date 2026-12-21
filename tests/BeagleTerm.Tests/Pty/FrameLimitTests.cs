using System.IO.Pipelines;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A frame over the session-server wire's limit is answered with a specific error to whoever asked, never sent.
///
/// <para>The fault: neither end checked a frame's size before writing it. The reader on the other end stops at
/// <see cref="JsonRpcProtocol.MaxFrameChars"/> and ends the connection, so one oversized <c>file.read</c> reply took
/// down the GUI's bridge with every request in flight ("Session bridge disconnected"), and the cause was logged
/// nowhere. The default JSON encoder made it easy to reach: every non-ASCII character was a six-character escape, so
/// a 50 MB file of non-Latin text was a 300M-character frame.</para>
///
/// <para>The limits are injected (a few hundred characters), never reached with real 128M-character frames.</para>
/// </summary>
public class FrameLimitTests
{
    private const int Limit = 400;

    [Fact]
    public async Task Daemon_AnswersAReplyOverTheLimitWithFrameTooLarge_AndKeepsTheConnection()
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output) { AutoFlush = true };
        var client = new ServerClient(new StreamReader(new MemoryStream()), writer) { MaxSendChars = Limit };

        await client.WriteResponseAsync(7, new { text = new string('x', Limit * 2) });
        await client.WriteResponseAsync(8, new { text = "fits" });

        var lines = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using (var tooLarge = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal(7, tooLarge.RootElement.GetProperty("id").GetInt32());
            var error = tooLarge.RootElement.GetProperty("error");
            Assert.Equal(JsonRpcProtocol.FrameTooLarge, error.GetProperty("code").GetInt32());
            Assert.Equal("too-large", error.GetProperty("data").GetProperty("reason").GetString());
            Assert.Equal(Limit, error.GetProperty("data").GetProperty("maxChars").GetInt32());
            Assert.Contains("too large", error.GetProperty("message").GetString());
        }
        using var fits = JsonDocument.Parse(lines[1]);
        Assert.Equal("fits", fits.RootElement.GetProperty("result").GetProperty("text").GetString());
        Assert.False(client.IsFaulted);
    }

    [Fact]
    public async Task Daemon_LeavesOutANotificationOverTheLimit_AndKeepsTheConnection()
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output) { AutoFlush = true };
        var client = new ServerClient(new StreamReader(new MemoryStream()), writer) { MaxSendChars = Limit };

        await client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("big", new { text = new string('x', Limit * 2) }), default);
        await client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("small", new { text = "fits" }), default);

        var lines = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var only = Assert.Single(lines);
        Assert.Contains("\"small\"", only);
        Assert.False(client.IsFaulted);
    }

    [Fact]
    public async Task Bridge_AnswersARequestOverTheLimitAtOnce_WithoutWritingIt_AndKeepsTheBridge()
    {
        var toBridge = new Pipe();
        var fromBridge = new Pipe();
        using var bridge = new SessionBridge(new StreamReader(toBridge.Reader.AsStream()),
            new StreamWriter(fromBridge.Writer.AsStream()) { AutoFlush = true }, "test", maxFrameChars: Limit);
        var remoteWriter = new StreamWriter(toBridge.Writer.AsStream()) { AutoFlush = true };
        var remoteReader = new StreamReader(fromBridge.Reader.AsStream());
        bridge.StartReading();

        var response = await bridge.SendRequestAsync("file.write", new { content = new string('x', Limit * 2) })
            .WaitAsync(TestTimeouts.Hang);

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.FrameTooLarge, response.Error!.Code);
        Assert.Contains("too large", response.Error.Message);

        // Nothing of it reached the wire: the next line the daemon reads is the next request, whole.
        var next = bridge.SendRequestAsync("health");
        var line = await remoteReader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
        using var doc = JsonDocument.Parse(line!);
        Assert.Equal("health", doc.RootElement.GetProperty("method").GetString());
        await remoteWriter.WriteLineAsync(JsonRpcProtocol.SerializeResponse(doc.RootElement.GetProperty("id").GetInt64(), new { ok = true }));
        Assert.False((await next.WaitAsync(TestTimeouts.Hang)).IsError);
    }

    /// <summary>Non-ASCII text crosses the wire as itself, not as six-character escapes.</summary>
    [Fact]
    public void Wire_WritesNonAsciiTextAsItself()
    {
        var text = "日本語のテキスト <é> & 'quote' +";
        var frame = JsonRpcProtocol.SerializeResponse(1, new { text });

        Assert.Contains(text, frame);
        using var doc = JsonDocument.Parse(frame);
        Assert.Equal(text, doc.RootElement.GetProperty("result").GetProperty("text").GetString());
        // JSON's own escapes still hold: a quote and a control character cannot break the frame.
        Assert.DoesNotContain('\n', JsonRpcProtocol.SerializeResponse(1, new { text = "a\"b\nc\u0000" }));
    }
}
