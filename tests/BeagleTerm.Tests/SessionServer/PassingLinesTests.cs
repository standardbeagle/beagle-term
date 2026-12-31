using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The pieces of text a <c>/claude</c> chat streams while it writes (<see cref="PassingLines"/>): the window that watches
/// gets them, in their place, and neither the replay nor the transcript keeps one or loses a record to one.
/// </summary>
public class PassingLinesTests
{
    private static string Piece(string text) =>
        $$$$"""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{{{{text}}}}"}}}""" + "\n";

    private static string Record(string text) => $$$"""{"type":"assistant","message":{"content":"{{{text}}}"}}""" + "\n";

    /// <summary>A pump over a pipe, what it stored, and a window whose lines can be read.</summary>
    private sealed class Pipe : IAsyncDisposable
    {
        public readonly PtyOutputPump Pump;
        public readonly List<(string Text, long? Through)> Stored = [];
        private readonly MemoryStream _sent = new();
        public readonly ServerClient Window;
        public long At;

        public Pipe(int ringBytes = 1 << 20, int ringChunks = 1024)
        {
            Pump = new PtyOutputPump("Process t", hasScreen: false, 80, 24, ringBytes, ringChunks,
                new OutputNotificationFrame("process.output", "processId", "t"));
            Pump.Stored = (bytes, through, _) => Stored.Add((Encoding.UTF8.GetString(bytes), through));
            Window = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(_sent, new UTF8Encoding(false)) { AutoFlush = true });
        }

        public string Transcript => string.Concat(Stored.Select(s => s.Text));

        public void Read(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Pump.Append(bytes, bytes.Length, At += bytes.Length);
        }

        public async Task AttachAsync()
        {
            Assert.True(Pump.TryClaim(Window, takeover: null, holdForPaint: true, admit: null, out _));
            _sent.SetLength(0);
            await Pump.ResumeAsync();
        }

        /// <summary>What the window was sent since it attached, as one stream.</summary>
        public async Task<string> SeenAsync()
        {
            await Pump.DeliverAsync();
            var all = new StringBuilder();
            foreach (var line in Encoding.UTF8.GetString(_sent.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var frame = JsonDocument.Parse(line);
                all.Append(Encoding.UTF8.GetString(frame.RootElement.GetProperty("params").GetProperty("data").GetBytesFromBase64()));
            }
            return all.ToString();
        }

        public ValueTask DisposeAsync() => Window.DisposeAsync();
    }

    [Fact]
    public async Task TheWindowSeesEveryPiece_AndTheTranscriptAndTheReplayNone()
    {
        await using var pipe = new Pipe();
        await pipe.AttachAsync();
        var stream = Record("one") + Piece("Hel") + Piece("lo") + Record("Hello") + Piece("a");

        pipe.Read(stream);

        Assert.Equal(stream, await pipe.SeenAsync());
        Assert.Equal(Record("one") + Record("Hello"), pipe.Transcript);
        await pipe.AttachAsync();
        Assert.Equal(Record("one") + Record("Hello"), await pipe.SeenAsync());
    }

    /// <summary>One read ends wherever it ends: cut at any byte, the window gets the same stream and the transcript the same records.</summary>
    [Fact]
    public void ACutAnywhere_ChangesNothing()
    {
        var stream = Record("ü one") + Piece("Hel") + "{\"type\":\"str\"}\n" + Record("Hello") + Piece("lo") + "\n" + Record("end");
        var kept = Record("ü one") + "{\"type\":\"str\"}\n" + Record("Hello") + "\n" + Record("end");
        var bytes = Encoding.UTF8.GetBytes(stream);
        for (var cut = 1; cut < bytes.Length; cut++)
        {
            var lines = new PassingLines();
            var pieces = new List<PassingLines.Piece>();
            var (lasting, all) = (new List<byte>(), new List<byte>());
            foreach (var part in new[] { bytes[..cut], bytes[cut..] })
            {
                var data = lines.Split(part, pieces).ToArray();
                foreach (var p in pieces)
                {
                    all.AddRange(data[p.Offset..(p.Offset + p.Length)]);
                    if (!p.Passing) lasting.AddRange(data[p.Offset..(p.Offset + p.Length)]);
                }
            }
            Assert.False(lines.HasHeld);
            Assert.Equal(stream, Encoding.UTF8.GetString([.. all]));
            Assert.Equal(kept, Encoding.UTF8.GetString([.. lasting]));
        }

    }

    /// <summary>Hours of streamed text push out no record, with a window that reads and with one that does not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PiecesNeverPushOutARecord(bool reads)
    {
        await using var pipe = new Pipe(ringBytes: 4096, ringChunks: 16);
        await pipe.AttachAsync();
        pipe.Read(Record("first"));
        for (var i = 0; i < 5000; i++)
        {
            pipe.Read(Piece($"piece {i} " + new string('x', 100)));
            if (reads && i % 10 == 0) await pipe.Pump.DeliverAsync();
        }
        pipe.Read(Record("last"));

        Assert.EndsWith(Record("last"), await pipe.SeenAsync());
        Assert.Equal(0, pipe.Pump.DroppedBytes);
        await pipe.AttachAsync();
        Assert.Equal(Record("first") + Record("last"), await pipe.SeenAsync());
    }

    [Fact]
    public void WhatWaitsForASlowReader_IsBounded_AndGoesWhenItIsDelivered()
    {
        var ring = new DetachOutputRing(1 << 20, 64, lineProtocol: true);
        for (var i = 0; i < 1000; i++) ring.AppendPassing(new byte[1024], deliveredThrough: -1);
        Assert.InRange(ring.PassingBytes, 1, DetachOutputRing.MaxPassingBytes);

        ring.AppendPassing(new byte[10], deliveredThrough: ring.NewestSeq);
        Assert.Equal(10, ring.PassingBytes);
    }

    /// <summary>A crash note and a stored chunk name a place in the stream only with everything that reaches it.</summary>
    [Fact]
    public async Task APlaceInTheStream_IsNotNamed_WhileALineIsHeldBack()
    {
        await using var pipe = new Pipe();
        pipe.Read(Record("one"));
        Assert.Equal(pipe.At, pipe.Stored[^1].Through);

        pipe.Read(Record("two") + Piece("Hel")[..30]);
        Assert.Null(pipe.Stored[^1].Through);
        Assert.Null(pipe.Pump.CheckpointPipe());

        pipe.Read(Piece("Hel")[30..] + Record("three") + Piece("lo"));
        Assert.Equal((Record("three"), (long?)pipe.At), pipe.Stored[^1]);
        Assert.Equal(pipe.At, pipe.Pump.CheckpointPipe()!.Value.Offset);
    }

    /// <summary>
    /// Pieces alone move the place in the stream: the place a crash note names is in the transcript, once, and so is that of a
    /// record that was stored while the line behind it was held back.
    /// </summary>
    [Fact]
    public async Task ThePlaceACrashNoteNames_IsInTheTranscript()
    {
        await using var pipe = new Pipe();
        pipe.Read(Record("one") + Piece("Hel")[..30]);
        pipe.Read(Piece("Hel")[30..]);
        for (var i = 0; i < 3; i++)
        {
            pipe.Read(Piece("lo"));
            Assert.Equal(pipe.At, pipe.Pump.CheckpointPipe()!.Value.Offset);
            Assert.Equal(("", (long?)pipe.At), pipe.Stored[^1]);
        }
        Assert.NotNull(pipe.Pump.CheckpointPipe());
        Assert.Equal(4, pipe.Stored.Count);

        pipe.Read(Record("Hello"));
        Assert.NotNull(pipe.Pump.CheckpointPipe());
        Assert.Equal(5, pipe.Stored.Count);
        Assert.Equal(Record("one") + Record("Hello"), pipe.Transcript);
    }

    /// <summary>A value an answer spells over several pieces is no more shown than one in a single piece.</summary>
    [Fact]
    public void AValueSpelledOverPieces_IsNotShown()
    {
        const string value = "made-up-value-0123456789";
        var set = RedactionSet.From([new SecretLease("DEMO_KEY", [], value, SecretDelivery.Auto, DateTimeOffset.MaxValue)]);
        var text = new PassingText();
        var seen = new StringBuilder();
        foreach (var said in new[] { "It is ", value[..9], value[9..15], value[15..] + ", ", "as you ", "see." })
            seen.Append(Said(text.Redact(set, Encoding.UTF8.GetBytes(Piece(said)))));

        Assert.Equal("It is ‹secret:DEMO_KEY›, as you see.", seen.ToString());

        static string Said(ReadOnlySpan<byte> line)
        {
            if (line.IsEmpty) return "";
            using var piece = JsonDocument.Parse(line.ToArray());
            return piece.RootElement.GetProperty("event").GetProperty("delta").GetProperty("text").GetString()!;
        }
    }

    /// <summary>A live upgrade in the middle of a piece: the two servers' transcripts together hold whole lines.</summary>
    [Fact]
    public async Task AHandoverInTheMiddleOfAPiece_LeavesWholeLines()
    {
        await using var before = new Pipe();
        before.Read(Record("one") + Piece("Hel") + Piece("lo")[..40]);
        var (ring, at) = before.Pump.RingForHandover();

        await using var after = new Pipe();
        after.Pump.RestoreRingFromHandover(ring, at);
        after.Read(Piece("lo")[40..] + Piece("!") + Record("Hello!"));

        Assert.Equal(Record("one") + Piece("lo") + Record("Hello!"), before.Transcript + after.Transcript);
        await after.AttachAsync();
        Assert.Equal(Record("one") + Piece("lo") + Record("Hello!"), await after.SeenAsync());
    }

    /// <summary>What the user said while the program was in the middle of a line goes with the upgrade, behind that line's end.</summary>
    [Fact]
    public async Task WhatWaitsForTheEndOfALine_IsHandedOver()
    {
        await using var before = new Pipe();
        before.Read(Record("one") + Record("two")[..5]);
        var saved = before.Pump.AppendOwnLine(Encoding.UTF8.GetBytes("said\n"));
        var (ring, at) = before.Pump.RingForHandover();
        Assert.False(saved.IsCompleted);

        await using var after = new Pipe();
        after.Pump.RestoreRingFromHandover(
            System.Text.Json.JsonSerializer.Deserialize<RingHandover>(System.Text.Json.JsonSerializer.Serialize(ring))!, at);
        after.Read(Record("two")[5..]);

        Assert.Equal(Record("one") + Record("two") + "said\n", before.Transcript + after.Transcript);
    }

    [Fact]
    public async Task TheEnd_ReleasesAnUnfinishedLine()
    {
        await using var pipe = new Pipe();
        pipe.Read(Record("one") + "{\"type\":\"stream_ev");
        Assert.Equal(Record("one"), pipe.Transcript);
        await pipe.Pump.EndAsync();
        Assert.Equal(Record("one") + "{\"type\":\"stream_ev", pipe.Transcript);
    }

    [Fact]
    public void ALineTooLongToBeAPiece_Lasts()
    {
        var line = Encoding.UTF8.GetBytes(Piece(new string('x', PassingLines.MaxHeldBytes)));
        var lines = new PassingLines();
        var pieces = new List<PassingLines.Piece>();
        lines.Split(line.AsSpan(0, PassingLines.MaxHeldBytes + 1), pieces);
        Assert.False(Assert.Single(pieces).Passing);
        lines.Split(line.AsSpan(PassingLines.MaxHeldBytes + 1), pieces);
        Assert.False(Assert.Single(pieces).Passing);
    }
}
