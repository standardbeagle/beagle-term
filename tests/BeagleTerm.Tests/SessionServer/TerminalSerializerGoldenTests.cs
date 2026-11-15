using System.Text;
using XTerm;
using XTerm.Options;
using Xunit;
using XTermTerminal = XTerm.Terminal;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A snapshot of a screen that holds every kind of cell content the emulator stores differently —
/// ASCII, box drawing, block elements, braille, CJK wide characters, combining marks, an OSC 8
/// link (one that wraps across rows, and one that scrolled into scrollback) — serialized to the
/// exact bytes it serialized to before the cell layout changed (hyperlinks moved out of the cell
/// into a per-line table, shared content strings, the width packed with the code point).
/// </summary>
/// <remarks>
/// The expected string was captured from the emulator BEFORE that change, so this test is the
/// proof that the memory work changed how a screen is stored and not what it says. If a deliberate
/// serializer change moves it, re-capture it from the code before your change, never after.
/// </remarks>
public class TerminalSerializerGoldenTests
{
    private const string Esc = "\x1b";

    private static XTermTerminal BuildMixedScreen()
    {
        var t = new XTermTerminal(new TerminalOptions { Scrollback = 10 });
        t.Resize(20, 4);
        var feed = new TerminalByteFeed(t);
        void W(string s) => feed.Write(Encoding.UTF8.GetBytes(s));

        // Line 0 scrolls into scrollback with its link.
        W(Esc + "]8;;https://example.test/old" + Esc + "\\old-link" + Esc + "]8;;" + Esc + "\\ gone\r\n");
        W(Esc + "[1;34m┌──┐" + Esc + "[0m ⠋⠙ 中文 é\r\n");
        W(Esc + "[38;5;208m│█░▒│" + Esc + "[0m 한국 ạ̈ ⣿\r\n");
        // A link that wraps past the right margin onto the next row.
        W("see " + Esc + "]8;;https://example.test/wrap" + Esc + "\\abcdefghijklmnopqrstuvwxyz" + Esc + "]8;;" + Esc + "\\ ok\r\n");
        W(Esc + "[7m╔═╗" + Esc + "[0m “quoted” — ok…");
        return t;
    }

    [Fact]
    public void MixedScreen_SerializesToTheBytesItDidBeforeTheCellLayoutChange()
    {
        var t = BuildMixedScreen();
        var actual = TerminalSerializer.Serialize(t, new TerminalSerializeOptions { ScrollbackLines = 10 });

        // On a mismatch, the actual output as a C# literal: the escape sequences are unreadable in
        // an assertion message.
        Assert.True(Expected == actual, $"serialized screen changed; actual:\n{Escape(actual)}");
    }

    /// <summary>Captured from the emulator before the change (see the class remarks).</summary>
    private const string Expected =
        "\u001B[0m\u001B]8;;https://example.test/old\u001B\\old-link\u001B]8;;\u001B\\ gone\u000D\u000A" +
        "\u001B[0;1;34m┌──┐\u001B[0m ⠋⠙ 中文 é\u000D\u000A" +
        "\u001B[0;38;5;208m│█░▒│\u001B[0m 한국 ạ̈ ⣿\u000D\u000A" +
        "see \u001B]8;;https://example.test/wrap\u001B\\abcdefghijklmnopqrstuvwxyz\u001B]8;;\u001B\\ ok\u000D\u000A" +
        "\u001B[0;7m╔═╗\u001B[0m “quoted” — ok…\u001B[4;19H\u001B[?25h";

    private static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (c == '\\') sb.Append("\\\\");
            else if (c == '"') sb.Append("\\\"");
            else if (c < 0x20 || c > 0x7E) sb.Append("\\u").Append(((int)c).ToString("X4"));
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
