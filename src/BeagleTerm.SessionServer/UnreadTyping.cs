using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>How a terminal's line mode treated a key, as far as the daemon can read it.</summary>
/// <param name="Known">The mode could be read (Linux, a terminal whose master this daemon holds).</param>
/// <param name="Visible">Line mode with echo: what is typed shows on the screen.</param>
/// <param name="Standard">The keys that edit a line are the usual ones, so an edit can be followed exactly.</param>
/// <param name="Utf8">One erase takes a whole character, not one byte (<c>IUTF8</c>).</param>
internal readonly record struct TypingMode(bool Known, bool Visible, bool Standard, bool Utf8)
{
    public static readonly TypingMode Unknown = new(false, false, false, false);

    /// <summary>Line mode without echo: a program reads a line it does not show, as a password prompt does.</summary>
    public bool HidesLine { get; init; }
}

/// <summary>What a window gets back.</summary>
/// <param name="Text">In typing order, each finished line ending in a newline; empty when nothing comes back.</param>
/// <param name="Withheld">
/// Some typing was not read and does not come back, because it may have been hidden or cannot be told exactly. Only that:
/// neither the text nor how long it was.
/// </param>
internal readonly record struct UnreadText(string Text, bool Withheld)
{
    public static readonly UnreadText Nothing = new("", false);
}

/// <summary>
/// What one window typed into a terminal and its program never read, so that it can go back to that window's command
/// box when the program has ended. A line typed ahead of <c>sleep 2</c> used to vanish with the terminal.
/// <para>
/// Two kinds of keys count as unread. Keys REFUSED because the program had already ended. And keys the terminal took but
/// still holds when its last user has closed it, read back from the terminal itself (<see cref="UnreadTerminal"/>, Linux
/// only): they are compared, from the last line backwards, with what the window typed, and only an exact match counts.
/// Whatever was read, flushed or typed by someone else does not match, so a text is either read or returned, never both.
/// </para>
/// <para>
/// Nothing that was hidden comes back: a line is dropped when echo was off or the terminal raw before or after any of its
/// keys, when a full-screen program or a password prompt was on the screen, or when its echo was not seen in the output.
/// The last is not redundant: a program that switches echo off between the two readings hid 49 of 128 lines that both
/// readings called visible. That something was dropped is still said (<see cref="UnreadText.Withheld"/>), so it is not
/// lost in silence. The text is kept in memory only, for one window, until it is taken once or forgotten; nothing
/// here may log it or put it in an exception.
/// </para>
/// </summary>
internal sealed class UnreadTyping
{
    /// <summary>Most lines and bytes kept; the oldest whole lines go first.</summary>
    internal const int MaxLines = 64, MaxBytes = 16 * 1024;

    private readonly object _lock = new();
    private readonly List<Line> _lines = [new()];
    private readonly LinkedList<Expected> _expected = new();
    private readonly List<byte> _output = [];
    private readonly List<(string Typist, byte[] Keys)> _refused = [];
    private string? _typist;
    private int _refusedBytes;
    private bool _closed, _returnsRefused, _taken;
    /// <summary>Something that nothing read has been dropped here, where no line stands for it any more.</summary>
    private bool _withheld;
    private bool _finalUtf8 = true;

    private sealed class Line
    {
        public readonly List<byte> Bytes = [];
        public readonly HashSet<Write> Writes = [];
        /// <summary>Its Enter was typed.</summary>
        public bool Ended;
        /// <summary>Some of it was typed where it did not show.</summary>
        public bool Hidden;
        /// <summary>Its bytes cannot be followed (an editing key this does not model): it matches nothing.</summary>
        public bool Inexact;
        /// <summary>It may be a part of a line, or was edited through an escape sequence: never returned.</summary>
        public bool Partial;
        public bool Seen => !Hidden && Writes.All(w => w.Unseen == 0);
        public bool Blank => Bytes.Count == 0 && !Ended && !Hidden && !Inexact && !Partial;
    }

    /// <summary>One write of keys, and how many pieces of its echo the output has not shown yet.</summary>
    internal sealed class Write
    {
        internal int Unseen;
    }

    private readonly record struct Expected(Write Write, byte[] Echo);

    /// <summary>
    /// Before keys are written: what their echo will look like is registered now, since the output can show it before
    /// the write returns. Null <paramref name="typist"/>: someone else's keys (an agent, the daemon's own answers).
    /// </summary>
    public Write? Writing(string? typist, ReadOnlySpan<byte> keys, TypingMode mode)
    {
        if (typist is null || !mode.Visible) return null;
        var write = new Write();
        lock (_lock)
        {
            // The terminal drops all it holds at a ^C, echo that is still on its way included.
            var from = keys.LastIndexOfAny(FlushKeys) + 1;
            if (from > 0) _expected.Clear();
            if (_expected.Count == 0) _output.Clear();
            var start = -1;
            for (var i = from; i <= keys.Length; i++)
            {
                var printable = i < keys.Length && keys[i] >= 0x20 && keys[i] != Delete;
                if (printable) { if (start < 0) start = i; continue; }
                if (start < 0) continue;
                _expected.AddLast(new Expected(write, keys[start..i].ToArray()));
                write.Unseen++;
                start = -1;
            }
        }
        return write;
    }

    /// <summary>
    /// The keys reached the terminal. <paramref name="visible"/>: its mode was read as visible before and after, and
    /// neither a full-screen program nor a password prompt was on the screen.
    /// </summary>
    public void Written(string? typist, ReadOnlySpan<byte> keys, Write? write, TypingMode mode, bool visible)
    {
        lock (_lock)
        {
            if (typist is null) { SomeoneElse(keys); return; }
            Claim(typist, write);
            if (!visible) { Forget(write); write = null; }
            Apply(keys, write, hidden: !visible, mode.Standard, mode.Utf8);
        }
    }

    /// <summary>The write failed: the terminal did not take the keys, so nothing about them is expected.</summary>
    public void NotWritten(Write? write) { lock (_lock) Forget(write); }

    /// <summary>A failed write that may have been taken in part: nothing before or in it can be followed any more.</summary>
    public void Uncertain(string? typist, ReadOnlySpan<byte> keys, Write? write)
    {
        lock (_lock)
        {
            Forget(write);
            if (typist is not null) { Claim(typist); _withheld = true; }
            SomeoneElse(keys);
        }
    }

    /// <summary>The terminal's output, in order: where the echo of typed keys is looked for.</summary>
    public void Output(ReadOnlySpan<byte> bytes)
    {
        lock (_lock)
        {
            if (_expected.First is null) return;
            _output.AddRange(bytes);
            var all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_output);
            var from = 0;
            while (_expected.First is { } next)
            {
                var at = all[from..].IndexOf(next.Value.Echo);
                if (at < 0) break;
                from += at + next.Value.Echo.Length;
                next.Value.Write.Unseen--;
                _expected.RemoveFirst();
            }
            // Only the bytes a split echo could have begun in are kept.
            var keep = _expected.First is { } waiting ? Math.Min(waiting.Value.Echo.Length - 1, all.Length - from) : 0;
            _output.RemoveRange(0, all.Length - keep);
        }
    }

    /// <summary>Keys that came after the program had ended.</summary>
    public void Refused(string typist, byte[] keys)
    {
        lock (_lock)
        {
            if (_taken) return;
            if (_closed) { AddRefused(typist, keys); return; }
            // The terminal has not been read back yet: these come after whatever it still holds.
            if ((_refusedBytes += keys.Length) <= MaxBytes) _refused.Add((typist, keys));
            else _withheld = true;
        }
    }

    /// <summary>
    /// The program has ended and nobody holds its terminal. <paramref name="unread"/>: the bytes it still held, or null
    /// when that could not be read — then every key the terminal took counts as read. <paramref name="returnsRefused"/>:
    /// keys refused from here on may come back (the terminal was not left hiding what is typed). Once; later calls do nothing.
    /// </summary>
    public void Close(byte[]? unread, bool returnsRefused, bool utf8 = true)
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            _returnsRefused = returnsRefused;
            _finalUtf8 = utf8;
            KeepOnlyUnread(unread ?? []);
            _expected.Clear();
            _output.Clear();
            foreach (var (typist, keys) in _refused) AddRefused(typist, keys);
            _refused.Clear();
        }
    }

    /// <summary>
    /// What <paramref name="typist"/> typed and nothing read, printable text only; <see cref="UnreadText.Nothing"/> when
    /// there is nothing, it is someone else's, or it was taken before.
    /// </summary>
    public UnreadText Take(string typist)
    {
        lock (_lock)
        {
            if (!_closed || _taken || _typist != typist) return UnreadText.Nothing;
            _taken = true;
            var text = new StringBuilder();
            foreach (var line in _lines)
            {
                if (line.Blank) continue;
                if (line.Hidden || line.Inexact || line.Partial || Printable(line.Bytes.ToArray()) is not { } words)
                {
                    _withheld |= MayBeTyped(line.Bytes.ToArray());
                    continue;
                }
                text.Append(words);
                if (line.Ended) text.Append('\n');
            }
            Clear();
            return new UnreadText(text.ToString(), _withheld);
        }
    }

    private const byte Delete = 0x7f, Escape = 0x1b;

    /// <summary>^C ^Z ^\ .</summary>
    private static ReadOnlySpan<byte> FlushKeys => [0x03, 0x1a, 0x1c];

    /// <summary>
    /// The record, cut down to the lines the terminal still held: compared from the last backwards, stopping at the first
    /// that differs (its beginning was read, or another hand typed it) or did not show.
    /// </summary>
    private void KeepOnlyUnread(byte[] unread)
    {
        var held = new List<(byte[] Bytes, bool Ended)>();
        var start = 0;
        for (var i = 0; i < unread.Length; i++)
        {
            if (unread[i] != '\n') continue;
            held.Add((unread[start..i], true));
            start = i + 1;
        }
        if (start < unread.Length) held.Add((unread[start..], false));

        var openLine = !_lines[^1].Blank;
        if (!openLine) _lines.RemoveAt(_lines.Count - 1);
        var kept = 0;
        for (var h = held.Count - 1; h >= 0 && kept < _lines.Count; h--, kept++)
        {
            var line = _lines[_lines.Count - 1 - kept];
            if (line.Inexact || !line.Seen || line.Ended != held[h].Ended) break;
            if (!line.Bytes.ToArray().AsSpan().SequenceEqual(held[h].Bytes)) break;
        }
        _lines.RemoveRange(0, _lines.Count - kept);
        for (var h = 0; h < held.Count - kept && !_withheld; h++) _withheld = MayBeTyped(held[h].Bytes);
        // A line whose beginning went somewhere: what follows it up to the next Enter is only its end.
        if (openLine && kept == 0) _lines.Add(new Line { Partial = true });
        else if (!openLine) _lines.Add(new Line());
    }

    /// <summary>Not an empty line, and not only a terminal's own answer to a query its program never read.</summary>
    private static bool MayBeTyped(byte[] line) =>
        line.Length > 0 && (Printable(line) is { } words ? words.Length > 0 : line[0] != Escape);

    private void AddRefused(string typist, byte[] keys)
    {
        Claim(typist);
        Apply(keys, null, hidden: !_returnsRefused, standard: true, _finalUtf8);
    }

    /// <param name="current">The write being recorded, whose echo is still to come.</param>
    private void Claim(string typist, Write? current = null)
    {
        if (_typist == typist) return;
        if (_typist is not null) SomeoneElse([], current);
        _typist = typist;
    }

    /// <summary>Another hand on the keyboard: only lines begun after it can still be followed.</summary>
    private void SomeoneElse(ReadOnlySpan<byte> keys, Write? current = null)
    {
        var open = keys.Length > 0 ? keys[^1] is not ((byte)'\r' or (byte)'\n') : !_lines[^1].Blank;
        Clear(current);
        if (open) _lines[0].Inexact = true;
    }

    /// <summary>Starts over; only the echo of <paramref name="current"/> is still looked for.</summary>
    private void Clear(Write? current = null)
    {
        _lines.Clear();
        _lines.Add(new Line());
        for (var node = _expected.First; node is not null;)
        {
            var next = node.Next;
            if (current is null || node.Value.Write != current) _expected.Remove(node);
            node = next;
        }
        if (_expected.First is null) _output.Clear();
    }

    private void Forget(Write? write)
    {
        if (write is null) return;
        for (var node = _expected.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Write == write) _expected.Remove(node);
            node = next;
        }
    }

    /// <summary>The line discipline's own editing, on the record (n_tty: ICANON, ICRNL, ISIG, default control characters).</summary>
    private void Apply(ReadOnlySpan<byte> keys, Write? write, bool hidden, bool standard, bool utf8)
    {
        foreach (var key in keys)
        {
            var line = _lines[^1];
            if (hidden) line.Hidden = true;
            if (!standard) line.Inexact = true;
            if (write is not null) line.Writes.Add(write);
            switch (key)
            {
                case (byte)'\r' or (byte)'\n':
                    line.Ended = true;
                    _lines.Add(new Line());
                    break;
                case Delete:
                    if (line.Bytes.Contains(Escape)) line.Partial = true;
                    Erase(line.Bytes, utf8);
                    break;
                case 0x15: // ^U
                    line.Bytes.Clear();
                    break;
                case 0x03 or 0x1a or 0x1c: // ^C ^Z ^\ : the terminal drops everything it holds
                    Clear(write);
                    break;
                case 0x00 or 0x04 or 0x0f or 0x11 or 0x12 or 0x13 or 0x16 or 0x17 or 0xff: // NUL ^D ^O ^Q ^R ^S ^V ^W, no text
                    line.Inexact = true;
                    break;
                default:
                    line.Bytes.Add(key);
                    break;
            }
        }
        while (_lines.Count > MaxLines || _lines.Count > 1 && _lines.Sum(l => l.Bytes.Count) > MaxBytes) Drop(_lines[0]);
        if (_lines[0].Bytes.Count > MaxBytes)
        {
            _lines[0].Bytes.Clear();
            _lines[0].Inexact = true;
            _withheld |= _closed;
        }
    }

    private void Drop(Line line)
    {
        _lines.Remove(line);
        _withheld |= _closed && MayBeTyped(line.Bytes.ToArray());
        foreach (var write in line.Writes)
            if (!_lines.Any(l => l.Writes.Contains(write))) Forget(write);
    }

    private static void Erase(List<byte> line, bool utf8)
    {
        while (line.Count > 0)
        {
            var last = line[^1];
            line.RemoveAt(line.Count - 1);
            if (!utf8 || (last & 0xC0) != 0x80) return;
        }
    }

    private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    /// <summary>The line without escape sequences, arrows and control keys; null when it is not whole, readable text.</summary>
    internal static string? Printable(byte[] line)
    {
        string text;
        try { text = Strict.GetString(line); }
        catch (DecoderFallbackException) { return null; }
        var kept = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != (char)Escape)
            {
                if (!char.IsControl(text[i])) kept.Append(text[i]);
                continue;
            }
            if (++i >= text.Length) return null;
            if (text[i] == 'O' && ++i >= text.Length) return null;
            if (text[i] is 'P' or ']' or '_' or '^' or 'X') return null; // a string whose end this does not look for
            if (text[i] != '[') continue;
            do { if (++i >= text.Length) return null; } while (text[i] is < '@' or > '~');
        }
        return kept.ToString();
    }
}

/// <summary>
/// <see cref="UnreadTyping"/> of processes that have ended, so keys still on their way are not lost with the process and
/// its window can ask. In memory only, bounded in number and time.
/// </summary>
internal sealed class HeldTyping(TimeProvider? time = null)
{
    internal const int MaxProcesses = 64;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (UnreadTyping Typing, long Since)> _held = new(StringComparer.Ordinal);

    public void Hold(string processId, UnreadTyping typing)
    {
        lock (_held)
        {
            ExpireLocked();
            if (_held.Count >= MaxProcesses) _held.Remove(_held.MinBy(h => h.Value.Since).Key);
            _held[processId] = (typing, _time.GetTimestamp());
        }
    }

    public UnreadTyping? Find(string processId)
    {
        lock (_held)
        {
            ExpireLocked();
            return _held.TryGetValue(processId, out var held) ? held.Typing : null;
        }
    }

    public void Expire() { lock (_held) ExpireLocked(); }

    private void ExpireLocked()
    {
        foreach (var (processId, held) in _held.ToArray())
            if (_time.GetElapsedTime(held.Since) > Lifetime) _held.Remove(processId);
    }
}
