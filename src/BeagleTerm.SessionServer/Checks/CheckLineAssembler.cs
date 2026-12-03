using System.Text;

namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// Turns a terminal's byte stream into plain text lines for <see cref="CheckOutputParser"/>: UTF-8
/// decoded across chunk boundaries, escape sequences (CSI, OSC, DCS, two-byte ESC) removed, split on
/// <c>\n</c>, and a carriage return treated as "the line starts over" — a progress line that redraws
/// itself in place is one line, its last state, not a hundred.
///
/// <para>
/// A cursor move to another row ends the line too. Windows' ConPTY does not always write a newline
/// between lines: when it repaints, it positions the cursor (<c>CSI row;col H</c>, <c>CSI row d</c>,
/// <c>CSI n E/F</c>) and writes the next line's text, so without this MSBuild's "Build FAILED." and the
/// next line's <c>C:\…\Program.cs(3,1): error …</c> arrived as one line and the diagnostic's file
/// became <c>Build FAILED.C:\…</c>. A move within the same row (a column jump) is not a break.
/// </para>
///
/// <para>
/// Bounded twice: a line longer than <see cref="MaxLineChars"/> is cut there (the rest up to the next
/// newline is dropped), and after <see cref="MaxTotalBytes"/> the assembler stops — a run that prints
/// gigabytes is read for its first 64 MB, and its end is read from the screen at exit instead.
/// </para>
/// <para>
/// Fed on the read loop, under the output pump's lock: it copies into its own buffers and parses only
/// whole lines, so the cost per chunk is a decode and a scan.
/// </para>
/// </summary>
internal sealed class CheckLineAssembler(Action<string> onLine)
{
    internal const int MaxLineChars = 4096;
    internal const long MaxTotalBytes = 64L * 1024 * 1024;

    private readonly Decoder _decoder = new UTF8Encoding(false, false).GetDecoder();
    private readonly StringBuilder _line = new();
    private char[] _chars = new char[4096];
    private long _total;
    private bool _overflowed;

    private enum EscState { None, Esc, Csi, Osc, OscEsc, Str, StrEsc }
    private EscState _esc;
    private readonly StringBuilder _csiParams = new();
    private int _row;

    /// <summary>True once the byte budget was used up; later chunks are ignored.</summary>
    public bool Exhausted => _total >= MaxTotalBytes;

    public void Feed(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || Exhausted) return;
        _total += bytes.Length;
        var need = _decoder.GetCharCount(bytes, flush: false);
        if (need > _chars.Length) _chars = new char[Math.Max(need, _chars.Length * 2)];
        var n = _decoder.GetChars(bytes, _chars, flush: false);
        for (var i = 0; i < n; i++) Step(_chars[i]);
    }

    /// <summary>Delivers a final unterminated line (the process exited mid-line).</summary>
    public void Flush()
    {
        if (_line.Length > 0) Emit();
    }

    private void Step(char c)
    {
        switch (_esc)
        {
            case EscState.Esc:
                _esc = c switch { '[' => EscState.Csi, ']' => EscState.Osc, 'P' or 'X' or '^' or '_' => EscState.Str, _ => EscState.None };
                if (_esc == EscState.Csi) _csiParams.Clear();
                return;
            case EscState.Csi:
                if (c >= '@' && c <= '~')
                {
                    _esc = EscState.None;
                    CursorMove(c);
                }
                else if (_csiParams.Length < 32) _csiParams.Append(c);
                return;
            case EscState.Osc:
                if (c == '\a') _esc = EscState.None;
                else if (c == '\x1b') _esc = EscState.OscEsc;
                return;
            case EscState.OscEsc:
                _esc = c == '\\' ? EscState.None : EscState.Osc;
                return;
            case EscState.Str:
                if (c == '\x1b') _esc = EscState.StrEsc;
                return;
            case EscState.StrEsc:
                _esc = c == '\\' ? EscState.None : EscState.Str;
                return;
        }

        switch (c)
        {
            case '\x1b': _esc = EscState.Esc; return;
            case '\n':
                if (_row > 0) _row++;
                Emit();
                return;
            case '\r':
                // CRLF ends the line at the LF; a bare CR (a redraw) starts it over. Decided lazily: the
                // next printable character clears what came before, a newline keeps it.
                _pendingCr = true;
                return;
            case '\b':
                if (_line.Length > 0) _line.Length--;
                return;
            case '\t':
                Append(' ');
                return;
        }
        if (c < ' ' || c == '\x7f' || (c >= '\x80' && c < '\xa0')) return;
        Append(c);
    }

    private bool _pendingCr;

    /// <summary>Ends the line when a CSI sequence moves the cursor to a different row.</summary>
    private void CursorMove(char final)
    {
        switch (final)
        {
            case 'H' or 'f' or 'd':
                var p = _csiParams.ToString();
                var first = p.Split(';')[0];
                var row = int.TryParse(first, out var r) && r > 0 ? r : 1;
                if (row != _row && (_line.Length > 0 || _pendingCr)) Emit();
                _row = row;
                return;
            case 'E' or 'F':
                if (_line.Length > 0 || _pendingCr) Emit();
                _row = 0; // relative move: the row is no longer known
                return;
        }
    }

    private void Append(char c)
    {
        if (_pendingCr)
        {
            _pendingCr = false;
            _line.Clear();
            _overflowed = false;
        }
        if (_overflowed) return;
        if (_line.Length >= MaxLineChars) { _overflowed = true; return; }
        _line.Append(c);
    }

    private void Emit()
    {
        _pendingCr = false;
        var text = _line.ToString();
        _line.Clear();
        _overflowed = false;
        onLine(text);
    }
}
