using System.IO.Pipelines;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A program asks its terminal something and every window that shows the terminal answers: the program reads one reply per
/// question (<see cref="AnsweredQuestions"/>). Each order of two windows is in the model one-reply.
/// </summary>
public sealed class AnsweredQuestionsTests
{
    private const string Cursor = "\x1b[4;18R";
    private readonly AnsweredQuestions _questions = new();

    private bool Take(long seq, int index = 0) => _questions.Take(new AnswerName(seq, Cursor, index));

    [Fact]
    public void OneReplyToEachQuestion_WhicheverWindowIsFirst()
    {
        Assert.True(Take(7));
        Assert.True(Take(7, 1));
        Assert.False(Take(7));
        Assert.True(Take(9));
        Assert.False(Take(7, 1));
        Assert.False(Take(9));
    }

    /// <summary>The second window opened after question 7: it answers 9 first, and 7 has the first window's reply only.</summary>
    [Fact]
    public void AnEarlierQuestionThatNobodyAnswered_StillGetsItsReply()
    {
        Assert.True(Take(9));
        Assert.True(Take(7));
        Assert.False(Take(7));
    }

    [Fact]
    public void AReplyThatDidNotArrive_LeavesTheQuestionOpen()
    {
        Assert.True(Take(7));
        _questions.GiveBack(new AnswerName(7, Cursor, 0));
        Assert.True(Take(7));
    }

    [Fact]
    public void RepliesThatDiffer_AreToTwoQuestions()
    {
        Assert.True(_questions.Take(new AnswerName(7, "\x1b[0n", 0)));
        Assert.True(Take(7));
    }

    /// <summary>Seen on 25 Dec 2026: beside an open panel a window had the prompt two rows lower, and `7;1R7;18R` was typed at it.</summary>
    [Fact]
    public void WindowsThatPlaceTheCursorDifferently_ReplyToOneQuestion()
    {
        const string asks = "\x1b[R";
        Assert.True(_questions.Take(new AnswerName(7, "\x1b[5;1R", 0, asks, 119, 40)));
        Assert.False(_questions.Take(new AnswerName(7, "\x1b[7;1R", 0, asks, 60, 40)));
        Assert.True(_questions.Take(new AnswerName(7, "\x1b[7;18R", 1, asks, 60, 40)));
        Assert.False(_questions.Take(new AnswerName(7, "\x1b[5;18R", 1, asks, 119, 40)));
        _questions.GiveBack(new AnswerName(7, "\x1b[7;18R", 1, asks, 60, 40));
        Assert.True(_questions.Take(new AnswerName(7, "\x1b[5;18R", 1, asks, 119, 40)));
    }

    /// <summary>A window far behind the others: no question loses its only reply, however many were answered since.</summary>
    [Fact]
    public void AQuestionOlderThanAllThatAreRemembered_StillGetsItsReply()
    {
        const int asked = AnsweredQuestions.Kept * 2;
        for (var i = 1; i <= asked; i++) Assert.True(Take(i));
        Assert.True(Take(0));
        Assert.False(Take(asked));
    }

    /// <summary>The whole way: two windows answer, the user types, and what looks like a reply but names no question is typed.</summary>
    [Fact]
    public async Task OnATerminal_TheProgramReadsOneReplyAndEveryKey()
    {
        var pty = new Pty();
        using var process = Terminal(pty);
        process.Pump.StallClock = new FakeTimeProvider(); // the window replies in time, however slow the test
        // A window has the question; with none there the daemon replies (TerminalQuestionsTests).
        await using var window = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(Stream.Null));
        process.AttachAndStartReading(window);
        await pty.SayAsync("\x1b[4;18H\x1b[6nasked");
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; DateTime.UtcNow < until; await Task.Delay(5))
            if (process.Preview()?.Contains("asked") == true) break;

        void Input(string s, AnswerName? answers = null) =>
            Assert.Null(process.WriteInput(Convert.ToBase64String(Encoding.Latin1.GetBytes(s)), fromUser: true, answers: answers));
        Input(Cursor, new AnswerName(0, Cursor, 0, "\x1b[R", 80, 24));
        Input("\x1b[6;18R", new AnswerName(0, "\x1b[6;18R", 0, "\x1b[R", 60, 24));
        Input("ls\r");
        Input(Cursor);

        Assert.Equal(Cursor + "ls\r" + Cursor, pty.Read);
    }

    [Fact]
    public void AReplyWhoseWriteFails_IsTakenFromTheNextWindow()
    {
        var pty = new Pty { Fails = true };
        using var process = Terminal(pty);
        process.AttachAndStartReading(null);
        var data = Convert.ToBase64String(Encoding.Latin1.GetBytes(Cursor));

        Assert.ThrowsAny<Exception>(() => process.WriteInput(data, fromUser: true, answers: new AnswerName(0, Cursor, 0)));
        pty.Fails = false;
        process.WriteInput(data, fromUser: true, answers: new AnswerName(0, Cursor, 0));
        process.WriteInput(data, fromUser: true, answers: new AnswerName(0, Cursor, 0));
        Assert.Equal(Cursor, pty.Read);
    }

    private static ManagedProcess Terminal(Pty pty) => new(new ProcessModel
    {
        Id = "p-answers", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash", Name = "bash",
        StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
    }, pty, onExited: null) { ProcessTable = () => [] };

    private sealed class Pty : IPtyConnection
    {
        private readonly Pipe _output = new();
        private readonly Input _input = new();
        public Pty() => ReaderStream = _output.Reader.AsStream();
        public bool Fails { get => _input.Fails; set => _input.Fails = value; }
        public async Task SayAsync(string s) => await _output.Writer.WriteAsync(Encoding.UTF8.GetBytes(s));
        public string Read => Encoding.Latin1.GetString(_input.ToArray());
        public Stream ReaderStream { get; }
        public Stream WriterStream => _input;
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() => _output.Writer.Complete();

        private sealed class Input : MemoryStream
        {
            public bool Fails;
            public override void Write(byte[] buffer, int offset, int count)
            {
                if (Fails) throw new IOException("the terminal took nothing");
                base.Write(buffer, offset, count);
            }
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (Fails) throw new IOException("the terminal took nothing");
                base.Write(buffer);
            }
        }
    }
}
