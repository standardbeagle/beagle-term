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

    [Fact]
    public void AnAdoptedTerminal_WithNoOutputSince_IsNotedAtTheOffsetItWasAdoptedFrom()
    {
        var pump = NewPump();
        pump.StreamResumesAt(5000);
        Assert.Equal(5000, pump.CheckpointScreen()!.Value.Offset);
    }
}
