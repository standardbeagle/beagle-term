namespace BeagleTerm.SessionServer;

/// <summary>
/// A PTY's screen as the server sees it: a terminal emulator fed from the same bytes the client
/// receives, so the daemon can answer "what does this look like now" without a client attached.
///
/// <para>
/// This is the tmux model. A byte ring can only answer "what went past", which is the wrong
/// question for a reattach: replay costs time proportional to history, can begin mid-escape-
/// sequence once the ring evicts its head, and for a full-screen program the history is thousands
/// of redraws of which only the last matters. A screen answers the right question in screen-sized
/// output.
/// </para>
/// <para>
/// Shared by both PTY id-spaces — <c>ManagedSession</c> (<c>session.*</c>) and
/// <c>ManagedProcess</c> (<c>process.*</c>) — so the two cannot drift into different answers for
/// the same contract, which is exactly what happened when only one of them had an emulator.
/// </para>
/// <para>
/// <b>Not thread-safe.</b> The owner serializes access under the same lock that guards its output
/// buffer, so a snapshot taken during an attach cannot observe a half-applied chunk. Every method
/// here assumes that lock is already held.
/// </para>
/// </summary>
internal sealed class PtyScreen
{
    /// <summary>
    /// Scrollback retained per PTY, in lines.
    ///
    /// <para>
    /// Costs memory per SESSION, so it is deliberately modest: a cell carries content, width,
    /// attributes and a hyperlink reference, and a user can leave many terminals detached. The
    /// visible screen is always retained in full; this only bounds how far back a reattached
    /// client can scroll. Env-tunable for anyone trading memory for history.
    /// </para>
    /// </summary>
    internal static readonly int ScrollbackLines =
        int.TryParse(Environment.GetEnvironmentVariable("BEAGLE_SCREEN_SCROLLBACK"), out var v) && v >= 0
            ? v
            : 500;

    private readonly XTerm.Terminal _terminal;
    private readonly XTerm.TerminalByteFeed _feed;
    private readonly string _ownerId;

    /// <param name="ownerId">Session or process id, used only to attribute log lines.</param>
    public PtyScreen(string ownerId, int cols, int rows)
    {
        _ownerId = ownerId;
        _terminal = new XTerm.Terminal(new XTerm.Options.TerminalOptions
        {
            Scrollback = ScrollbackLines,
        });
        // The RPC boundary rejects out-of-range geometry; this is the backstop for any path that
        // reaches here without it, so the emulator never allocates an unbounded grid.
        if (!TerminalGeometry.IsValid(cols, rows)) (cols, rows) = (80, 24);
        _terminal.Resize(cols, rows);
        _feed = new XTerm.TerminalByteFeed(_terminal);
        _terminal.OscReceived += payload => OscObserver?.Invoke(payload);
    }

    /// <summary>
    /// Told the raw payload of every OSC sequence in the stream. Runs on the feeding thread under the
    /// owner's lock, so it must only record and return.
    /// </summary>
    public Action<string>? OscObserver { get; set; }

    /// <summary>
    /// Applies raw PTY bytes to the screen.
    /// </summary>
    /// <remarks>
    /// Faults are swallowed and logged. Output delivery is the load-bearing path and the screen is
    /// an optimisation on top of it — a parse bug must not take down the read loop that feeds
    /// every attached client.
    /// </remarks>
    public void Feed(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _feed.Write(bytes);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen feed failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Keeps the screen at the PTY's geometry. Wrapped lines are reflowed rather than clipped, so
    /// a resize preserves text instead of truncating it.
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (!TerminalGeometry.IsValid(cols, rows)) return;

        try
        {
            _terminal.Resize(cols, rows);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen resize failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The last <paramref name="maxLines"/> non-blank lines of the buffer as plain text, newest last,
    /// cut to <paramref name="maxChars"/> from the end. Null when it cannot be produced.
    /// </summary>
    /// <remarks>
    /// What a finished operation leaves behind for someone who was not watching: not the bytes that
    /// went past (the ring answers that, badly) but what the terminal showed at the end. Scrollback
    /// is included so output that scrolled off the visible rows is still reachable.
    /// </remarks>
    public string? TryTailText(int maxLines, int maxChars)
    {
        try
        {
            var buffer = _terminal.Buffer;
            var lines = new List<string>(Math.Min(maxLines, buffer.Length));
            for (var i = buffer.Length - 1; i >= 0 && lines.Count < maxLines; i--)
            {
                var text = buffer.GetLine(i)?.TranslateToString(trimRight: true) ?? string.Empty;
                // Blank rows below the cursor are the empty remainder of the screen, not output.
                if (lines.Count == 0 && text.Length == 0) continue;
                lines.Add(text);
            }

            lines.Reverse();
            var joined = string.Join('\n', lines);
            return joined.Length <= maxChars ? joined : joined[^maxChars..];
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen tail failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// What the terminal shows right now — the visible rows, top to bottom, at the PTY's own
    /// geometry — so a card can draw a miniature of the SAME shape rather than a tail of text.
    /// Rows keep their position (blank ones too): that is what makes the copy proportional.
    /// Null when it cannot be produced.
    /// </summary>
    public (int Cols, int Rows, string[] Lines)? TryViewportText()
    {
        try
        {
            var buffer = _terminal.Buffer;
            var cols = _terminal.Cols;
            var rows = _terminal.Rows;
            var lines = new string[rows];
            // YBase is the buffer index of the active screen's first row; the rows above it are
            // scrollback, which a miniature of the visible panel does not show.
            for (var i = 0; i < rows; i++)
                lines[i] = buffer.GetLine(buffer.YBase + i)?.TranslateToString(trimRight: true) ?? string.Empty;
            return (cols, rows, lines);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen viewport failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The current screen as a base64 payload of replayable escape sequences, or null when it
    /// cannot be produced.
    /// </summary>
    /// <remarks>
    /// Null rather than throwing: a snapshot is the fast path, and a fault must degrade to
    /// draining the caller's buffer rather than leave a client with nothing. Scrollback is
    /// included so a restored terminal has history to scroll through, not just the visible rows.
    /// </remarks>
    public string? TrySerialize()
    {
        try
        {
            var text = XTerm.TerminalSerializer.Serialize(_terminal, new XTerm.TerminalSerializeOptions
            {
                ScrollbackLines = ScrollbackLines,
            });

            return string.IsNullOrEmpty(text)
                ? null
                : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
        }
        catch (Exception ex)
        {
            ServerLog.Log($"{_ownerId} screen snapshot failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
