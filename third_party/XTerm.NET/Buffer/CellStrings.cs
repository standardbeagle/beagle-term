namespace XTerm.Buffer;

/// <summary>
/// One shared string per character for the ranges terminals print most, so a cell's
/// <see cref="BufferCell.Content"/> is a reference to a string every other cell with that
/// character also holds, not a string of its own.
/// </summary>
/// <remarks>
/// <para>
/// A one-char string is 24 bytes on x64 — as much as the cell that points at it. ASCII was
/// already shared by the bulk print path; everything else (a TUI's box drawing, a spinner's
/// braille, accented Latin) cost a string per cell, retained for as long as the cell sits on the
/// screen or in scrollback, and one more per character printed.
/// </para>
/// <para>
/// Covered: U+0000-00FF (ASCII and Latin-1 Supplement) and U+2000-28FF, which spans General
/// Punctuation, arrows, mathematical operators, Miscellaneous Technical, Box Drawing, Block
/// Elements, Geometric Shapes, Miscellaneous Symbols, Dingbats and Braille Patterns: 2,304 slots,
/// 18 KB of references per process, populated on first use. Anything else (CJK, emoji) is
/// allocated as before.
/// </para>
/// <para>
/// Thread-safe without a lock: every terminal in the process shares the tables and each one is
/// fed on its own PTY thread. A slot is published with <see cref="Interlocked.CompareExchange{T}(ref T, T, T)"/>,
/// so two threads populating it at once agree on one instance; strings are immutable, so a reader
/// sees either null (and populates) or a complete string.
/// </para>
/// </remarks>
internal static class CellStrings
{
    private const int SymbolsStart = 0x2000;
    private const int SymbolsEnd = 0x2900; // exclusive: Braille Patterns end at U+28FF

    private static readonly string?[] Latin = new string?[0x100];
    private static readonly string?[] Symbols = new string?[SymbolsEnd - SymbolsStart];

    /// <summary>The string for <paramref name="codePoint"/>: shared when it is in a covered range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not a Unicode scalar value (as <see cref="char.ConvertFromUtf32"/>).</exception>
    public static string Get(int codePoint) => TryGetShared(codePoint) ?? char.ConvertFromUtf32(codePoint);

    /// <summary>The string for one UTF-16 char, shared when covered; never throws (a lone surrogate is allocated).</summary>
    public static string ForChar(char c) => TryGetShared(c) ?? c.ToString();

    /// <summary>The shared string for <paramref name="codePoint"/>, or null when it is not in a covered range.</summary>
    public static string? TryGetShared(int codePoint)
    {
        string?[] table;
        int index;
        if ((uint)codePoint < (uint)Latin.Length)
        {
            table = Latin;
            index = codePoint;
        }
        else if ((uint)(codePoint - SymbolsStart) < (uint)Symbols.Length)
        {
            table = Symbols;
            index = codePoint - SymbolsStart;
        }
        else
        {
            return null;
        }

        var s = table[index];
        if (s is not null)
            return s;

        // Every covered code point is a BMP non-surrogate, so it is exactly one char.
        s = ((char)codePoint).ToString();
        return Interlocked.CompareExchange(ref table[index], s, null) ?? s;
    }
}
