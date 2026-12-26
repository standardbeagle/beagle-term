using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// What a program asks its terminal has one reply, the window's or the daemon's (<see cref="TerminalQuestions"/>). The orders of one
/// window coming and going are in the model unheard-question; here is what it leaves out: time, kinds of question, a chunk between two
/// windows, and output that comes while a paint is being sent.
/// </summary>
public sealed class TerminalQuestionsTests
{
    private const string Esc = "\u001b";
    private const string AskCursor = Esc + "[6n";
    private readonly FakeTimeProvider _clock = new();
    private readonly List<string> _written = [];

    private PtyOutputPump Pump() => new("t", hasScreen: true, 80, 24, ringMaxBytes: 1 << 20, ringMaxChunks: 1024,
        new OutputNotificationFrame("process.output", "processId", "t")) { StallClock = _clock, Answer = _written.Add };

    private static void Say(PtyOutputPump pump, string text) => pump.Append(Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetByteCount(text));

    [Theory]
    [InlineData("abc" + AskCursor, Esc + "[1;4R")]
    [InlineData("abc" + Esc + "[?6n", Esc + "[?1;4R")]
    [InlineData(Esc + "[5n", Esc + "[0n")]
    [InlineData(Esc + "[c", Esc + "[?1;2c")]
    [InlineData(Esc + "[>c", Esc + "[>0;10;0c")]
    public void WithNobodyThere_TheDaemonReplies(string asks, string reply)
    {
        Say(Pump(), asks + "more");
        Assert.Equal([reply], _written);
    }

    /// <summary>The window's theme, and what a window does not reply to either: the daemon would make something up.</summary>
    [Theory]
    [InlineData(Esc + "]11;?" + Esc + "\\")]
    [InlineData(Esc + "]10;?\a")]
    [InlineData(Esc + "[?15n")]
    [InlineData(Esc + "[?u")]
    public void WhatTheDaemonDoesNotKnow_ItLeavesAlone(string asks)
    {
        Say(Pump(), asks);
        Assert.Empty(_written);
    }

    [Fact]
    public void EachQuestion_HasTheCursorOfItsOwnPlace()
    {
        Say(Pump(), $"a{AskCursor}bc{AskCursor}\r\n{AskCursor}");
        Assert.Equal([$"{Esc}[1;2R", $"{Esc}[1;4R", $"{Esc}[2;1R"], _written);
    }

    /// <summary>Text from an earlier daemon, or from before a restart: its program was answered, or is gone.</summary>
    [Fact]
    public void WhatAScreenIsSeededWith_AsksNothing()
    {
        var pump = Pump();
        pump.SeedScreenFromHandover("abc" + AskCursor);
        Say(pump, "more");
        Assert.Empty(_written);
    }

    [Fact]
    public async Task TheWindowThatLeft_IsNotHeardAfterTheDaemon()
    {
        var pump = Pump();
        var (window, sink) = Window();
        await using var _ = window;
        pump.BindInitial(window);
        Say(pump, "abc" + AskCursor);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Empty(_written); // the window has it
        var asked = Assert.Single(Frames(sink), f => f.Text.Contains(AskCursor));

        pump.Release();
        Assert.Equal([$"{Esc}[1;4R"], _written);
        Assert.Null(pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[1;4R", 0)));
    }

    /// <summary>The connection is dead and nobody has noticed: the question itself cannot be sent, or what is printed after it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWindowLostWhileOutputIsSent_LeavesTheQuestionToTheDaemon(bool questionArrived)
    {
        var pump = Pump();
        var (window, sink) = Window();
        await using var _ = window;
        pump.BindInitial(window);
        if (!questionArrived) sink.Dispose();
        Say(pump, "abc" + AskCursor);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        if (questionArrived)
        {
            Assert.Empty(_written);
            sink.Dispose();
            Say(pump, "more");
            await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        }
        Assert.Null(pump.AttachedClientId);
        Assert.Equal([$"{Esc}[1;4R"], _written);
    }

    /// <summary>A program that asks and does not read: the answers beyond the bound are left out, the others keep their order.</summary>
    [Fact]
    public async Task AnswersToAProgramThatDoesNotRead_AreBounded_AndKeepTheirOrder()
    {
        using var reads = new ManualResetEventSlim();
        List<string> read = [];
        var answers = new TerminalAnswerWriter("t", bytes =>
        {
            reads.Wait(TestTimeouts.Hang);
            read.Add(Encoding.ASCII.GetString(bytes));
        });
        for (var i = 0; i < TerminalAnswerWriter.MaxWaiting + 5; i++) answers.Write($"{i}");
        Assert.Equal(TerminalAnswerWriter.MaxWaiting, answers.UnderWay);
        reads.Set();
        await EventWaiters.WaitForConditionAsync(() => answers.UnderWay == 0, TestTimeouts.Hang);
        Assert.Equal(Enumerable.Range(0, TerminalAnswerWriter.MaxWaiting).Select(i => $"{i}"), read);
    }

    [Fact]
    public async Task AQuestionTheWindowRepliedTo_IsNotAnsweredWhenItLeaves()
    {
        var pump = Pump();
        var (window, sink) = Window();
        await using var _ = window;
        pump.BindInitial(window);
        Say(pump, $"abc{AskCursor}{Esc}[c{AskCursor}");
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        var asked = Assert.Single(Frames(sink));

        Assert.NotNull(pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[9;9R", 0))); // another width: its own place for the cursor
        Assert.NotNull(pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[?62;4;22c", 0)));
        pump.Release();
        Assert.Equal([$"{Esc}[1;4R"], _written); // the second cursor question
    }

    /// <summary>The panel beside it makes one window's terminal narrower: its lines break elsewhere, and its cursor is on another row.</summary>
    [Theory]
    [InlineData(80, 24, "[9;9R")] // the program's size: the window's own word, as ever
    [InlineData(0, 0, "[9;9R")] // a window that does not say
    [InlineData(60, 24, "[1;4R")]
    [InlineData(80, 20, "[1;4R")]
    public async Task WhereTheCursorIs_IsSaidInTheProgramsSize(int cols, int rows, string told)
    {
        var pump = Pump();
        var (window, sink) = Window();
        await using var _ = window;
        pump.BindInitial(window);
        Say(pump, $"abc{AskCursor}{Esc}[c");
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        var asked = Assert.Single(Frames(sink));

        Assert.Equal(Esc + told, pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[9;9R", 0, $"{Esc}[R", cols, rows)));
        // What a terminal is does not depend on its size.
        Assert.Equal($"{Esc}[?62;4;22c", pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[?62;4;22c", 0, null, cols, rows)));
        pump.Release();
        Assert.Empty(_written);
    }

    /// <summary>The program can ask between its terminal's new size and the daemon's screen having it.</summary>
    [Fact]
    public async Task TheWindowThatJustResizedTheTerminal_IsBelieved()
    {
        var pump = Pump();
        var (window, sink) = Window();
        await using var _ = window;
        pump.BindInitial(window);
        Say(pump, "abc" + AskCursor);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        pump.ResizeScreen(60, 24);
        var asked = Assert.Single(Frames(sink));
        Assert.Equal($"{Esc}[9;9R", pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[9;9R", 0, $"{Esc}[R", 60, 24)));
    }

    /// <summary>
    /// A hidden window that was sent too much throws the output away, and never sees the question. PowerShell 7.7 waited ten seconds, read the next reply as other characters
    /// than were written, and ran what they made of its prompt.
    /// </summary>
    [Fact]
    public async Task AWindowThatDoesNotReply_LeavesTheQuestionToTheDaemon()
    {
        var pump = Pump();
        var (window, sink) = Window();
        await using var _ = window;
        pump.BindInitial(window);
        Say(pump, "abc" + AskCursor);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        _clock.Advance(TerminalQuestions.WindowReplies - TimeSpan.FromMilliseconds(1));
        Assert.Empty(_written);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal([$"{Esc}[1;4R"], _written);

        // The window was only slow: its reply is one too many, and nothing is left to answer when it goes.
        var asked = Assert.Single(Frames(sink));
        Assert.Null(pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[1;4R", 0)));
        pump.Release();
        _clock.Advance(TerminalQuestions.WindowReplies);
        Assert.Single(_written);
    }

    /// <summary>Each question has its own time: the timer set for one that was replied to must not cut the next one short, or miss it.</summary>
    [Fact]
    public async Task TheNextQuestion_HasItsOwnTime()
    {
        var pump = Pump();
        var (window, sink) = Window();
        await using var _ = window;
        pump.BindInitial(window);
        Say(pump, "abc" + AskCursor);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(pump.ReplyTo(new AnswerName(Assert.Single(Frames(sink)).Seq, $"{Esc}[1;4R", 0)));
        _clock.Advance(TerminalQuestions.WindowReplies * 0.6);
        Say(pump, "de" + AskCursor);
        _clock.Advance(TerminalQuestions.WindowReplies * 0.6);
        Assert.Empty(_written);
        _clock.Advance(TerminalQuestions.WindowReplies * 0.4);
        Assert.Equal([$"{Esc}[1;6R"], _written);
        Say(pump, AskCursor);
        _clock.Advance(TerminalQuestions.WindowReplies);
        Assert.Equal(2, _written.Count);
    }

    /// <summary>One frame holds an overdue question and a newer one, and a reply names the frame: both are the daemon's, or one had two replies.</summary>
    [Fact]
    public async Task ANewerQuestionInTheSameFrame_IsAnsweredWithTheOverdueOne()
    {
        var pump = Pump();
        var (window, sink) = Window();
        await using var _ = window;
        pump.BindInitial(window);
        Say(pump, "abc" + AskCursor);
        _clock.Advance(TerminalQuestions.WindowReplies * 0.5);
        Say(pump, "de" + AskCursor);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
        var asked = Assert.Single(Frames(sink));
        _clock.Advance(TerminalQuestions.WindowReplies * 0.5);
        Assert.Equal([$"{Esc}[1;4R", $"{Esc}[1;6R"], _written);
        Assert.Null(pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[1;4R", 0)));
        Assert.Null(pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}[1;6R", 1)));
        _clock.Advance(TerminalQuestions.WindowReplies);
        Assert.Equal(2, _written.Count);
    }

    /// <summary>A client that names no question: its reply goes through, and counts.</summary>
    [Fact]
    public void AReplyWithoutAName_Counts()
    {
        var pump = Pump();
        var (window, _) = Window();
        pump.BindInitial(window);
        Say(pump, AskCursor);
        pump.NoteTyped(Encoding.ASCII.GetBytes($"{Esc}[A")); // a key is no reply
        pump.NoteTyped(Encoding.ASCII.GetBytes($"{Esc}[1;1R"));
        pump.Release();
        Assert.Empty(_written);
    }

    /// <summary>
    /// What only a window knows (a colour, its size) and what the daemon answers itself: after the window's time the program has gone
    /// on, and the reply would be typed at the next prompt. Also while the program keeps printing, and not for what it asks then.
    /// </summary>
    [Theory]
    [InlineData("]11;?\u001b\\", "]11;rgb:1e1e/1e1e/1e1e\u001b\\")]
    [InlineData("[18t", "[8;24;80t")]
    [InlineData("[?u", "[?0u")]
    [InlineData("[c", "[?62;4;22c")]
    [InlineData("[6n", "[1;1R")]
    public async Task AReplyAfterTheWindowsTime_IsDropped_AndTheNextOneIsNot(string asks, string reply)
    {
        foreach (var goesOn in new[] { false, true })
        {
            var pump = Pump();
            var (window, sink) = Window();
            await using var _ = window;
            pump.BindInitial(window);
            Say(pump, "first");
            _clock.Advance(TimeSpan.FromMilliseconds(100)); // no mark of its own
            Say(pump, Esc + asks);
            await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
            var late = Assert.Single(Frames(sink));
            for (var i = 0; i < 60; i++)
            {
                _clock.Advance(TerminalQuestions.WindowReplies / 50);
                if (goesOn) Say(pump, ".");
            }
            await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
            Assert.Null(pump.ReplyTo(new AnswerName(late.Seq, Esc + reply, 0)));

            Say(pump, Esc + asks);
            await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
            _clock.Advance(TerminalQuestions.WindowReplies * 0.8); // as late as a hidden window can be
            Assert.NotNull(pump.ReplyTo(new AnswerName(Frames(sink)[^1].Seq, Esc + reply, 0)));
        }
    }

    /// <summary>The usual order: it prints, asks at once, waits, goes on and prints its prompt. The question keeps its age.</summary>
    [Theory]
    [InlineData(6.0, 0.1)] // it goes on after the window's time
    [InlineData(4.0, 1.5)] // it goes on before it, and the reply comes after it
    public async Task APromptAfterThePause_DoesNotMakeTheQuestionYoung(double promptAfter, double replyAfter)
    {
        foreach (var heldUp in new[] { false, true })
        {
            var pump = Pump();
            var (window, sink) = Window();
            await using var _ = window;
            pump.BindInitial(window);
            Say(pump, "first");
            _clock.Advance(TimeSpan.FromMilliseconds(100));
            Say(pump, $"{Esc}]11;?{Esc}\\");
            if (!heldUp) await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
            _clock.Advance(TimeSpan.FromSeconds(promptAfter));
            Say(pump, "prompt");
            if (heldUp && promptAfter < TerminalQuestions.WindowReplies.TotalSeconds) continue; // one frame, and in time for its prompt
            await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);
            _clock.Advance(TimeSpan.FromSeconds(replyAfter));
            var asked = Assert.Single(Frames(sink), f => f.Text.Contains("]11;?"));
            Assert.DoesNotContain("prompt", asked.Text);
            Assert.Null(pump.ReplyTo(new AnswerName(asked.Seq, $"{Esc}]11;rgb:1e1e/1e1e/1e1e{Esc}\\", 0)));
        }
    }

    /// <summary>Such a client reads its own terminal, which can hand it two replies and a key at once.</summary>
    [Theory]
    [InlineData(Esc + "[1;1R" + Esc + "[?62;4c", 0)]
    [InlineData("a" + Esc + "[1;1R" + Esc + "[A" + Esc + "[?62;4cb", 0)]
    [InlineData("a" + Esc + "[?62;4c" + Esc + "[1;", 1)]
    [InlineData(Esc, 2)]
    public void RepliesWithoutAName_CountAlsoInOnePiece(string typed, int left)
    {
        var pump = Pump();
        var (window, _) = Window();
        pump.BindInitial(window);
        Say(pump, $"{AskCursor}{Esc}[c");
        pump.NoteTyped(Encoding.ASCII.GetBytes(typed));
        _clock.Advance(TerminalQuestions.WindowReplies);
        Assert.Equal(left, _written.Count);
    }

    /// <summary>
    /// Asked while the paint is on its way: the daemon has replied, and the window is given the question after the paint. Its reply is
    /// dropped, and the next question, asked right behind it, is the window's: it comes in a frame of its own.
    /// </summary>
    [Fact]
    public async Task AQuestionDuringThePaint_AndTheNextOneAfterIt_HaveOneReplyEach()
    {
        var pump = Pump();
        var sink = new HeldSink();
        await using var window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        Assert.True(pump.TryClaim(window, takeover: null, holdForPaint: true, admit: null, out _));
        var painting = pump.ResumeAsync();
        await sink.Reached.Task.WaitAsync(TestTimeouts.Hang);
        Say(pump, "abc" + AskCursor);
        Assert.Equal([$"{Esc}[1;4R"], _written);
        sink.LetGo.SetResult();
        await painting.WaitAsync(TestTimeouts.Hang);
        Say(pump, AskCursor);
        await pump.DeliverAsync().WaitAsync(TestTimeouts.Hang);

        var asked = Frames(sink.Kept).Where(f => f.Text.Contains(AskCursor)).ToList();
        Assert.Equal(2, asked.Count);
        Assert.Null(pump.ReplyTo(new AnswerName(asked[0].Seq, $"{Esc}[1;4R", 0)));
        Assert.NotNull(pump.ReplyTo(new AnswerName(asked[1].Seq, $"{Esc}[1;4R", 0)));
        pump.Release();
        Assert.Single(_written);
    }

    [Fact]
    public void ARunOfOutput_DoesNotCrossTheMark()
    {
        var ring = new DetachOutputRing(1 << 20, 1024);
        foreach (var chunk in new[] { "one", "two", "three" }) ring.Append(Encoding.ASCII.GetBytes(chunk));
        Assert.True(ring.TryPeekRun(-1, 1000, out var run, out var last, apartAt: 1));
        Assert.Equal(("onetwo", 1L), (Encoding.ASCII.GetString(run), last));
        Assert.True(ring.TryPeekRun(1, 1000, out run, out last, apartAt: 1));
        Assert.Equal(("three", 2L), (Encoding.ASCII.GetString(run), last));
    }

    private static (ServerClient Client, MemoryStream Sink) Window()
    {
        var sink = new MemoryStream();
        return (new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true }), sink);
    }

    private static List<(long Seq, string Text)> Frames(MemoryStream sink)
    {
        List<(long, string)> frames = [];
        foreach (var line in Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var frame = JsonDocument.Parse(line);
            var output = frame.RootElement.GetProperty("params");
            frames.Add((output.TryGetProperty("seq", out var seq) ? seq.GetInt64() : -1,
                Encoding.UTF8.GetString(Convert.FromBase64String(output.GetProperty("data").GetString()!))));
        }
        return frames;
    }

    /// <summary>The first write stands until it is let go.</summary>
    private sealed class HeldSink : Stream
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource LetGo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly MemoryStream Kept = new();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reached.TrySetResult();
            await LetGo.Task.WaitAsync(TestTimeouts.Hang, cancellationToken);
            Kept.Write(buffer.Span);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => Kept.Write(buffer, offset, count);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
    }
}
