using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Compressed output from the pump to the window's bridge: the same notifications come out as without it, whoever is older gets
/// plain output, and what cannot be read never reaches a terminal (tests/Statewalk/models/checked/output-compression.kdl).
/// </summary>
public class CompressedOutputTests
{
    /// <summary>One connection: a session server's client on one side, a window's bridge on the other.</summary>
    private sealed class Link : IAsyncDisposable
    {
        private readonly Pipe _down = new();
        private readonly StreamWriter _up;
        private readonly Task _answers;
        private readonly List<(string Method, JsonElement Params)> _heard = [];
        private readonly SemaphoreSlim _came = new(0);
        internal readonly ServerClient Client;
        internal readonly SessionBridge Bridge;
        internal readonly MemoryStream Wire = new();

        internal Link(CompressedOutputWish? wish, bool fastPath = true, bool olderServer = false)
        {
            var up = new Pipe();
            Client = new ServerClient(new StreamReader(up.Reader.AsStream()),
                new StreamWriter(new Tee(_down.Writer.AsStream(), Wire)) { AutoFlush = true });
            _up = new StreamWriter(up.Writer.AsStream()) { AutoFlush = true };
            Bridge = new SessionBridge(new StreamReader(_down.Reader.AsStream()), _up, "test", fastPath: fastPath, compressedOutput: wish);
            Bridge.NotificationReceived += (_, e) =>
            {
                lock (_heard) _heard.Add((e.Method, e.Params!.Value));
                _came.Release();
            };
            Bridge.StartReading();
            _answers = Task.Run(async () =>
            {
                while (await Client.ReadLineAsync() is { } line)
                {
                    var request = JsonRpcProtocol.TryParseRequest(line)!;
                    if (request.Method == OutputTurns.ReceivedMethod) { Client.HeardReceived(request); continue; }
                    if (!olderServer)
                    {
                        Client.TakeOutputCodec(request);
                        await Client.OfferTurnsAsync(request);
                    }
                    await Client.WriteResponseAsync(request.Id, new { status = "ok" });
                }
            });
        }

        internal Task Health() => Bridge.SendRequestAsync("health").WaitAsync(TestTimeouts.Hang);

        internal async Task<List<(string Method, JsonElement Params)>> Hear(int count)
        {
            for (var i = 0; i < count; i++) Assert.True(await _came.WaitAsync(TestTimeouts.Hang));
            lock (_heard) return [.. _heard];
        }

        internal bool CompressedSent => Encoding.UTF8.GetString(Wire.ToArray()).Contains("\n~");

        public async ValueTask DisposeAsync()
        {
            Bridge.Dispose();
            // Its reader ends with the input, before the client goes.
            await _up.DisposeAsync();
            await _answers.WaitAsync(TestTimeouts.Hang);
            await Client.DisposeAsync();
        }
    }

    private sealed class Tee(Stream to, MemoryStream copy) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) { copy.Write(buffer, offset, count); to.Write(buffer, offset, count); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { copy.Write(buffer.Span); await to.WriteAsync(buffer, ct); }
        public override void Flush() => to.Flush();
        public override Task FlushAsync(CancellationToken ct) => to.FlushAsync(ct);
        protected override void Dispose(bool disposing) { if (disposing) to.Dispose(); }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static PtyOutputPump Pump(string id) => new(id, hasScreen: true, 80, 24,
        DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks, new OutputNotificationFrame("process.output", "processId", id));

    private static byte[] Redraw(int n) => Encoding.UTF8.GetBytes(
        string.Concat(Enumerable.Range(1, 20).Select(row => $"\x1b[{row};1H\x1b[38;5;{row}mrow {row} of the picture é{(row == n % 20 ? n : 0)}\x1b[K")));

    private static async Task Say(PtyOutputPump pump, byte[] output)
    {
        pump.Append(output, output.Length);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
    }

    private static async Task<List<(string, string)>> TwoTerminals(Link link)
    {
        await using (link)
        {
            await link.Health();
            var pumps = new[] { Pump("p-1"), Pump("p-\"2") };
            foreach (var pump in pumps) pump.BindInitial(link.Client);
            for (var i = 0; i < 40; i++) await Say(pumps[i % 3 == 0 ? 1 : 0], Redraw(i));
            // A window that takes a terminal again is painted on the same connection.
            Assert.True(pumps[0].TryClaim(link.Client, null, holdForPaint: true, null, out _));
            await pumps[0].ResumeAsync().WaitAsync(TestTimeouts.Hang);
            await Say(pumps[0], [0x1b]);
            return [.. (await link.Hear(42)).Select(h => (h.Method, h.Params.GetRawText()))];
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheWindowHearsTheSame_WithAndWithoutCompression(bool fastPath)
    {
        var plain = new Link(wish: null, fastPath);
        var compressed = new Link(new(), fastPath);
        var expected = await TwoTerminals(plain);
        // Base64's + is escaped in one of the two: the same JSON. A terminal numbers its output from the time it began: counted from its first here.
        static List<string> Read(List<(string Method, string Params)> all)
        {
            var first = new Dictionary<string, long>();
            return all.ConvertAll(one =>
            {
                using var p = JsonDocument.Parse(one.Params);
                var id = p.RootElement.GetProperty("processId").GetString()!;
                return one.Method + string.Concat(p.RootElement.EnumerateObject().Select(v =>
                {
                    if (v.Name != "seq") return $"|{v.Name}={v.Value}";
                    var seq = v.Value.GetInt64();
                    if (first.TryAdd(id, seq)) Assert.True(seq > 0);
                    return $"|seq=+{seq - first[id]}";
                }));
            });
        }
        Assert.Equal(Read(expected), Read(await TwoTerminals(compressed)));
        Assert.False(plain.CompressedSent);
        Assert.True(compressed.CompressedSent);
        Assert.True(compressed.Wire.Length * 4 < plain.Wire.Length, $"{compressed.Wire.Length} of {plain.Wire.Length} bytes");
    }

    /// <summary>One byte counted by one side only would in time leave the link full for good, or never full (<see cref="OutputTurns"/>).</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task BothSidesCountTheSameBytes(bool fastPath, bool compressed)
    {
        await using var link = new Link(new() { Setting = () => compressed }, fastPath);
        await link.Health();
        var pump = Pump("p-é");
        pump.BindInitial(link.Client);
        for (var i = 0; i < 30; i++) await Say(pump, Redraw(i));
        await link.Client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("test.note", new { text = "é, and no output" }), CancellationToken.None);
        await link.Hear(31);
        await link.Health();
        Assert.Equal(compressed, link.CompressedSent);
        var turns = Assert.IsType<OutputTurns>(link.Client.Turns);
        using var hang = new CancellationTokenSource(TestTimeouts.Hang);
        while (turns.OnItsWay != 0) await Task.Delay(5, hang.Token);
    }

    [Fact]
    public async Task AnOlderServer_AndASwitchedOffWindow_GetPlainOutput()
    {
        var older = new Link(new(), olderServer: true);
        var off = new Link(new() { Setting = () => false });
        Assert.Equal(42, (await TwoTerminals(older)).Count);
        Assert.Equal(42, (await TwoTerminals(off)).Count);
        Assert.False(older.CompressedSent);
        Assert.False(off.CompressedSent);
    }

    /// <summary>Plain output between compressed lines is no part of the stream, on either side.</summary>
    [Fact]
    public async Task SwitchedOffAndOnAgain_TheStreamGoesOn()
    {
        await using var link = new Link(new());
        await link.Health();
        var pump = Pump("p");
        pump.BindInitial(link.Client);
        var said = new List<byte>();
        for (var i = 0; i < 9; i++)
        {
            if (i % 3 == 0) link.Client.TakeOutputCodec(Codec(i == 3 ? "none" : CompressedOutput.Brotli));
            said.AddRange(Redraw(i));
            await Say(pump, Redraw(i));
        }
        Assert.Equal(said, (await link.Hear(9)).SelectMany(h => h.Params.GetProperty("data").GetBytesFromBase64()));
    }

    private static JsonRpcRequest Codec(string codec) =>
        JsonRpcProtocol.TryParseRequest($$$"""{"jsonrpc":"2.0","id":1,"method":"health","params":{"outputCodec":"{{{codec}}}"}}""")!;

    /// <summary>Desktop shutdown asks for health with parameters of its own.</summary>
    [Fact]
    public async Task AHealthRequestThatSaysNothingOfIt_ChangesNothing()
    {
        await using var link = new Link(new());
        await link.Health();
        await link.Bridge.SendRequestAsync("health", new { }).WaitAsync(TestTimeouts.Hang);
        var pump = Pump("p");
        pump.BindInitial(link.Client);
        await Say(pump, Redraw(1));
        await link.Hear(1);
        Assert.True(link.CompressedSent);
    }

    /// <summary>A login shell prints what it likes before the session server speaks.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABannerThatLooksLikeCompressedOutput_IsNone(bool fastPath)
    {
        var wish = new CompressedOutputWish();
        await using var link = new Link(wish, fastPath);
        await link.Client.WriteLineAsync("~~~ Welcome ~~~", CancellationToken.None);
        await link.Health();
        var pump = Pump("p");
        pump.BindInitial(link.Client);
        await Say(pump, Redraw(1));
        Assert.Equal(Redraw(1), (await link.Hear(1))[0].Params.GetProperty("data").GetBytesFromBase64());
        Assert.True(link.CompressedSent);
        Assert.True(wish.Asked);
    }

    [Fact]
    public void ASettingThatCannotBeRead_AsksForPlain() =>
        Assert.False(new CompressedOutputWish { Setting = () => throw new InvalidOperationException("busy") }.Asked);

    [Fact]
    public async Task OutputThatCannotBeRead_EndsTheConnection_AndTheNextAsksForPlain()
    {
        var wish = new CompressedOutputWish();
        await using var link = new Link(wish);
        var ended = new TaskCompletionSource();
        link.Bridge.Disconnected += (_, _) => ended.TrySetResult();
        await link.Client.WriteLineAsync(
            """{"jsonrpc":"2.0","method":"$/outputStream","params":{"stream":0,"method":"output","idName":"sessionId","id":"s"}}""", CancellationToken.None);
        await link.Client.WriteLineAsync("~3 1 CwCAYQ==", CancellationToken.None);
        await ended.Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(wish.Asked);
    }

    [Fact]
    public void MoreTerminalsThanStreams_AreAllReadRight()
    {
        using var server = new OutputCompressor();
        using var window = new OutputDecompressor();
        var terminals = Enumerable.Range(0, CompressedOutput.MaxStreams + 5).Select(i => (object)$"t{i}").ToArray();
        for (var round = 0; round < 3; round++)
        {
            foreach (var terminal in terminals)
            {
                var raw = Redraw(round);
                var heard = Read(window, server.Encode(terminal, "process.output", "processId", (string)terminal, raw, round).Span);
                Assert.Equal(terminal, heard!.Value.GetProperty("processId").GetString());
                Assert.Equal(round, heard.Value.GetProperty("seq").GetInt32());
                Assert.Equal(raw, heard.Value.GetProperty("data").GetBytesFromBase64());
            }
        }
        Assert.Equal(CompressedOutput.MaxStreams, server.StreamCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4_096)]
    [InlineData(4_097)]
    [InlineData(65_536)]
    [InlineData(65_537)]
    [InlineData(300_000)]
    [InlineData(CompressedOutput.MaxOutputBytes)]
    public void OutputOfAnySizeUpToTheLimit_WithOrWithoutRepeats_ComesOutWhole(int length)
    {
        using var server = new OutputCompressor();
        using var window = new OutputDecompressor();
        var noise = new byte[length];
        new Random(7).NextBytes(noise);
        foreach (var raw in new[] { noise, new byte[length], noise })
        {
            var heard = Read(window, server.Encode(this, "output", "sessionId", "s", raw, null).Span);
            Assert.False(heard!.Value.TryGetProperty("seq", out _));
            Assert.True(raw.AsSpan().SequenceEqual(heard.Value.GetProperty("data").GetBytesFromBase64()));
        }
    }

    [Fact]
    public void ALineThatStandsForTooMuch_IsRefused()
    {
        using var window = new OutputDecompressor();
        using var start = JsonDocument.Parse("""{"stream":0,"method":"output","idName":"sessionId","id":"s"}""");
        window.Begin(start.RootElement);
        var raw = new byte[CompressedOutput.MaxOutputBytes + 1];
        var compressed = new byte[4096];
        Assert.True(System.IO.Compression.BrotliEncoder.TryCompress(raw, compressed, out var length, 4, 18));
        var line = Encoding.ASCII.GetBytes($"~0 - {Convert.ToBase64String(compressed, 0, length)}");
        Assert.Throws<InvalidDataException>(() => window.Decode(line));
    }

    [Theory]
    [InlineData("~")]
    [InlineData("~0")]
    [InlineData("~0 1")]
    [InlineData("~0 x CwCAYQ==")]
    [InlineData("~0 1 %%%%")]
    [InlineData("~-1 1 CwCAYQ==")]
    [InlineData("~99999999999 1 CwCAYQ==")]
    [InlineData("~31 1 CwCAYQ==")]
    public void ALineOutOfForm_IsRefused(string line)
    {
        using var window = new OutputDecompressor();
        using var start = JsonDocument.Parse("""{"stream":0,"method":"output","idName":"sessionId","id":"s"}""");
        window.Begin(start.RootElement);
        Assert.Throws<InvalidDataException>(() => window.Decode(Encoding.ASCII.GetBytes(line)));
    }

    private static JsonElement? Read(OutputDecompressor window, ReadOnlySpan<byte> lines)
    {
        JsonElement? heard = null;
        foreach (var range in lines.Split((byte)'\n'))
        {
            var line = lines[range];
            if (line.IsEmpty) continue;
            if (window.IsLine(line)) heard = window.Decode(line).Params;
            else
            {
                using var start = JsonDocument.Parse(line.ToArray());
                window.Begin(start.RootElement.GetProperty("params"));
            }
        }
        return heard;
    }
}
