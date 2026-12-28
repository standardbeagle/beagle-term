using System.Security.Cryptography;
using System.Text;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The one redaction of process tokens (<c>ProcessTokens.Redaction.cs</c>): live tokens are replaced
/// wherever output enters the daemon (a PTY/pipe stream, a runspace's strings) and wherever a screen's
/// rows are read out; a token-shaped string that is not live is left alone. Process ids are unique per
/// test because <see cref="ProcessTokens"/> is process-wide.
/// </summary>
public class ProcessTokenRedactionTests
{
    /// <summary>A live token for the test's own process id, revoked on dispose.</summary>
    private sealed class Live : IDisposable
    {
        public readonly string ProcessId = "redact-" + Guid.NewGuid().ToString("N");
        public readonly string Token;
        public Live() => Token = ProcessTokens.Issue(ProcessId);
        public void Dispose() => ProcessTokens.Revoke(ProcessId);
    }

    /// <summary>A string of a token's shape that was never issued.</summary>
    private static string Shaped() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ---- the strings form ---------------------------------------------------------------------------------

    [Fact]
    public void ALiveToken_IsReplaced_AnywhereInARun_AndEveryTime()
    {
        using var a = new Live();
        using var b = new Live();
        Assert.Equal($"T={ProcessTokens.Placeholder}\n", ProcessTokens.Redact($"T={a.Token}\n"));
        // Glued to other token characters (base64url has '_' and '-'): still found.
        Assert.Equal($"x_{ProcessTokens.Placeholder}_y {ProcessTokens.Placeholder}{ProcessTokens.Placeholder}",
            ProcessTokens.Redact($"x_{a.Token}_y {b.Token}{a.Token}"));
        Assert.True(ProcessTokens.ContainsLive($"env: {b.Token}"));
    }

    [Fact]
    public void ARevokedOrUnknownTokenShapedString_IsLeftAlone_AsTheSameInstance()
    {
        var revoked = new Live();
        var token = revoked.Token;
        revoked.Dispose();
        using var _ = new Live();

        foreach (var text in new[] { $"T={token}", $"key {Shaped()} and {Shaped()}", "short", "" })
        {
            Assert.Same(text, ProcessTokens.Redact(text));
            Assert.False(ProcessTokens.ContainsLive(text));
        }
    }

    [Fact]
    public void RunspaceOutput_ObjectsAndHistory_AreRedacted_AndCleanObjectsAreNotCopied()
    {
        using var live = new Live();
        Assert.Equal($"echo {ProcessTokens.Placeholder}", SecretText.Redact(RedactionSet.Empty, $"echo {live.Token}"));
        // A command line holding a token is not written to the history file (SessionManagerInstance).
        Assert.True(SecretText.ContainsHeldValue(RedactionSet.Empty, $"curl -H 'x: {live.Token}'"));

        var dirty = Obj("env", new Dictionary<string, object?>
        {
            ["Name"] = "BEAGLE_PROCESS_TOKEN",
            ["Nested"] = new Dictionary<string, object?> { ["Value"] = new List<object?> { live.Token } },
        });
        var redacted = SecretText.Redact(RedactionSet.Empty, dirty);
        Assert.NotSame(dirty, redacted);
        var nested = (Dictionary<string, object?>)redacted.Properties["Nested"]!;
        Assert.Equal(ProcessTokens.Placeholder, ((List<object?>)nested["Value"]!)[0]);

        var clean = Obj("file", new Dictionary<string, object?> { ["Name"] = "readme.md", ["Hash"] = Shaped() });
        Assert.Same(clean, SecretText.Redact(RedactionSet.Empty, clean));
    }

    private static ObjectData Obj(string name, Dictionary<string, object?> properties) => new()
    {
        Id = Guid.NewGuid().ToString("N"), TypeName = "T", DisplayName = name, Kind = ObjectKind.Generic,
        Properties = properties, ColumnValues = [name],
    };

    // ---- the stream form: where a PTY's or pipe's bytes enter ----------------------------------------------

    /// <summary>Every split of a token across two reads; at most the 3 characters too short to hold may show.</summary>
    [Fact]
    public void AStream_NeverReleasesAToken_SplitAnywhere()
    {
        using var live = new Live();
        var line = $"BEAGLE_PROCESS_TOKEN={live.Token}\n";
        for (var split = 1; split < line.Length; split++)
        {
            var redactor = new SecretRedactor();
            var output = new List<byte>();
            output.AddRange(redactor.Process(RedactionSet.Empty, Encoding.UTF8.GetBytes(line[..split])).ToArray());
            output.AddRange(redactor.Process(RedactionSet.Empty, Encoding.UTF8.GetBytes(line[split..])).ToArray());
            output.AddRange(redactor.Flush(RedactionSet.Empty));
            var text = Encoding.UTF8.GetString(output.ToArray());

            Assert.Contains(ProcessTokens.Placeholder, text);
            Assert.DoesNotContain(live.Token[3..], text, StringComparison.Ordinal);
            Assert.EndsWith("\n", text);
        }
    }

    [Fact]
    public void AStream_ReleasesAHeldStart_ThatNeverBecameAToken_Unchanged()
    {
        using var live = new Live();
        var redactor = new SecretRedactor();
        var start = "x " + live.Token[..10];
        // Held: it could be the start of a live token.
        Assert.Equal("x ", Encoding.UTF8.GetString(redactor.Process(RedactionSet.Empty, Encoding.UTF8.GetBytes(start)).ToArray()));
        Assert.True(redactor.HasHeld);
        // No next read came: released as it was.
        Assert.Equal(live.Token[..10], Encoding.UTF8.GetString(redactor.Flush(RedactionSet.Empty)));

        // An ordinary word at the end of a read is not held.
        var plain = new SecretRedactor();
        Assert.Equal("hello", Encoding.UTF8.GetString(plain.Process(RedactionSet.Empty, "hello"u8).ToArray()));
        Assert.False(plain.HasHeld);
    }

    /// <summary>What is held back is not on the screen yet, so the line there is not the line the cursor is in.</summary>
    [Fact]
    public void WhileAStartIsHeld_TheScreensInputLineIsNotKnown()
    {
        using var live = new Live();
        var pump = new PtyOutputPump("t", hasScreen: true, 80, 24, DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks,
            new OutputNotificationFrame("process.output", "processId", "t"));
        void Says(string text) => pump.Append(Encoding.UTF8.GetBytes(text), text.Length);

        Says("user@host:~$ ");
        Assert.StartsWith("user@host:~$", pump.TryInputLine().Line);
        Says(live.Token[..10]);
        Assert.Null(pump.TryInputLine().Line);
        Says("? ");
        Assert.StartsWith("user@host:~$ " + live.Token[..10] + "?", pump.TryInputLine().Line);
    }

    // ---- the screen form: where a screen's rows are read out -------------------------------------------------

    [Fact]
    public void ScreenReads_MaskAToken_DrawnInPieces_OrWrappedAcrossRows_KeepingColumns()
    {
        using var live = new Live();
        var screen = new PtyScreen("redact-screen", cols: 20, rows: 6);
        // Fed straight to the screen, as the stream redactor cannot see it whole: a colour change in the
        // middle, and 20 columns, so it wraps across three rows.
        screen.Feed(Encoding.UTF8.GetBytes($"$ \u001b[1m{live.Token[..5]}\u001b[0m{live.Token[5..]} ok\r\n"));

        var viewport = screen.TryViewport()!;
        var all = string.Join("\n", viewport.Lines);
        Assert.DoesNotContain(live.Token[..8], all, StringComparison.Ordinal);
        Assert.DoesNotContain(live.Token[^8..], all, StringComparison.Ordinal);
        Assert.Equal("$ [beagle-process-to", viewport.Lines[0]);
        // The mask is the token's width, so what followed it keeps its column.
        Assert.Equal("ken]", viewport.Lines[1].TrimEnd());
        Assert.Equal("      ok", viewport.Lines[2]);
        // A masked row carries no styles: a run that kept half a token would leak that half.
        Assert.Single(viewport.Runs[0]);
        Assert.Equal(viewport.Lines[0], viewport.Runs[0][0].Text);

        var tail = screen.TryTailText(10, 4000)!;
        Assert.DoesNotContain(live.Token[..8], tail, StringComparison.Ordinal);
        Assert.Contains(ProcessTokens.Placeholder[..10], tail, StringComparison.Ordinal);
        Assert.DoesNotContain(live.Token[..8], string.Join("\n", screen.TryWatchFrame(styles: true)!.Lines), StringComparison.Ordinal);
        Assert.DoesNotContain(live.Token[^8..], screen.TryCursorLine() ?? "", StringComparison.Ordinal);
    }

    /// <summary>A deleted wide character can leave its second half in the first cell of a row: that cell is no text between a token's halves.</summary>
    [Fact]
    public void ScreenReads_MaskAWrappedToken_AfterAWideCharacterBeforeItsRestIsDeleted()
    {
        using var live = new Live();
        var screen = new PtyScreen("redact-screen-wide", cols: 40, rows: 6);
        screen.Feed(Encoding.UTF8.GetBytes($"{live.Token[..40]}\u597d{live.Token[40..]}\u001b[2;1H\u001b[P"));

        var rows = screen.TryViewport()!.Lines;
        Assert.DoesNotContain(live.Token[..8], string.Join("\n", rows), StringComparison.Ordinal);
        Assert.DoesNotContain(live.Token[32..40], string.Join("\n", rows), StringComparison.Ordinal);
    }

    /// <summary>
    /// Line feeds through a wrapped token end the wrap marks of its rows, and the token still stands there; made narrower or
    /// wider, each row is then split by itself.
    /// </summary>
    [Theory]
    [InlineData(20)]
    [InlineData(12)]
    [InlineData(30)]
    public void ScreenReads_MaskAWrappedToken_AfterLineFeedsThroughItsRows(int cols)
    {
        using var live = new Live();
        var screen = new PtyScreen("redact-screen-feeds", cols: 20, rows: 6);
        screen.Feed(Encoding.UTF8.GetBytes($"$ \u001b[1m{live.Token[..5]}\u001b[0m{live.Token[5..]}\u001b[2A\n\n"));
        screen.Resize(cols, 6);

        var all = string.Join("\n", screen.TryViewport()!.Lines) + "\n" + screen.TryTailText(10, 4000) + "\n" + screen.TryCursorLine();
        Assert.DoesNotContain(live.Token[..8], all, StringComparison.Ordinal);
        Assert.DoesNotContain(live.Token[20..26], all, StringComparison.Ordinal);
        Assert.DoesNotContain(live.Token[^4..], all, StringComparison.Ordinal);
        foreach (var row in screen.TryViewport()!.Lines)
            Assert.False(row.Length >= 5 && live.Token.Contains(row, StringComparison.Ordinal), "a row still shows a piece of the token");
    }

    [Theory]
    [InlineData(40, 1, new[] { 30 })]
    [InlineData(40, 1, new[] { 34, 20 })]
    [InlineData(80, 1, new[] { 30, 80 })]
    [InlineData(80, 1, new[] { 35, 80, 20 })]
    [InlineData(80, 1, new[] { 30, 80, 60 })]
    [InlineData(80, 60, new[] { 70 })]
    public void ScreenReads_OfAFullScreenView_AreTheSame_InANarrowerPane(int cols, int at, int[] widths)
    {
        using var live = new Live();
        var screen = new PtyScreen("redact-screen-narrow", cols, rows: 6);
        screen.Feed(Encoding.UTF8.GetBytes($"\u001b[?1049h\u001b[2;{at}H{live.Token}"));
        foreach (var width in widths) screen.Resize(width, 6);

        var viewport = screen.TryViewport()!;
        var all = string.Join("\n", viewport.Lines) + "\n" + screen.TryTailText(10, 4000)
            + "\n" + string.Concat(viewport.Runs.SelectMany(r => r).Select(r => r.Text));
        Assert.Contains(ProcessTokens.Placeholder[..10], all, StringComparison.Ordinal);
        for (var i = 0; i + 6 <= live.Token.Length; i++)
            Assert.DoesNotContain(live.Token.Substring(i, 6), all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", 30, "\u001b[H{0}", 20)]
    [InlineData("{0}", 30, "\u001b[1;5H", 80, "\u001b[1;71Hx")]
    [InlineData("{0}", 30, "\u001b[1;5H", 80, "\u001b[1;71Hx", 25)]
    [InlineData("", 30, 40, "\u001b[1;30H{0}", 35)]
    [InlineData("", 30, 40, "\u001b[1;32H{0}", 35)]
    [InlineData("\u001b[1;34H\u597d\u597d", 30, 80, "\u001b[1;38H{0}", 75)]
    public void ScreenReads_OfARowDrawnOnBetweenTwoWidths_AreTheSame(string first, params object[] steps)
    {
        using var live = new Live();
        var screen = new PtyScreen("redact-screen-anew", cols: 80, rows: 6);
        void Draw(string text) => screen.Feed(Encoding.UTF8.GetBytes(text.Replace("{0}", live.Token)));
        Draw("\u001b[?1049h" + new string('x', 80) + "\u001b[H" + (first.Length > 0 ? "\u001b[2K" : "") + first);
        foreach (var step in steps)
            if (step is int width) screen.Resize(width, 6);
            else Draw((string)step);

        var all = string.Join("\n", screen.TryViewport()!.Lines);
        Assert.Contains(ProcessTokens.Placeholder[..4], all, StringComparison.Ordinal);
        for (var i = 0; i + 6 <= live.Token.Length; i++)
            Assert.DoesNotContain(live.Token.Substring(i, 6), all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\u001b[2J")]
    [InlineData("\u001b[1;4H\u001b[K")]
    [InlineData("\u001b[1;30Hy")]
    public void ACutRow_IsKept_UntilItIsDrawnAnewUpToTheCut(string output)
    {
        var terminal = new XTerm.Terminal(new XTerm.Options.TerminalOptions { Cols = 80, Rows = 6 });
        terminal.Write("\u001b[?1049habc" + new string('x', 60));
        terminal.Resize(30, 6);
        terminal.Write("\u001b[1;5Hz");
        Assert.Equal("abcxz" + new string('x', 58), terminal.Buffer.GetLine(terminal.Buffer.YBase)!.WholeText());
        terminal.Write(output);
        Assert.False(terminal.Buffer.GetLine(terminal.Buffer.YBase)!.IsCut);
    }

    [Fact]
    public void ScreenReads_MaskAToken_DrawnSecondHalfFirst()
    {
        using var live = new Live();
        var screen = new PtyScreen("redact-screen-moves", cols: 80, rows: 4);
        // Cursor moves: the second half is drawn first, so no read ever carries the token in one piece.
        screen.Feed(Encoding.UTF8.GetBytes($"\u001b[2;30H{live.Token[20..]}\u001b[2;10H{live.Token[..20]}\r\n"));
        var row = screen.TryViewportText()!.Value.Lines[1];
        Assert.Equal(new string(' ', 9) + ProcessTokens.Placeholder, row);
    }

    [Fact]
    public void ScreenReads_LeaveATokenShapedString_ThatIsNotLive_AsItIs()
    {
        using var _ = new Live();
        var shaped = Shaped();
        var screen = new PtyScreen("redact-screen-unknown", cols: 80, rows: 4);
        screen.Feed(Encoding.UTF8.GetBytes($"sha {shaped}\r\n"));
        Assert.Equal($"sha {shaped}", screen.TryViewportText()!.Value.Lines[0]);
    }

    // ---- cost ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The scan's cost is linear in the text and does not grow with the number of live tokens: on a large
    /// screen of ordinary output it looks at a small fraction of the characters, the same number with one
    /// token live as with two hundred. Counted, not timed, so it holds under any load.
    /// </summary>
    [Fact]
    public void TheScan_IsLinear_AndIndependentOfHowManyTokensAreLive()
    {
        var rows = new StringBuilder();
        for (var i = 0; i < 2000; i++)
            rows.Append($"drwxr-xr-x 2 user user 4096 Dec  4 16:51 src/BeagleTerm.SessionServer/file_{i:D4}.cs ")
                .Append("a3f9c2e1b7d04f6a8e2c9b1d7f3a5e0c4b6d8f2a ").Append("plain words of output\n");
        var text = rows.ToString();

        using var one = new Live();
        ProcessTokens.ScanProbesForTest = 0;
        Assert.Same(text, ProcessTokens.Redact(text));
        var withOne = ProcessTokens.ScanProbesForTest;

        var many = Enumerable.Range(0, 200).Select(_ => new Live()).ToList();
        try
        {
            ProcessTokens.ScanProbesForTest = 0;
            Assert.Same(text, ProcessTokens.Redact(text));
            Assert.Equal(withOne, ProcessTokens.ScanProbesForTest);
        }
        finally
        {
            foreach (var l in many) l.Dispose();
        }
        Assert.InRange(withOne, 1, text.Length / 8);
    }
}
