using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ScreenErase;

/// <summary>
/// An erase fills with the background colour only (BCE). It used to fill with the whole current
/// rendition, so a TUI that erased while underlined left underlined blanks, and the snapshot a
/// tab switch repaints from showed them everywhere the live terminal showed none.
///
/// Trailing blanks are trimmed from a snapshot, so each case puts a plain character AFTER the
/// erased cells: the blanks before it are what the snapshot has to reproduce.
/// </summary>
public class PtyScreenEraseAttributeTests
{
    private const string Reset = "\u001b[0m";

    private static string Serialize(string output)
    {
        var screen = new PtyScreen("erase-test", 20, 4);
        screen.Feed(Encoding.UTF8.GetBytes(output));
        return Encoding.UTF8.GetString(Convert.FromBase64String(screen.TrySerialize()!));
    }

    private static bool HasUnderline(string snapshot) => Regex.IsMatch(snapshot, @"\u001b\[0(;\d+)*;4(;|m)");

    [Theory]
    [InlineData("\u001b[4m\u001b[2K")]                 // erase line
    [InlineData("\u001b[4m\u001b[1;15H\u001b[1K")]     // erase to start of line
    [InlineData("\u001b[4m\u001b[1;2H\u001b[10X")]     // erase characters
    [InlineData("\u001b[4m\u001b[1;2H\u001b[8@")]      // insert blanks
    public void Erase_DoesNotCarryUnderlineIntoBlankCells(string erase)
    {
        var snapshot = Serialize("abcdefghijklmnopqrst" + "\u001b[1;1H" + erase + Reset + "\u001b[1;18Hz");

        Assert.False(HasUnderline(snapshot), snapshot.Replace("\u001b", "ESC"));
    }

    [Fact]
    public void ScrollingBlankLines_DoNotCarryUnderline()
    {
        // A line feed at the bottom row scrolls in a fresh blank line.
        var snapshot = Serialize("\u001b[4m\u001b[4;1H\r\n\r\n" + Reset + "\u001b[4;18Hz");

        Assert.False(HasUnderline(snapshot), snapshot.Replace("\u001b", "ESC"));
    }

    [Fact]
    public void Erase_KeepsTheBackgroundColour()
    {
        var snapshot = Serialize("\u001b[44m\u001b[2K" + Reset + "\u001b[1;10Hy");

        Assert.Contains(";44", snapshot);
    }
}
