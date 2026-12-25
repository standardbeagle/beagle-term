using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>The parts of crash recovery that need no host: when a note is due, which notes are usable, and that a screen plus its replay is the screen.</summary>
public sealed class CrashNoteTests
{
    private static PtyOutputPump NewPump() => new("Process test", hasScreen: true, 80, 24, 1 << 20, 1024,
        new OutputNotificationFrame("process.output", "processId", "test"));

    private static void Feed(PtyOutputPump pump, string text, ref long at)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        at += bytes.Length;
        pump.Append(bytes, bytes.Length, at);
    }

    [Theory]
    [InlineData(null, 0L, false, true)]                                    // nothing written yet
    [InlineData(100L, 100L + CrashNotes.ScreenEveryBytes - 1, false, false)] // the host still has all of it
    [InlineData(100L, 100L + CrashNotes.ScreenEveryBytes, false, true)]
    [InlineData(100L, 101L, true, true)]                                   // a secret could be in the replay
    [InlineData(100L, 100L, true, false)]
    public void TheScreenIsDue_LongBeforeTheHostsRingWraps(long? written, long offset, bool secretsHeld, bool due) =>
        Assert.Equal(due, CrashNotes.ScreenDue(written, offset, secretsHeld));

    [Fact]
    public void ANoteOfAnotherFormat_OrNoNoteAtAll_IsNotUsed()
    {
        var process = new HandedProcess { Id = "p", SessionManagerId = "s", Pid = 1, MasterFd = -1, Command = "pwsh", Host = new HostTerminal("pipe", 1, 0) };
        var good = new CrashNote { DaemonInstanceId = "d", Process = process };
        Assert.Equal("p", CrashNote.Read(good.Write())?.Process?.Id);
        Assert.Null(CrashNote.Read((good with { Format = 2 }).Write()));
        Assert.Null(CrashNote.Read((good with { Process = process with { Host = null } }).Write()));
        Assert.Null(CrashNote.Read("{}"));
        Assert.Null(CrashNote.Read("not json"));
    }

    [Fact]
    public void AScreen_PlusTheOutputAfterIt_IsTheScreen_AndTellsNobodyTwice()
    {
        var pump = NewPump();
        long at = 0;
        Feed(pump, "\x1b[2J\x1b[Hfirst \x1b[31mred\x1b[0m line\r\n", ref at);
        var (screen, offset) = pump.CheckpointScreen()!.Value;
        Assert.Equal(at, offset);
        const string after = "second line\r\n\x1b]9;build done\x07\x1b[5;10Hplaced";
        Feed(pump, after, ref at);

        var recovered = NewPump();
        var told = 0;
        recovered.OscObserver = _ => told++;
        recovered.SeedScreenFromHandover(screen!);
        told = 0;
        recovered.SeedReplay(Encoding.UTF8.GetBytes(after));

        Assert.Equal(pump.SnapshotForHandover(), recovered.SnapshotForHandover());
        Assert.Equal(0, told);
        long next = at;
        Feed(recovered, "\x1b]9;another\x07", ref next);
        Assert.Equal(1, told);
    }

    /// <summary>
    /// Said over the last row of a full-screen program: a text longer than the row would go on in the next one and move the
    /// whole picture up. Live, and in the replay after a crash.
    /// </summary>
    [Theory]
    [InlineData(200, false)]
    [InlineData(30, false)]
    [InlineData(30, true)]
    [InlineData(12, false)]
    public void MissingOutput_OfAFullScreenProgram_IsSaidInTheLastRow_AndMovesNothing(int cols, bool replayed)
    {
        PtyOutputPump Pump() => new("Process test", hasScreen: true, cols, 5, 1 << 20, 1024, new OutputNotificationFrame("process.output", "processId", "test"));
        var pump = Pump();
        long at = 0;
        Feed(pump, "\x1b[?1049h\x1b[2J\x1b[1;1Htop\x1b[4;1Hfourth\x1b[5;1Hstatus\x1b[2;3H", ref at);
        if (replayed)
        {
            var (screen, _) = pump.CheckpointScreen()!.Value;
            pump = Pump();
            pump.SeedScreenFromHandover(screen!);
            pump.SeedReplay("here"u8, lost: 5000);
        }
        else
        {
            pump.OutputMissing(5000);
            Feed(pump, "here", ref at);
        }

        var rows = pump.TryScreenViewport()!.Lines.Select(l => l.TrimEnd()).ToArray();
        Assert.Equal(["top", "  here", "", "fourth"], rows[..4]);
        Assert.StartsWith("[earlier out", rows[4]);
        Assert.DoesNotContain("status", rows[4]);
    }

    /// <summary>The program's own region, origin mode and saved cursor are not touched by it.</summary>
    [Fact]
    public void MissingOutput_OfAFullScreenProgram_LeavesItsRegionAndSavedCursorAlone()
    {
        var pump = NewPump();
        long at = 0;
        Feed(pump, "\x1b[?1049h\x1b[2J\x1b[20;1Hrow 20\x1b[24;1Hrow 24\x1b[2;4H\u001b7\x1b[1;20r\x1b[?6h\x1b[8;6H\x1b(0", ref at);
        pump.OutputMissing(5000);
        Feed(pump, "here\x1b[20;8Hregion\u001b8saved", ref at);

        var rows = pump.TryScreenViewport()!.Lines.Select(l => l.TrimEnd()).ToArray();
        Assert.Equal("   saved", rows[1]);
        Assert.Equal("     here", rows[7]);
        Assert.Equal("row 20 region", rows[19]);
        Assert.StartsWith("[earlier output is missing", rows[23]);
    }

    [Fact]
    public void MissingOutput_IsSaidInTheReplay_AsItIsLive()
    {
        var live = NewPump();
        long at = 0;
        Feed(live, "before", ref at);
        live.OutputMissing(5000);
        Feed(live, "after", ref at);

        var recovered = NewPump();
        recovered.SeedReplay("before"u8);
        recovered.SeedReplay("after"u8, lost: 5000);

        Assert.Equal(live.SnapshotForHandover(), recovered.SnapshotForHandover());
        Assert.Contains(live.TryScreenViewport()!.Lines, l => l.Contains("earlier output is missing: 4 KB could not be kept", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAdoptedTerminal_WithNoOutputSince_IsNotedAtTheOffsetItWasAdoptedFrom()
    {
        var pump = NewPump();
        pump.StreamResumesAt(5000);
        Assert.Equal(5000, pump.CheckpointScreen()!.Value.Offset);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(1_048_577L)]
    [InlineData(long.MaxValue)]
    public void AStreamMark_KeepsItsOffset_AndIsAChunkOfNoBytesToWhoeverReadsTheTranscript(long offset)
    {
        var mark = PipeStreamMark.Of(offset);
        Assert.True(PipeStreamMark.TryRead(mark, out var read));
        Assert.Equal(offset, read);
        Assert.Empty(Convert.FromBase64String(mark));
    }

    [Fact]
    public void ATranscript_EndsAtItsLastMark_AndIsReadBehindThePlaceOfTheNote()
    {
        string[] lines = ["YQ==", PipeStreamMark.Of(1), "Yg==", PipeStreamMark.Of(3), "Yw=="];
        Assert.Equal((4, 3L), PipeStreamMark.End(lines));
        Assert.Null(PipeStreamMark.End(["YQ=="]));
        Assert.Null(PipeStreamMark.End([]));
        Assert.Equal((2, true), PipeStreamMark.Behind(lines, 1));
        Assert.Equal((4, true), PipeStreamMark.Behind(lines, 3));
        // Inside the second chunk: what is behind that chunk, and not exactly there.
        Assert.Equal((4, false), PipeStreamMark.Behind(lines, 2));
        Assert.False(PipeStreamMark.Is("YQ=="));
        Assert.False(PipeStreamMark.Is(""));
    }

    [Fact]
    public void AMarkOfZero_BeginsAnotherStream_WhoseOffsetsAreItsOwn()
    {
        string[] lines = ["YQ==", PipeStreamMark.Of(9), PipeStreamMark.Of(0), "Yg==", PipeStreamMark.Of(4)];
        Assert.Equal((5, 4L), PipeStreamMark.End(lines));
        Assert.Equal((3, true), PipeStreamMark.Behind(lines, 0));
        Assert.Equal((3, 0L), PipeStreamMark.End(lines[..3]));
    }

    [Fact]
    public void AChatsNote_IsNoneToABuildThatWouldTakeItForATerminal()
    {
        var process = new HandedProcess
        {
            Id = "p", SessionManagerId = "s", Pid = 1, MasterFd = -1, Command = "claude", Host = new HostTerminal("pipe", 1, 0),
            PipeState = new HandedPipeState { TranscriptBound = true },
        };
        var note = new CrashNote { DaemonInstanceId = "d", Format = CrashNote.PipeFormat, Process = process };
        Assert.True(CrashNote.Read(note.Write())?.Process?.PipeState?.TranscriptBound);
        Assert.Null(CrashNote.Read((note with { Format = CrashNote.CurrentFormat }).Write()));
        Assert.NotEqual(CrashNote.CurrentFormat, CrashNote.PipeFormat);
    }

    [Fact]
    public void APipesCheckpoint_IsWhereItsStreamStands_AndAScreenHasNone()
    {
        var pump = new PtyOutputPump("Process test", hasScreen: false, 80, 24, 1 << 20, 1024,
            new OutputNotificationFrame("process.output", "processId", "test"));
        long at = 0;
        Feed(pump, "one\n", ref at);
        var now = pump.CheckpointPipe()!.Value;
        Assert.Equal(at, now.Offset);
        Assert.Equal(1, now.Counts.NextSeq);
        Assert.Empty(now.Counts.Chunks);
        Assert.Null(NewPump().CheckpointPipe());
    }
}
