using System.Runtime.InteropServices;

namespace XTerm.Buffer;

/// <summary>
/// Represents attribute data for a cell in the terminal buffer.
/// Stores foreground color, background color, and text attributes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct AttributeData : IEquatable<AttributeData>
{
    /// <summary>
    /// Bit layout:
    /// <list type="bullet">
    /// <item><see cref="Fg"/> / <see cref="Bg"/>: bits 0-24 the colour (a palette index, the
    /// default sentinels 256 / 257, or 0xRRGGBB), bits 25-26 its mode (0 palette, 1 RGB), bits
    /// 27-29 three bits of the underline colour (see below), bits 30-31 unused.</item>
    /// <item><see cref="Extended"/>: bits 0-8 the flags below, bits 9-11 the underline style,
    /// bits 12-13 the underline colour's mode, bits 14-31 the low 18 bits of the underline
    /// colour.</item>
    /// </list>
    /// <para>
    /// The underline colour (SGR 58) is a full 24-bit value spread over the spare bits of all three
    /// ints — low 18 in <see cref="Extended"/>, the next 3 in <see cref="Fg"/>, the top 3 in
    /// <see cref="Bg"/> — because this struct is part of every cell of every line of every terminal
    /// (<see cref="BufferCell"/> is held to 24 bytes), and a fourth int would grow every cell for
    /// an attribute almost no cell has. xterm.js keeps it in a separate object referenced from the
    /// cell for the same reason; here the bits are free. Use the accessors, never the raw ints:
    /// <see cref="SetFgColor"/> and <see cref="SetBgColor"/> preserve the borrowed bits.
    /// </para>
    /// </summary>
    public int Fg;
    public int Bg;
    public int Extended;

    private const int FG_MASK = 0x1FF;
    private const int BG_MASK = 0x1FF << 9;
    private const int EXT_MASK = 0x1FF << 18;

    // Attribute flags stored in upper bits of fg/bg
    private const int BOLD = 1 << 0;
    private const int DIM = 1 << 1;
    private const int ITALIC = 1 << 2;
    private const int UNDERLINE = 1 << 3;
    private const int BLINK = 1 << 4;
    private const int INVERSE = 1 << 5;
    private const int INVISIBLE = 1 << 6;
    private const int STRIKETHROUGH = 1 << 7;
    private const int OVERLINE = 1 << 8;

    private const int COLOR_MASK = 0x1FFFFFF;          // bits 0-24 of Fg / Bg
    private const int COLOR_MODE_MASK = 0x3 << 25;     // bits 25-26 of Fg / Bg
    private const int UL_COLOR_HI_SHIFT = 27;          // bits 27-29 of Fg / Bg
    private const int UL_COLOR_HI_MASK = 0x7 << UL_COLOR_HI_SHIFT;

    private const int UL_STYLE_SHIFT = 9;              // bits 9-11 of Extended
    private const int UL_STYLE_MASK = 0x7 << UL_STYLE_SHIFT;
    private const int UL_COLOR_MODE_SHIFT = 12;        // bits 12-13 of Extended
    private const int UL_COLOR_MODE_MASK = 0x3 << UL_COLOR_MODE_SHIFT;
    private const int UL_COLOR_LO_SHIFT = 14;          // bits 14-31 of Extended
    private const int UL_COLOR_LO_BITS = 18;

    /// <summary>SGR 4:1, plain <c>4</c>.</summary>
    public const int UnderlineSingle = 1;
    /// <summary>SGR 4:2 (and SGR 21).</summary>
    public const int UnderlineDouble = 2;
    /// <summary>SGR 4:3.</summary>
    public const int UnderlineCurly = 3;
    /// <summary>SGR 4:4.</summary>
    public const int UnderlineDotted = 4;
    /// <summary>SGR 4:5.</summary>
    public const int UnderlineDashed = 5;

    /// <summary>Underline colour mode: none set, the cell's foreground is used (SGR 59).</summary>
    public const int UnderlineColorDefault = 0;
    /// <summary>Underline colour mode: a palette index 0-255 (<c>58:5:n</c>).</summary>
    public const int UnderlineColorPalette = 1;
    /// <summary>Underline colour mode: 0xRRGGBB (<c>58:2::r:g:b</c>).</summary>
    public const int UnderlineColorRgb = 2;

    public static AttributeData Default => new AttributeData
    {
        Fg = 256,  // Default foreground
        Bg = 257,  // Default background
        Extended = 0
    };

    public AttributeData()
    {
        Fg = 256;
        Bg = 257;
        Extended = 0;
    }

    public AttributeData(int fg, int bg, int extended)
    {
        Fg = fg;
        Bg = bg;
        Extended = extended;
    }

    /// <summary>
    /// Copy constructor for cloning.
    /// </summary>
    public AttributeData(AttributeData other)
    {
        Fg = other.Fg;
        Bg = other.Bg;
        Extended = other.Extended;
    }

    public bool IsBold() => (Extended & BOLD) != 0;
    public bool IsDim() => (Extended & DIM) != 0;
    public bool IsItalic() => (Extended & ITALIC) != 0;
    public bool IsUnderline() => (Extended & UNDERLINE) != 0;
    public bool IsBlink() => (Extended & BLINK) != 0;
    public bool IsInverse() => (Extended & INVERSE) != 0;
    public bool IsInvisible() => (Extended & INVISIBLE) != 0;
    public bool IsStrikethrough() => (Extended & STRIKETHROUGH) != 0;
    public bool IsOverline() => (Extended & OVERLINE) != 0;

    public void SetBold(bool value) => SetFlag(BOLD, value);
    public void SetDim(bool value) => SetFlag(DIM, value);
    public void SetItalic(bool value) => SetFlag(ITALIC, value);
    /// <summary>Underlines with the single style (SGR 4), or removes the underline and its style (SGR 24).</summary>
    public void SetUnderline(bool value) => SetUnderlineStyle(value ? UnderlineSingle : 0);
    public void SetBlink(bool value) => SetFlag(BLINK, value);
    public void SetInverse(bool value) => SetFlag(INVERSE, value);
    public void SetInvisible(bool value) => SetFlag(INVISIBLE, value);
    public void SetStrikethrough(bool value) => SetFlag(STRIKETHROUGH, value);
    public void SetOverline(bool value) => SetFlag(OVERLINE, value);

    /// <summary>
    /// The underline style: 0 for none, else <see cref="UnderlineSingle"/> ...
    /// <see cref="UnderlineDashed"/>.
    /// </summary>
    public int GetUnderlineStyle()
    {
        if ((Extended & UNDERLINE) == 0)
            return 0;
        var stored = (Extended & UL_STYLE_MASK) >> UL_STYLE_SHIFT;
        // Stored 0 is single, so a plain SGR 4 leaves the same bits it always did.
        return stored == 0 ? UnderlineSingle : stored;
    }

    /// <summary>
    /// SGR <c>4:n</c>: 0 removes the underline, 1-5 select a style; anything else changes nothing.
    /// </summary>
    public void SetUnderlineStyle(int style)
    {
        if (style < 0 || style > UnderlineDashed)
            return;
        Extended &= ~UL_STYLE_MASK;
        if (style == 0)
        {
            Extended &= ~UNDERLINE;
            return;
        }
        Extended |= UNDERLINE;
        if (style != UnderlineSingle)
            Extended |= style << UL_STYLE_SHIFT;
    }

    /// <summary>The underline colour's mode: <see cref="UnderlineColorDefault"/>, <see cref="UnderlineColorPalette"/> or <see cref="UnderlineColorRgb"/>.</summary>
    public int GetUnderlineColorMode() => (Extended & UL_COLOR_MODE_MASK) >> UL_COLOR_MODE_SHIFT;

    /// <summary>The underline colour: a palette index or 0xRRGGBB, per <see cref="GetUnderlineColorMode"/>; 0 when default.</summary>
    public int GetUnderlineColor()
    {
        var lo = (int)((uint)Extended >> UL_COLOR_LO_SHIFT);
        var mid = (Fg & UL_COLOR_HI_MASK) >> UL_COLOR_HI_SHIFT;
        var hi = (Bg & UL_COLOR_HI_MASK) >> UL_COLOR_HI_SHIFT;
        return lo | (mid << UL_COLOR_LO_BITS) | (hi << (UL_COLOR_LO_BITS + 3));
    }

    /// <summary>
    /// SGR 58 / 59. <paramref name="color"/> is a palette index (mode
    /// <see cref="UnderlineColorPalette"/>) or 0xRRGGBB (<see cref="UnderlineColorRgb"/>); mode
    /// <see cref="UnderlineColorDefault"/> clears it.
    /// </summary>
    public void SetUnderlineColor(int color, int mode)
    {
        if (mode is not (UnderlineColorPalette or UnderlineColorRgb))
        {
            mode = UnderlineColorDefault;
            color = 0;
        }
        color &= 0xFFFFFF;
        Extended = (Extended & ~(UL_COLOR_MODE_MASK | unchecked((int)(0xFFFFFFFFu << UL_COLOR_LO_SHIFT))))
                   | (mode << UL_COLOR_MODE_SHIFT)
                   | ((color & ((1 << UL_COLOR_LO_BITS) - 1)) << UL_COLOR_LO_SHIFT);
        Fg = (Fg & ~UL_COLOR_HI_MASK) | (((color >> UL_COLOR_LO_BITS) & 0x7) << UL_COLOR_HI_SHIFT);
        Bg = (Bg & ~UL_COLOR_HI_MASK) | (((color >> (UL_COLOR_LO_BITS + 3)) & 0x7) << UL_COLOR_HI_SHIFT);
    }

    private void SetFlag(int flag, bool value)
    {
        if (value)
            Extended |= flag;
        else
            Extended &= ~flag;
    }

    public int GetFgColor() => Fg & COLOR_MASK;
    public int GetBgColor() => Bg & COLOR_MASK;

    public int GetFgColorMode() => (Fg & COLOR_MODE_MASK) >> 25;
    public int GetBgColorMode() => (Bg & COLOR_MODE_MASK) >> 25;

    public void SetFgColor(int color, int mode = 0)
    {
        Fg = (Fg & UL_COLOR_HI_MASK) | ((mode << 25) & COLOR_MODE_MASK) | (color & COLOR_MASK);
    }

    public void SetBgColor(int color, int mode = 0)
    {
        Bg = (Bg & UL_COLOR_HI_MASK) | ((mode << 25) & COLOR_MODE_MASK) | (color & COLOR_MASK);
    }

    public bool Equals(AttributeData other)
    {
        return Fg == other.Fg && Bg == other.Bg && Extended == other.Extended;
    }

    public override bool Equals(object? obj)
    {
        return obj is AttributeData other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Fg, Bg, Extended);
    }

    public static bool operator ==(AttributeData left, AttributeData right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(AttributeData left, AttributeData right)
    {
        return !left.Equals(right);
    }

}
