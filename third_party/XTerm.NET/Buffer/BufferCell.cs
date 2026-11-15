using System.Diagnostics;
using System.Text;
using XTerm.Common;

namespace XTerm.Buffer;

/// <summary>
/// Represents a single cell in the terminal buffer.
/// Each cell contains a character, width, and attributes.
/// </summary>
/// <remarks>
/// <para>
/// 24 bytes on x64: the content reference, the 12-byte <see cref="AttributeData"/>, and one int
/// holding both the code point (low 24 bits) and the width (high 8 bits). Every line of every
/// terminal is an array of these, scrollback included, so each field is paid per cell per PTY.
/// </para>
/// <para>
/// A cell's OSC 8 hyperlink is not stored here: almost no cell has one, and a reference per cell
/// cost 8 bytes on every cell to hold null. It lives on the line, keyed by column
/// (<see cref="BufferLine.GetHyperlink"/>), in a table that exists only on lines that have a link.
/// Consequently a <see cref="BufferCell"/> value does not carry its link: writing one into a line
/// with the indexer or <see cref="BufferLine.SetCell(int, ref BufferCell)"/> clears that column's
/// link, and <see cref="BufferLine.SetCell(int, ref BufferCell, string?)"/> sets both.
/// </para>
/// <para>
/// <see cref="Content"/> for a single printed character is normally a shared string
/// (<see cref="CellStrings"/>), not one allocated per cell.
/// </para>
/// </remarks>
[DebuggerDisplay("'{Content}'  [{Width}, {Attributes}, {CodePoint}]")]
public struct BufferCell : IEquatable<BufferCell>
{
    private const int CodePointMask = 0xFFFFFF;
    private const int WidthShift = 24;

    public string Content = String.Empty;
    public AttributeData Attributes = AttributeData.Default;

    /// <summary>Code point in the low 24 bits, width in the high 8.</summary>
    private int _codePointAndWidth = 0;

    /// <summary>
    /// Columns the cell occupies: 1, 2 for the first half of a wide character, 0 for the second
    /// half (and for zero-width content). Stored in 8 bits; values outside 0-255 do not occur.
    /// </summary>
    public int Width
    {
        readonly get => (int)((uint)_codePointAndWidth >> WidthShift);
        set => _codePointAndWidth = (_codePointAndWidth & CodePointMask) | ((value & 0xFF) << WidthShift);
    }

    /// <summary>
    /// The base code point of <see cref="Content"/> (the first one, before any combining marks).
    /// Stored in 24 bits, which holds every Unicode scalar value (at most U+10FFFF).
    /// </summary>
    public int CodePoint
    {
        readonly get => _codePointAndWidth & CodePointMask;
        set => _codePointAndWidth = (_codePointAndWidth & ~CodePointMask) | (value & CodePointMask);
    }

    public static BufferCell Empty => new BufferCell();

    public static BufferCell Space => new BufferCell
    {
        Content = " ",
        Width = 1,
        Attributes = AttributeData.Default,
        CodePoint = 0x20
    };

    public BufferCell()
    {
        Content = String.Empty;
        Attributes = AttributeData.Default;
    }
    public BufferCell(string content, int width, AttributeData attributes)
    {
        Content = content;
        Width = width;
        Attributes = attributes;
        CodePoint = content.Length > 0 ? char.ConvertToUtf32(content, 0) : 0;
    }

    public BufferCell(int codePoint, int width, AttributeData attributes)
    {
        CodePoint = codePoint;
        Width = width;
        Attributes = attributes;
        Content = CellStrings.Get(codePoint);
    }

    public readonly bool IsEmpty() => CodePoint == 0;

    public readonly bool IsSpace() => CodePoint == 0x20;

    /// <summary>
    /// Glyph, width and attributes. The hyperlink is not part of the cell (see the type's
    /// remarks); a consumer that coalesces runs must also compare
    /// <see cref="BufferLine.GetHyperlink"/>, as <c>TerminalSerializer</c> does.
    /// </summary>
    public readonly bool Equals(BufferCell other)
    {
        return _codePointAndWidth == other._codePointAndWidth &&
               Attributes.Equals(other.Attributes) &&
               Content == other.Content;
    }

    public override readonly bool Equals(object? obj)
    {
        return obj is BufferCell other && Equals(other);
    }

    public override readonly int GetHashCode()
    {
        return HashCode.Combine(Content, Width, Attributes, CodePoint);
    }

    public static bool operator ==(BufferCell left, BufferCell right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(BufferCell left, BufferCell right)
    {
        return !left.Equals(right);
    }
}
