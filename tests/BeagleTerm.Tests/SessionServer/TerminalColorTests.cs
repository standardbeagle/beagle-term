using System.Text;
using XTerm;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// OSC 4 / 10 / 11 / 12 were parsed and dropped, and 104 / 110-112 reset nothing. A program that
/// changed the palette was therefore invisible to a screen snapshot: a reattach repainted the right
/// cells in the wrong colours, and a colour query always answered white-on-black.
/// </summary>
public class TerminalColorTests
{
    private const string Esc = "\u001b";
    private const string Bel = "\u0007";

    private static XTermTerminal Feed(string input, List<string>? replies = null)
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 0 });
        t.Resize(20, 3);
        if (replies is not null)
            t.DataReceived += (_, e) => replies.Add(e.Data);
        new TerminalByteFeed(t).Write(Encoding.UTF8.GetBytes(input));
        return t;
    }

    [Fact]
    public void Osc4_StoresPaletteEntries_IncludingSeveralInOneSequence()
    {
        var t = Feed($"{Esc}]4;1;rgb:ff/00/00;2;#00ff00{Bel}");
        Assert.Equal(0xFF0000, t.PaletteOverrides[1]);
        Assert.Equal(0x00FF00, t.PaletteOverrides[2]);
    }

    [Theory]
    [InlineData("rgb:f/0/0", 0xFF0000)]
    [InlineData("rgb:ffff/0000/0000", 0xFF0000)]
    [InlineData("rgb:80/80/80", 0x808080)]
    [InlineData("#102030", 0x102030)]
    public void ColorSpecs_ScaleToEightBits(string spec, int expected)
    {
        Assert.True(InputHandlerSpec(spec, out var rgb));
        Assert.Equal(expected, rgb);
    }

    [Theory]
    [InlineData("rgb:zz/00/00")]
    [InlineData("rgb:ff/00")]
    [InlineData("rgb:fffff/00/00")]
    [InlineData("#12345")]
    [InlineData("red")]
    public void MalformedColorSpecs_AreRejected_NotGuessed(string spec)
    {
        Assert.False(InputHandlerSpec(spec, out _));
    }

    [Fact]
    public void Osc4_OutOfRangeIndexOrBadSpec_ChangesNothing()
    {
        var t = Feed($"{Esc}]4;999;rgb:ff/00/00{Bel}{Esc}]4;3;nonsense{Bel}");
        Assert.Empty(t.PaletteOverrides);
    }

    [Fact]
    public void Osc4_Query_AnswersForAnEntryTheProgramChanged_AndStaysSilentOtherwise()
    {
        var replies = new List<string>();
        Feed($"{Esc}]4;5;rgb:12/34/56{Bel}{Esc}]4;5;?{Bel}{Esc}]4;6;?{Bel}", replies);
        Assert.Equal(new[] { $"{Esc}]4;5;rgb:12/34/56{Bel}" }, replies);
    }

    [Fact]
    public void DefaultColors_AreStored_AndAQueryAnswersWithThem()
    {
        var replies = new List<string>();
        var t = Feed($"{Esc}]10;#112233{Bel}{Esc}]11;#445566{Bel}{Esc}]12;#778899{Bel}"
                     + $"{Esc}]10;?{Bel}{Esc}]11;?{Bel}{Esc}]12;?{Bel}", replies);
        Assert.Equal(0x112233, t.ForegroundOverride);
        Assert.Equal(0x445566, t.BackgroundOverride);
        Assert.Equal(0x778899, t.CursorColorOverride);
        Assert.Equal(
            new[]
            {
                $"{Esc}]10;rgb:11/22/33{Bel}", $"{Esc}]11;rgb:44/55/66{Bel}", $"{Esc}]12;rgb:77/88/99{Bel}",
            },
            replies);
    }

    [Fact]
    public void DefaultColorQuery_WithNothingSet_KeepsTheHistoricalAnswer()
    {
        var replies = new List<string>();
        Feed($"{Esc}]10;?{Bel}{Esc}]11;?{Bel}", replies);
        Assert.Equal(new[] { $"{Esc}]10;rgb:ff/ff/ff{Bel}", $"{Esc}]11;rgb:00/00/00{Bel}" }, replies);
    }

    [Fact]
    public void Osc104_ResetsNamedEntries_OrAllWhenBare()
    {
        var some = Feed($"{Esc}]4;1;#ff0000;2;#00ff00;3;#0000ff{Bel}{Esc}]104;1;3{Bel}");
        Assert.Equal(new[] { 2 }, some.PaletteOverrides.Keys.ToArray());

        var all = Feed($"{Esc}]4;1;#ff0000;2;#00ff00{Bel}{Esc}]104{Bel}");
        Assert.Empty(all.PaletteOverrides);
    }

    [Fact]
    public void Osc110To112_ResetOnlyTheirOwnColor()
    {
        var t = Feed($"{Esc}]10;#010101{Bel}{Esc}]11;#020202{Bel}{Esc}]12;#030303{Bel}{Esc}]111{Bel}");
        Assert.Equal(0x010101, t.ForegroundOverride);
        Assert.Null(t.BackgroundOverride);
        Assert.Equal(0x030303, t.CursorColorOverride);

        Feed($"{Esc}]110{Bel}"); // separate terminal: must not throw on a bare reset with nothing set
    }

    [Fact]
    public void FullReset_ClearsEveryOverride()
    {
        var t = Feed($"{Esc}]4;1;#ff0000{Bel}{Esc}]11;#020202{Bel}");
        t.Reset();
        Assert.Empty(t.PaletteOverrides);
        Assert.Null(t.BackgroundOverride);
    }

    [Fact]
    public void Snapshot_CarriesTheChanges_SoAReattachKeepsThem()
    {
        var t = Feed($"{Esc}]4;1;#ff0000{Bel}{Esc}]11;#020202{Bel}hi");
        var snapshot = TerminalSerializer.Serialize(t);

        Assert.Contains($"{Esc}]4;1;rgb:ff/00/00{Bel}", snapshot);
        Assert.Contains($"{Esc}]11;rgb:02/02/02{Bel}", snapshot);

        // And it round-trips: feeding the snapshot to a fresh terminal reproduces the state.
        var fresh = Feed(snapshot);
        Assert.Equal(0xFF0000, fresh.PaletteOverrides[1]);
        Assert.Equal(0x020202, fresh.BackgroundOverride);
    }

    [Fact]
    public void Snapshot_WithNoChanges_EmitsNoColorSequences()
    {
        var snapshot = TerminalSerializer.Serialize(Feed("plain"));
        Assert.DoesNotContain($"{Esc}]4;", snapshot);
        Assert.DoesNotContain($"{Esc}]11;", snapshot);
    }

    [Fact]
    public void Snapshot_CanOmitColors()
    {
        var t = Feed($"{Esc}]4;1;#ff0000{Bel}");
        var snapshot = TerminalSerializer.Serialize(t, new TerminalSerializeOptions { IncludeColors = false });
        Assert.DoesNotContain($"{Esc}]4;", snapshot);
    }

    private static bool InputHandlerSpec(string spec, out int rgb) =>
        XTerm.InputHandler.TryParseColorSpec(spec, out rgb);
}
