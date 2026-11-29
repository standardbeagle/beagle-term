namespace XTerm.Images;

/// <summary>
/// Works out a sixel image's pixel size from its data as it streams, the way @xterm/addon-image
/// 0.9.0's decoder (the <c>sixel</c> package, <c>truncate: true</c>) reports it — without decoding
/// a single pixel. Local, not in the fork.
/// </summary>
/// <remarks>
/// Two modes, decided at the first sixel data byte:
/// <list type="bullet">
/// <item>Raster attributes (<c>"Pan;Pad;Ph;Pv</c>) with a nonzero width and height seen before
/// any data: the image is exactly <c>Ph × Pv</c> (width capped at <see cref="MaxWidth"/>),
/// whatever the data draws.</item>
/// <item>Otherwise: the width is the widest band, the height six pixels per finished band
/// (<c>-</c>) plus, when the pending band has drawn anything, its highest set bit.</item>
/// </list>
/// Exceeding the decoder's memory limit (<see cref="TerminalImages.PixelLimit"/> pixels) aborts
/// the image there: the addon draws nothing and moves nothing.
/// </remarks>
internal sealed class SixelScanner
{
    /// <summary>The decoder's widest band (<c>LIMITS.MAX_WIDTH</c>): pixels past it are dropped.</summary>
    public const int MaxWidth = 16380;

    private enum Sub { Data, Repeat, Color, Raster }

    private Sub _sub;
    private bool _rasterAllowed;
    private readonly int[] _raster = new int[4];
    private int _rasterIndex;
    private int _repeat;
    private int _mode; // 0 undecided, 1 bands, 2 raster
    private int _x;
    private int _bandWidth;
    private int _bandHeight;
    private int _bands;
    private int _maxWidth;
    private long _bandPixels;

    public bool Aborted { get; private set; }

    public void Reset()
    {
        _sub = Sub.Data;
        _rasterAllowed = true;
        Array.Clear(_raster);
        _rasterIndex = 0;
        _repeat = 0;
        _mode = 0;
        _x = 0;
        _bandWidth = 0;
        _bandHeight = 0;
        _bands = 0;
        _maxWidth = 0;
        _bandPixels = 0;
        Aborted = false;
    }

    public int Width => _mode switch
    {
        2 => Math.Min(_raster[2], MaxWidth),
        1 => Math.Max(_maxWidth, _bandWidth),
        _ => 0,
    };

    public int Height => _mode switch
    {
        2 => _raster[3],
        1 => _bands * 6 + (_bandWidth > 0 ? _bandHeight : 0),
        _ => 0,
    };

    public void Put(int c)
    {
        if (Aborted) return;

        // Parameter sub-states consume digits and ';', and hand anything else back to Data.
        if (_sub != Sub.Data)
        {
            if (c >= '0' && c <= '9')
            {
                var d = c - '0';
                switch (_sub)
                {
                    case Sub.Repeat: _repeat = Accumulate(_repeat, d); break;
                    case Sub.Raster:
                        if (_rasterIndex < 4) _raster[_rasterIndex] = Accumulate(_raster[_rasterIndex], d);
                        break;
                }
                return;
            }
            if (c == ';')
            {
                if (_sub == Sub.Raster) _rasterIndex++;
                return;
            }
            _sub = Sub.Data;
        }

        if (c >= 0x3F && c <= 0x7E)
        {
            Decide();
            if (Aborted) return;
            var n = _repeat > 0 ? _repeat : 1;
            _repeat = 0;
            _x = (int)Math.Min((long)_x + n, MaxWidth);
            if (_x > _bandWidth) _bandWidth = _x;
            var bits = c - 0x3F;
            if (bits != 0)
            {
                var top = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)bits);
                if (top > _bandHeight) _bandHeight = top;
            }
            return;
        }

        switch (c)
        {
            case '!':
                _rasterAllowed = false;
                _repeat = 0;
                _sub = Sub.Repeat;
                break;
            case '#':
                _sub = Sub.Color;
                break;
            case '"':
                if (_rasterAllowed)
                {
                    Array.Clear(_raster);
                    _rasterIndex = 0;
                    _sub = Sub.Raster;
                }
                else
                {
                    _sub = Sub.Color; // a late raster attribute is ignored, parameters and all
                }
                break;
            case '$':
                Decide();
                _x = 0;
                break;
            case '-':
                Decide();
                if (Aborted) return;
                if (_mode == 1)
                {
                    if (_bandPixels + (long)_bandWidth * 6 > TerminalImages.PixelLimit)
                    {
                        Aborted = true;
                        return;
                    }
                    _bandPixels += (long)_bandWidth * 6;
                    if (_bandWidth > _maxWidth) _maxWidth = _bandWidth;
                }
                _bands++;
                _x = 0;
                _bandWidth = 0;
                _bandHeight = 0;
                break;
        }
    }

    private void Decide()
    {
        _rasterAllowed = false;
        if (_mode != 0) return;
        var level2 = _raster[2] > 0 || _raster[3] > 0 || _rasterIndex > 0;
        if (_raster[2] > 0 && _raster[3] > 0)
        {
            _mode = 2;
            if ((long)Math.Min(_raster[2], MaxWidth) * _raster[3] > TerminalImages.PixelLimit)
                Aborted = true;
        }
        else
        {
            _mode = 1;
            if (level2 && (long)Math.Min(_raster[2], MaxWidth) * _raster[3] > TerminalImages.PixelLimit)
                Aborted = true;
        }
    }

    private static int Accumulate(int current, int digit) =>
        current > (int.MaxValue - digit) / 10 ? int.MaxValue : current * 10 + digit;
}
