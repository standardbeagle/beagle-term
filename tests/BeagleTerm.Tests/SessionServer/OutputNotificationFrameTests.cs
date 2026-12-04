using System.Buffers;
using System.Text;
using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.SessionServer;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The hot output notifications (<c>process.output</c>, a session's <c>output</c>) are now written
/// as UTF-8 frames built straight from the ring's raw bytes, instead of base64 string →
/// anonymous object → <see cref="JsonRpcProtocol.SerializeNotification"/> → StreamWriter. The wire
/// contract is the JSON, not its bytes: these pin that every frame parses to exactly what the
/// serializer produced (escaping may differ — a literal <c>+</c> where the serializer wrote
/// <c>+</c> — which no JSON reader can tell apart).
/// </summary>
public class OutputNotificationFrameTests
{
    private static readonly byte[] EveryByte = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

    public static TheoryData<string, string, string, byte[]> Cases()
    {
        var data = new TheoryData<string, string, string, byte[]>();
        foreach (var (method, idName) in new[] { ("process.output", "processId"), ("output", "sessionId") })
        {
            data.Add(method, idName, "p-1", EveryByte);
            data.Add(method, idName, "p-1", Array.Empty<byte>());
            data.Add(method, idName, "p-1", DetachOutputRing.BuildDropMarker(123456));
            data.Add(method, idName, "p-1", Encoding.UTF8.GetBytes("{\"type\":\"assistant\"}\n\x1b[31mé€😀\r\n"));
            data.Add(method, idName, "id \"quoted\" \\ <tag> & é \u0001", EveryByte);
            data.Add(method, idName, Guid.NewGuid().ToString("N"), new byte[1]);
            data.Add(method, idName, "p-1", new byte[2]);
        }
        return data;
    }

    private static string OldSerializer(string method, string idName, string id, byte[] raw)
    {
        var b64 = Convert.ToBase64String(raw);
        return idName == "processId"
            ? JsonRpcProtocol.SerializeNotification(method, new { processId = id, data = b64 })
            : JsonRpcProtocol.SerializeNotification(method, new { sessionId = id, data = b64 });
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AFrame_ParsesToWhatTheSerializerWrote(string method, string idName, string id, byte[] raw)
    {
        var frame = new OutputNotificationFrame(method, idName, id).ToArray(raw);

        // One line: exactly one newline, and it is the last byte.
        Assert.Equal((byte)'\n', frame[^1]);
        Assert.Equal(-1, Array.IndexOf(frame, (byte)'\n', 0, frame.Length - 1));

        using var actual = JsonDocument.Parse(frame.AsMemory(0, frame.Length - 1));
        using var expected = JsonDocument.Parse(OldSerializer(method, idName, id, raw));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement),
            $"new: {Encoding.UTF8.GetString(frame)}\nold: {OldSerializer(method, idName, id, raw)}");

        // And the payload is the bytes, whatever the escaping.
        var data = actual.RootElement.GetProperty("params").GetProperty("data").GetString()!;
        Assert.Equal(raw, Convert.FromBase64String(data));
    }

    /// <summary>
    /// A pipes frame carries the ring sequence of its newest chunk (<c>seq</c>, B11): the page
    /// counts what it has consumed against a turn's <c>outputSeq</c>. Same contract — it parses to
    /// what the serializer would have written — and the size it rents is exact.
    /// </summary>
    [Theory]
    [InlineData(0L)]
    [InlineData(9L)]
    [InlineData(10L)]
    [InlineData(1234567890123L)]
    [InlineData(long.MaxValue)]
    public void APipesFrame_CarriesItsSeq_AndParsesToWhatTheSerializerWrote(long seq)
    {
        var frame = new OutputNotificationFrame("process.output", "processId", "p-1");
        foreach (var raw in new[] { EveryByte, Array.Empty<byte>(), Encoding.UTF8.GetBytes("{\"type\":\"result\"}\n") })
        {
            var bytes = frame.ToArray(raw, seq);
            Assert.Equal((byte)'\n', bytes[^1]);
            Assert.Equal(-1, Array.IndexOf(bytes, (byte)'\n', 0, bytes.Length - 1));

            using var actual = JsonDocument.Parse(bytes.AsMemory(0, bytes.Length - 1));
            var expectedJson = JsonRpcProtocol.SerializeNotification("process.output",
                new { processId = "p-1", data = Convert.ToBase64String(raw), seq });
            using var expected = JsonDocument.Parse(expectedJson);
            Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement),
                $"new: {Encoding.UTF8.GetString(bytes)}\nold: {expectedJson}");

            var rented = frame.Rent(raw, seq, out var length);
            try { Assert.Equal(bytes, rented.AsSpan(0, length).ToArray()); }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4096)]
    [InlineData(32 * 1024)]
    public void Rent_IsExactlySized_AndMatchesToArray(int size)
    {
        var raw = new byte[size];
        new Random(size).NextBytes(raw);
        var frame = new OutputNotificationFrame("process.output", "processId", "x");

        var rented = frame.Rent(raw, out var length);
        try
        {
            Assert.Equal(frame.FrameLength(size), length);
            Assert.Equal(frame.ToArray(raw), rented.AsSpan(0, length).ToArray());
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }
}

/// <summary>
/// What the read-loop-to-socket step allocates per 4 KB PTY chunk, old shape against new, and the
/// new path's memory behaviour in the ring. Allocation is per-thread and deterministic, so it is
/// the noise-free signal; the bounds are generous and there is no elapsed-time bound at all.
/// </summary>
public class OutputPathAllocationTests(ITestOutputHelper output)
{
    private const int ChunkSize = 4096;
    private const int Chunks = 256;

    private static ServerClient NullClient() =>
        new(new StreamReader(new MemoryStream()), new StreamWriter(Stream.Null) { AutoFlush = true });

    [Fact]
    public async Task PerChunk_TheNewPathAllocatesAFractionOfTheOld()
    {
        var chunk = new byte[ChunkSize];
        new Random(4).NextBytes(chunk);
        await using var client = NullClient();

        // OLD: the read loop base64-encoded every chunk (the ring and the transcript held that
        // string), and delivery wrapped it in an anonymous object for the JSON serializer, whose
        // string the StreamWriter then transcoded.
        void Old()
        {
            var data = Convert.ToBase64String(chunk);
            var line = JsonRpcProtocol.SerializeNotification("process.output", new { processId = "p-1", data });
            client.WriteLineAsync(line, CancellationToken.None).GetAwaiter().GetResult();
        }

        // NEW: the ring copies raw bytes into a pooled page; delivery encodes base64 straight into
        // a pooled frame and writes its bytes. This is the pump's screen-mode delivery step
        // (TakeNext → TrySendAsync → RemoveThrough), without the emulator, which neither path changed.
        var ring = new DetachOutputRing(DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks);
        var frame = new OutputNotificationFrame("process.output", "processId", "p-1");
        void New()
        {
            ring.Append(chunk);
            Assert.True(ring.TryPeekRun(-1, PtyOutputPump.MaxCoalescedBytes, out var run, out var seq));
            var bytes = frame.Rent(run, out var length);
            try { client.WriteUtf8Async(bytes.AsMemory(0, length), CancellationToken.None).GetAwaiter().GetResult(); }
            finally { ArrayPool<byte>.Shared.Return(bytes); }
            ring.RemoveThrough(seq);
        }

        var oldPerChunk = Measure(Old);
        var newPerChunk = Measure(New);
        output.WriteLine($"allocated per {ChunkSize}-byte chunk: old {oldPerChunk:N0} B, new {newPerChunk:N0} B");

        Assert.False(client.IsFaulted);
        Assert.True(oldPerChunk > 2 * ChunkSize, $"the old path measured {oldPerChunk} B; the baseline is wrong");
        Assert.True(newPerChunk * 8 < oldPerChunk,
            $"new path allocated {newPerChunk} B per chunk against the old path's {oldPerChunk} B");
    }

    private static long Measure(Action step)
    {
        for (var i = 0; i < 32; i++) step(); // warm: JIT, pool, timer
        var best = long.MaxValue;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Chunks; i++) step();
            best = Math.Min(best, (GC.GetAllocatedBytesForCurrentThread() - before) / Chunks);
        }
        return best;
    }

    /// <summary>A terminal whose client keeps up holds no page between reads.</summary>
    [Fact]
    public async Task AScreenPump_WhoseClientKeepsUp_RetainsNoPage()
    {
        await using var client = NullClient();
        var pump = new PtyOutputPump("t", hasScreen: true, 80, 24,
            DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks,
            new OutputNotificationFrame("process.output", "processId", "t"));
        pump.BindInitial(client);

        var chunk = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("hello world\r\n", 300)));
        for (var i = 0; i < 50; i++)
        {
            pump.Append(chunk, chunk.Length);
            await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        }

        Assert.Equal(0, pump.BufferedChunkCount);
        Assert.True(pump.RingRetainedBytes < 1024, $"retained {pump.RingRetainedBytes}");
    }
}

/// <summary>
/// The pipes contract through the pump with raw-byte storage: every claim replays the retained
/// transcript from the top, delivery advances a watermark instead of consuming, and a backlog may
/// arrive as fewer notifications but always as exactly the same bytes in the same order.
/// </summary>
public class PipesPumpReplayTests
{
    private sealed class Capture : IAsyncDisposable
    {
        private readonly MemoryStream _stream = new();
        internal ServerClient Client { get; }

        internal Capture()
        {
            Client = new ServerClient(new StreamReader(new MemoryStream()),
                new StreamWriter(_stream) { AutoFlush = true });
        }

        internal (int Notifications, string Text) Read()
        {
            var lines = Encoding.UTF8.GetString(_stream.ToArray())
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var bytes = new List<byte>();
            foreach (var line in lines)
            {
                using var doc = JsonDocument.Parse(line);
                Assert.Equal("process.output", doc.RootElement.GetProperty("method").GetString());
                var p = doc.RootElement.GetProperty("params");
                Assert.Equal("pipe", p.GetProperty("processId").GetString());
                bytes.AddRange(Convert.FromBase64String(p.GetProperty("data").GetString()!));
            }
            return (lines.Length, Encoding.UTF8.GetString(bytes.ToArray()));
        }

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    private static PtyOutputPump Pipe() => new("pipe", hasScreen: false, 80, 24,
        DetachBufferLimits.MaxBytes, DetachBufferLimits.MaxChunks,
        new OutputNotificationFrame("process.output", "processId", "pipe"));

    private static async Task Claim(PtyOutputPump pump, ServerClient client)
    {
        Assert.True(pump.TryClaim(client, takeover: null, holdForPaint: true, admit: null, out _));
        await pump.ResumeAsync().WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task EveryClaim_ReplaysTheWholeTranscript_AndDeliveryKeepsIt()
    {
        var pump = Pipe();
        var expected = new StringBuilder();
        for (var i = 0; i < 200; i++)
        {
            var line = $"{{\"n\":{i},\"pad\":\"{new string('x', 300)}\"}}\n";
            expected.Append(line);
            var raw = Encoding.UTF8.GetBytes(line);
            pump.Append(raw, raw.Length);
        }

        await using (var first = new Capture())
        {
            await Claim(pump, first.Client);
            var (notifications, text) = first.Read();
            Assert.Equal(expected.ToString(), text);
            // A backlog drains as runs: 200 chunks, ~64 KB, far fewer notifications — never more.
            Assert.InRange(notifications, 1, 200);
            Assert.True(notifications < 20, $"{notifications} notifications for a 64 KB backlog");
        }

        // Delivery advanced a watermark; nothing was consumed.
        Assert.Equal(200, pump.BufferedChunkCount);
        pump.Release(); // the first panel detaches

        // Live output after the claim goes out one chunk per notification, as before.
        await using (var second = new Capture())
        {
            await Claim(pump, second.Client);
            var tail = Encoding.UTF8.GetBytes("{\"n\":\"live\"}\n");
            pump.Append(tail, tail.Length);
            await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);

            var (_, text) = second.Read();
            Assert.Equal(expected + "{\"n\":\"live\"}\n", text);
        }
    }
}
