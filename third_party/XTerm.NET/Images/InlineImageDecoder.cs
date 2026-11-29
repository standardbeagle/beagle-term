using System.Text;
using System.Text.RegularExpressions;

namespace XTerm.Images;

/// <summary>
/// Reads an iTerm2 inline image (<c>OSC 1337;File=key=value;…:base64</c>) as it streams, the way
/// @xterm/addon-image 0.9.0's <c>IIPHandler</c> does: header fields, the base64 body (strict
/// alphabet, bounded by the declared <c>size</c>), the image's own dimensions (PNG, JPEG, GIF) and
/// the size it is drawn at. Local, not in the fork. Keeps only a bounded decoded prefix — enough
/// for the dimensions of every PNG and GIF and of a JPEG whose frame header is near the start.
/// </summary>
internal sealed class InlineImageDecoder
{
    /// <summary>Longest header field (<c>MAX_FIELDCHARS</c>).</summary>
    private const int MaxFieldChars = 1024;

    /// <summary>Decoded bytes kept for reading the dimensions.</summary>
    public const int PrefixBytes = 64 * 1024;

    private static readonly Regex SizePattern = new("^((auto)|(\\d+?((px)|(%)){0,1}))$", RegexOptions.CultureInvariant);

    private enum HeaderState { Key, Value, End }

    private HeaderState _state;
    private readonly StringBuilder _field = new();
    private string _key = string.Empty;

    // Header fields, defaults as DEFAULT_HEADER.
    public long Size { get; private set; }
    public long Inline { get; private set; }
    public string Width { get; private set; } = "auto";
    public string HeightSpec { get; private set; } = "auto";
    public long PreserveAspectRatio { get; private set; } = 1;

    public bool Aborted { get; private set; }

    private readonly byte[] _prefix = new byte[PrefixBytes];
    private int _prefixLength;
    private long _decoded;
    private int _quad;
    private int _quadCount;
    private int _padding;

    public void Reset()
    {
        _state = HeaderState.Key;
        _field.Clear();
        _key = string.Empty;
        Size = 0;
        Inline = 0;
        Width = "auto";
        HeightSpec = "auto";
        PreserveAspectRatio = 1;
        Aborted = false;
        _prefixLength = 0;
        _decoded = 0;
        _quad = 0;
        _quadCount = 0;
        _padding = 0;
    }

    public void Put(int c)
    {
        if (Aborted) return;
        if (_state == HeaderState.End)
        {
            PutBase64(c);
            return;
        }

        switch (c)
        {
            case ';':
                if (!StoreValue()) { Aborted = true; return; }
                _state = HeaderState.Key;
                _field.Clear();
                break;
            case '=':
                if (_state == HeaderState.Key)
                {
                    if (_field.Length == 0) { Aborted = true; return; }
                    _key = _field.ToString();
                    _state = HeaderState.Value;
                    _field.Clear();
                }
                else
                {
                    if (!Append(c)) return;
                }
                break;
            case ':':
                if (_state == HeaderState.Value && !StoreValue()) { Aborted = true; return; }
                _state = HeaderState.End;
                // The addon refuses anything not inline, without a size, or over its limit.
                if (Inline == 0 || Size <= 0 || Size > TerminalImages.InlineImageSizeLimit)
                    Aborted = true;
                break;
            default:
                Append(c);
                break;
        }
    }

    private bool Append(int c)
    {
        if (_field.Length >= MaxFieldChars)
        {
            Aborted = true;
            return false;
        }
        if (c < 0x10000) _field.Append((char)c);
        else _field.Append(char.ConvertFromUtf32(c));
        return true;
    }

    /// <summary>The value just read belongs to the LAST key named (the addon keeps it across fields).</summary>
    private bool StoreValue()
    {
        if (_key.Length == 0) return false;
        var v = _field.ToString();
        switch (_key)
        {
            case "inline": if (!ToInt(v, out var i)) return false; Inline = i; break;
            case "size": if (!ToInt(v, out var s)) return false; Size = s; break;
            case "preserveAspectRatio": if (!ToInt(v, out var p)) return false; PreserveAspectRatio = p; break;
            case "width": if (!SizePattern.IsMatch(v)) return false; Width = v; break;
            case "height": if (!SizePattern.IsMatch(v)) return false; HeightSpec = v; break;
            case "name": if (!IsAtobDecodable(v)) return false; break;
        }
        return true;
    }

    private static bool ToInt(string v, out long value)
    {
        value = 0;
        foreach (var ch in v)
        {
            if (ch < '0' || ch > '9') return false;
            value = value > (long.MaxValue - 9) / 10 ? long.MaxValue : value * 10 + (ch - '0');
        }
        return true;
    }

    /// <summary>What the browser's <c>atob</c> accepts (the addon decodes <c>name</c> with it, and a throw aborts).</summary>
    private static bool IsAtobDecodable(string v)
    {
        var count = 0;
        var sb = new StringBuilder(v.Length);
        foreach (var ch in v)
            if (ch is not (' ' or '\t' or '\n' or '\f' or '\r')) sb.Append(ch);
        var s = sb.ToString();
        if (s.Length % 4 == 0)
        {
            if (s.EndsWith("==")) s = s[..^2];
            else if (s.EndsWith('=')) s = s[..^1];
        }
        if (s.Length % 4 == 1) return false;
        foreach (var ch in s)
        {
            if (!IsBase64Char(ch)) return false;
            count++;
        }
        return true;
    }

    private static bool IsBase64Char(int ch) =>
        ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/';

    private static int Base64Value(int ch) => ch switch
    {
        >= 'A' and <= 'Z' => ch - 'A',
        >= 'a' and <= 'z' => ch - 'a' + 26,
        >= '0' and <= '9' => ch - '0' + 52,
        '+' => 62,
        _ => 63,
    };

    private void PutBase64(int c)
    {
        if (c == '=')
        {
            if (_quadCount < 2) { Aborted = true; return; }
            _padding++;
            if (_quadCount + _padding > 4) { Aborted = true; return; }
            return;
        }
        if (_padding > 0 || !IsBase64Char(c)) { Aborted = true; return; }
        _quad = (_quad << 6) | Base64Value(c);
        if (++_quadCount == 4)
        {
            Emit((byte)(_quad >> 16));
            Emit((byte)(_quad >> 8));
            Emit((byte)_quad);
            _quad = 0;
            _quadCount = 0;
        }
    }

    private void Emit(byte b)
    {
        if (Aborted) return;
        if (++_decoded > Size)
        {
            Aborted = true; // more data than the header declared
            return;
        }
        if (_prefixLength < _prefix.Length) _prefix[_prefixLength++] = b;
    }

    /// <summary>Flushes a final partial group. False when the body is malformed.</summary>
    public bool Finish()
    {
        if (Aborted) return false;
        switch (_quadCount)
        {
            case 0: break;
            case 1: Aborted = true; return false;
            case 2: Emit((byte)(_quad >> 4)); break;
            case 3:
                Emit((byte)(_quad >> 10));
                Emit((byte)(_quad >> 2));
                break;
        }
        _quadCount = 0;
        return !Aborted && _decoded > 0;
    }

    public ReadOnlySpan<byte> Prefix => _prefix.AsSpan(0, _prefixLength);

    /// <summary>The image's own pixel size (<c>imageType</c> in IIPMetrics.ts), or false when unsupported.</summary>
    public static bool TryReadDimensions(ReadOnlySpan<byte> d, out long width, out long height)
    {
        width = height = 0;
        if (d.Length < 24) return false;
        if (d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47 && d[4] == 0x0D && d[5] == 0x0A
            && d[6] == 0x1A && d[7] == 0x0A && d[12] == 0x49 && d[13] == 0x48 && d[14] == 0x44 && d[15] == 0x52)
        {
            width = (int)((uint)d[16] << 24 | (uint)d[17] << 16 | (uint)d[18] << 8 | d[19]);
            height = (int)((uint)d[20] << 24 | (uint)d[21] << 16 | (uint)d[22] << 8 | d[23]);
            return true;
        }
        if (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF)
        {
            (width, height) = JpegSize(d);
            return true;
        }
        if (d[0] == 0x47 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x38 && (d[4] == 0x37 || d[4] == 0x39) && d[5] == 0x61)
        {
            width = d[7] << 8 | d[6];
            height = d[9] << 8 | d[8];
            return true;
        }
        return false;
    }

    /// <summary>True when the dimensions could depend on bytes past the prefix (a JPEG whose frame header was not found in it).</summary>
    public static bool NeedsMoreForDimensions(ReadOnlySpan<byte> d) =>
        d.Length >= 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF && JpegSize(d) == (0, 0);

    private static (long, long) JpegSize(ReadOnlySpan<byte> d)
    {
        var len = d.Length;
        var i = 4;
        if (i + 1 >= len) return (0, 0);
        var blockLength = d[i] << 8 | d[i + 1];
        while (true)
        {
            i += blockLength;
            if (i >= len) return (0, 0);
            if (d[i] != 0xFF) return (0, 0);
            if (i + 1 < len && (d[i + 1] == 0xC0 || d[i + 1] == 0xC2))
            {
                if (i + 8 < len)
                    return (d[i + 7] << 8 | d[i + 8], d[i + 5] << 8 | d[i + 6]);
                return (0, 0);
            }
            i += 2;
            if (i + 1 >= len) return (0, 0);
            blockLength = d[i] << 8 | d[i + 1];
            if (blockLength == 0) return (0, 0); // the addon would loop forever here; nothing is drawn either way
        }
    }

    /// <summary>
    /// The size the image is drawn at (<c>IIPHandler._resize</c>), before flooring.
    /// </summary>
    public (double Width, double Height) Resize(double w, double h, double cw, double ch, int cols, int rows)
    {
        var width = cw * cols;
        var height = ch * rows;
        var rw = Dim(Width, width, cw);
        var rh = Dim(HeightSpec, height, ch);
        if (rw == 0 && rh == 0)
        {
            var wf = width / w;
            var hf = (height - ch) / h;
            var f = Math.Min(wf, hf);
            return f < 1 ? (w * f, h * f) : (w, h);
        }
        if (rw == 0) return (w * rh / h, rh);
        return PreserveAspectRatio != 0 || rh == 0 ? (rw, h * rw / w) : (rw, rh);
    }

    private static double Dim(string s, double total, double cdim)
    {
        if (s == "auto") return 0;
        if (s.EndsWith('%')) return ParseInt(s[..^1]) * total / 100;
        if (s.EndsWith("px")) return ParseInt(s[..^2]);
        return ParseInt(s) * cdim;
    }

    private static double ParseInt(string digits) =>
        double.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
}
