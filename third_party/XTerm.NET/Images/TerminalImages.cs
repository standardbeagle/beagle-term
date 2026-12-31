using System.Buffers;
using XTerm.Parser;

namespace XTerm.Images;

/// <summary>A tile of an image on one cell, packed into the long a <see cref="Buffer.BufferLine"/> keeps per column.</summary>
public static class ImageTile
{
    public static long Pack(int imageId, int tileIndex) => ((long)imageId << 32) | (uint)tileIndex;
    public static int ImageId(long tile) => (int)(tile >> 32);
    public static int TileIndex(long tile) => (int)(tile & 0xFFFFFFFF);
}

/// <summary>One placed image: where its tiles say it is, and the sequence that drew it when it was small enough to keep.</summary>
public sealed class TerminalImage
{
    internal TerminalImage(int id, int pixelWidth, int pixelHeight, int cols, int rows,
        int layer, bool scrolling, byte[]? sequence)
    {
        Id = id;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        Cols = cols;
        Rows = rows;
        Layer = layer;
        Scrolling = scrolling;
        Sequence = sequence;
    }

    public int Id { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }
    /// <summary>Tile columns: <c>ceil(PixelWidth / cell width)</c>. Tile index = row × Cols + col.</summary>
    public int Cols { get; }
    public int Rows { get; }
    /// <summary>Drawn on an alternate screen; dropped when it is left (the addon's wipeAlternate).</summary>
    public bool Alternate => Layer != 0;
    /// <summary>
    /// The screen it was drawn on: 0 for the normal screen, otherwise the alternate screen's own
    /// number, so the images of a nested alternate screen's saved layer survive under it
    /// (Terminal.AltScreenStack.cs).
    /// </summary>
    public int Layer { get; }
    /// <summary>Drawn with sixel scrolling on (at the cursor) rather than off (at the top-left).</summary>
    public bool Scrolling { get; }
    /// <summary>The complete escape sequence that drew it (ASCII), or null when it was over the capture bound.</summary>
    public byte[]? Sequence { get; internal set; }
}

/// <summary>
/// Inline images on a <see cref="Terminal"/>, placed exactly as @xterm/addon-image 0.9.0 places
/// them (behind the window's <c>iterm-image.ts</c>, see <see cref="InlineImageDecoder"/>) so that text written after an image lands on the same rows here as in the window. Local,
/// not in the fork.
/// </summary>
/// <remarks>
/// <para>
/// An image's tiles live on the buffer's lines (<see cref="Buffer.BufferLine.GetImageTile"/>), so
/// they scroll, are overwritten and are erased with the cells under them, exactly as the addon's
/// tiles do in xterm.js's extended cell attributes. This registry keeps what a line cannot: the
/// image's geometry and, within <see cref="MaxCaptureBytes"/>, the sequence that drew it, so
/// <see cref="TerminalSerializer"/> can draw it again on a reattach.
/// </para>
/// <para>
/// Bounds (AGENTS.md, Security requirements §2): one capture keeps at most
/// <see cref="MaxCaptureBytes"/> — past that the payload is released and only the scan that sizes
/// the image continues, so the cursor still advances; the registry keeps at most
/// <see cref="MaxRetainedBytes"/> of sequences and <see cref="MaxImages"/> images, oldest evicted.
/// </para>
/// </remarks>
public sealed class TerminalImages
{
    /// <summary>DECSET/DECRST 80: the addon's sixel scrolling switch (set = scrolling OFF).</summary>
    public const int SixelScrollingMode = 80;

    /// <summary>The addon's <c>pixelLimit</c> default: larger images are refused.</summary>
    public const long PixelLimit = 16_777_216;

    /// <summary>The addon's <c>sixelSizeLimit</c> default: a sixel payload over it is aborted.</summary>
    public const long SixelSizeLimit = 25_000_000;

    /// <summary>The addon's <c>iipSizeLimit</c> default: an inline image with more bytes is refused.</summary>
    public const long InlineImageSizeLimit = 20_000_000;

    /// <summary>Most bytes of one image sequence kept for re-emission.</summary>
    public const int MaxCaptureBytes = 4 * 1024 * 1024;

    /// <summary>Most bytes of image sequences one terminal keeps.</summary>
    public const long MaxRetainedBytes = 8 * 1024 * 1024;

    /// <summary>Most images one terminal tracks.</summary>
    public const int MaxImages = 64;

    /// <summary>Accepted cell pixel sizes; anything else is "unknown".</summary>
    public const double MinCellPixels = 1, MaxCellPixels = 512;

    private readonly Terminal _terminal;
    private readonly SortedDictionary<int, TerminalImage> _images = new();
    private long _retainedBytes;
    private int _lastId;

    internal TerminalImages(Terminal terminal)
    {
        _terminal = terminal;
        SixelHandler = new SixelCapture(this);
        InlineImageHandler = new InlineImageCapture(this);
    }

    internal IDcsHandler SixelHandler { get; }
    internal IOscStreamHandler InlineImageHandler { get; }

    /// <summary>The window's cell size in CSS pixels, or 0 when unknown.</summary>
    public double CellWidth { get; private set; }
    public double CellHeight { get; private set; }
    public bool HasCellSize => CellWidth > 0 && CellHeight > 0;

    /// <summary>Sixel scrolling (DECRST 80, the default) or not (DECSET 80).</summary>
    public bool SixelScrolling { get; set; } = true;

    /// <summary>Images tracked, oldest first.</summary>
    public IReadOnlyCollection<TerminalImage> All => _images.Values;

    /// <summary>Bytes of retained sequences.</summary>
    public long RetainedBytes => _retainedBytes;

    /// <summary>True for a size this terminal will use: finite and within [1, 512] CSS pixels on both axes.</summary>
    public static bool IsValidCellSize(double width, double height) =>
        double.IsFinite(width) && double.IsFinite(height)
        && width >= MinCellPixels && width <= MaxCellPixels
        && height >= MinCellPixels && height <= MaxCellPixels;

    /// <summary>
    /// Sets the window's cell size in CSS pixels (xterm.js <c>dimensions.css.cell</c>, unrounded —
    /// the addon divides by exactly this). An invalid size makes it unknown again.
    /// </summary>
    public void SetCellSize(double width, double height)
    {
        if (IsValidCellSize(width, height))
        {
            CellWidth = width;
            CellHeight = height;
        }
        else
        {
            CellWidth = CellHeight = 0;
        }
    }

    /// <summary>
    /// The window would put this image on as many cells as it was placed on. Asked of the cells and not of their size:
    /// xterm rounds a cell's width to the whole row, so one font measures a hair different from one window to the next.
    /// </summary>
    internal bool CoversTheSameCells(TerminalImage image) => HasCellSize
        && (int)Math.Ceiling(image.PixelWidth / CellWidth) == image.Cols
        && (int)Math.Ceiling(image.PixelHeight / CellHeight) == image.Rows;

    public TerminalImage? Get(int id) => _images.TryGetValue(id, out var image) ? image : null;

    /// <summary>RIS and DECSTR: scrolling back on, every image forgotten (the addon's reset).</summary>
    public void Reset()
    {
        SixelScrolling = true;
        Clear();
    }

    /// <summary>Forgets every image. Tiles left on lines refer to nothing and are ignored.</summary>
    public void Clear()
    {
        _images.Clear();
        _retainedBytes = 0;
    }

    /// <summary>A nested alternate screen was left or dropped: its images go with it.</summary>
    internal void RemoveLayer(int layer)
    {
        if (layer == 0) return;
        List<int>? gone = null;
        foreach (var image in _images.Values)
            if (image.Layer == layer) (gone ??= new()).Add(image.Id);
        if (gone is not null)
            foreach (var id in gone) Remove(id);
    }

    /// <summary>The active screen changed between normal and alternate: alternate-screen images go (the addon's wipeAlternate).</summary>
    internal void OnBufferChanged()
    {
        List<int>? gone = null;
        foreach (var image in _images.Values)
            if (image.Alternate) (gone ??= new()).Add(image.Id);
        if (gone is not null)
            foreach (var id in gone) Remove(id);
    }

    private void Remove(int id)
    {
        if (_images.Remove(id, out var image) && image.Sequence is not null)
            _retainedBytes -= image.Sequence.Length;
    }

    /// <summary>A zero-width sixel with a height: the addon moves the cursor as if it had drawn one.</summary>
    internal void AdvanceCursor(int pixelHeight)
    {
        if (!HasCellSize || !SixelScrolling) return;
        var rows = (int)Math.Ceiling(pixelHeight / CellHeight);
        for (var i = 1; i < rows; i++) _terminal.ImageLineFeed();
    }

    /// <summary>
    /// Places an image of <paramref name="pixelWidth"/> × <paramref name="pixelHeight"/> CSS
    /// pixels at the cursor (<c>ImageStorage.addImage</c>): tiles on every cell it covers, a line
    /// feed per row in scrolling mode, the cursor left where the addon leaves it.
    /// </summary>
    internal void Place(int pixelWidth, int pixelHeight, byte[]? sequence)
    {
        if (!HasCellSize || pixelWidth <= 0 || pixelHeight <= 0) return;

        var cols = (int)Math.Ceiling(pixelWidth / CellWidth);
        var rows = (int)Math.Ceiling(pixelHeight / CellHeight);
        var buffer = _terminal.Buffer;
        var termCols = _terminal.Cols;
        var termRows = _terminal.Rows;
        var originX = buffer.X;
        var originY = buffer.Y;
        var offset = originX;
        var scrolling = SixelScrolling;
        var id = ++_lastId;

        if (!scrolling)
        {
            buffer.SetCursorRaw(0, 0);
            offset = 0;
        }

        for (var row = 0; row < rows; row++)
        {
            var line = buffer.Lines[buffer.YBase + buffer.Y];
            if (line is not null)
            {
                for (var col = 0; col < cols; col++)
                {
                    if (offset + col >= termCols) break;
                    line.SetImageTile(offset + col, ImageTile.Pack(id, row * cols + col));
                }
            }
            if (scrolling)
            {
                if (row < rows - 1) _terminal.ImageLineFeed();
            }
            else
            {
                if (buffer.Y + 1 >= termRows) break;
                buffer.SetCursorRaw(buffer.X, buffer.Y + 1);
            }
            buffer.SetCursorRaw(offset, buffer.Y);
        }

        if (scrolling) buffer.SetCursorRaw(offset, buffer.Y);
        else buffer.SetCursorRaw(originX, originY);

        // Images every tile of which has since been overwritten are gone (the addon drops them
        // on each add as well); then the new one, then the bounds.
        SweepUnreferenced();
        var image = new TerminalImage(id, pixelWidth, pixelHeight, cols, rows,
            _terminal.ActiveImageLayer, scrolling, sequence);
        _images[id] = image;
        if (sequence is not null) _retainedBytes += sequence.Length;
        while (_images.Count > MaxImages || _retainedBytes > MaxRetainedBytes)
        {
            var oldest = _images.Keys.First();
            if (oldest == id && _images.Count == 1)
            {
                // The new image alone is over budget: keep its placement, not its bytes.
                _retainedBytes -= image.Sequence?.Length ?? 0;
                image.Sequence = null;
                break;
            }
            Remove(oldest);
        }
    }

    /// <summary>Drops images with no tile left on either screen.</summary>
    private void SweepUnreferenced()
    {
        if (_images.Count == 0) return;
        var seen = new HashSet<int>();
        // Every screen, the saved alternate ones included: an image under a nested full-screen
        // program is still owed to its screen when that program exits.
        foreach (var buffer in _terminal.BuffersForImages()) Collect(buffer, seen);
        List<int>? gone = null;
        foreach (var id in _images.Keys)
            if (!seen.Contains(id)) (gone ??= new()).Add(id);
        if (gone is not null)
            foreach (var id in gone) Remove(id);
    }

    private static void Collect(Buffer.TerminalBuffer buffer, HashSet<int> seen)
    {
        var lines = buffer.Lines;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line is null || !line.HasImageTiles) continue;
            for (var c = 0; c < line.Length; c++)
            {
                var tile = line.GetImageTile(c);
                if (tile != 0) seen.Add(ImageTile.ImageId(tile));
            }
        }
    }

    /// <summary>A growable ASCII buffer with a hard cap, rented from the shared pool.</summary>
    private sealed class Capture
    {
        private byte[]? _buffer;
        private int _length;

        public bool Overflowed { get; private set; }

        public void Begin(string prefix)
        {
            Release();
            Overflowed = false;
            foreach (var c in prefix) Append(c);
        }

        public void Append(int code)
        {
            if (Overflowed) return;
            // Only ASCII is re-emitted byte for byte; anything else is not a payload either
            // protocol can carry, so the image is not kept (its placement still is).
            if (code > 0x7F || _length >= MaxCaptureBytes)
            {
                Overflowed = true;
                Release();
                return;
            }
            if (_buffer is null || _length == _buffer.Length)
            {
                var next = ArrayPool<byte>.Shared.Rent(Math.Min(MaxCaptureBytes, Math.Max(4096, _length * 2)));
                if (_buffer is not null)
                {
                    _buffer.AsSpan(0, _length).CopyTo(next);
                    ArrayPool<byte>.Shared.Return(_buffer);
                }
                _buffer = next;
            }
            _buffer[_length++] = (byte)code;
        }

        public ReadOnlySpan<byte> Data => _buffer is null ? default : _buffer.AsSpan(0, _length);

        /// <summary>The captured sequence plus <paramref name="suffix"/>, or null when it did not fit.</summary>
        public byte[]? Take(string suffix)
        {
            byte[]? result = null;
            if (!Overflowed && _buffer is not null && _length + suffix.Length <= MaxCaptureBytes)
            {
                result = new byte[_length + suffix.Length];
                _buffer.AsSpan(0, _length).CopyTo(result);
                for (var i = 0; i < suffix.Length; i++) result[_length + i] = (byte)suffix[i];
            }
            Release();
            return result;
        }

        public void Release()
        {
            if (_buffer is not null) ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;
            _length = 0;
        }
    }

    /// <summary>DCS … q: sixel. Sized by <see cref="SixelScanner"/>, kept by a <see cref="Capture"/>.</summary>
    private sealed class SixelCapture : IDcsHandler
    {
        private readonly TerminalImages _owner;
        private readonly SixelScanner _scanner = new();
        private readonly Capture _capture = new();
        private long _size;
        private bool _aborted;

        public SixelCapture(TerminalImages owner) => _owner = owner;

        public bool Hook(string collect, Params parameters, int finalChar)
        {
            // The addon registers { final: 'q' } only: no private marker, no intermediates.
            if (finalChar != 'q' || collect.Length != 0) return false;
            _scanner.Reset();
            _size = 0;
            _aborted = false;
            var intro = new System.Text.StringBuilder("\u001bP");
            for (var i = 0; i < parameters.Length; i++)
            {
                if (i > 0) intro.Append(';');
                intro.Append(parameters.GetParam(i, 0));
            }
            intro.Append('q');
            _capture.Begin(intro.ToString());
            return true;
        }

        public void Put(int code)
        {
            if (_aborted) return;
            if (++_size > SixelSizeLimit)
            {
                _aborted = true;
                _capture.Release();
                return;
            }
            _scanner.Put(code);
            if (_scanner.Aborted)
            {
                _aborted = true;
                _capture.Release();
                return;
            }
            _capture.Append(code);
        }

        public void Unhook(bool success)
        {
            if (_aborted || !success)
            {
                _capture.Release();
                return;
            }
            var w = _scanner.Width;
            var h = _scanner.Height;
            if (w == 0 || h == 0)
            {
                _capture.Release();
                if (h > 0) _owner.AdvanceCursor(h);
                return;
            }
            _owner.Place(w, h, _capture.Take("\u001b\\"));
        }
    }

    /// <summary>OSC 1337;File=…: iTerm2 inline image.</summary>
    private sealed class InlineImageCapture : IOscStreamHandler
    {
        private readonly TerminalImages _owner;
        private readonly InlineImageDecoder _decoder = new();
        private readonly Capture _capture = new();

        public InlineImageCapture(TerminalImages owner) => _owner = owner;

        public void Start()
        {
            _decoder.Reset();
            _capture.Begin("\u001b]" + EscapeSequenceParser.InlineImageOscPrefix);
        }

        public void Put(int code)
        {
            if (_decoder.Aborted) return;
            _decoder.Put(code);
            if (_decoder.Aborted) _capture.Release();
            else _capture.Append(code);
        }

        public void End(bool success)
        {
            if (!success || !_decoder.Finish())
            {
                _capture.Release();
                return;
            }

            if (!_decoder.TryReadTiffDimensions(out var w, out var h)
                && !InlineImageDecoder.TryReadDimensions(_decoder.Prefix, out w, out h)
                || (InlineImageDecoder.NeedsMoreForDimensions(_decoder.Prefix) && !TryDimensionsFromCapture(out w, out h)))
            {
                _capture.Release();
                return;
            }

            if (!(w > 0 && h > 0 && w * h < PixelLimit) || !_owner.HasCellSize)
            {
                _capture.Release();
                return;
            }

            var (rw, rh) = _decoder.Resize(w, h, _owner.CellWidth, _owner.CellHeight,
                _owner._terminal.Cols, _owner._terminal.Rows);
            var fw = Math.Floor(rw);
            var fh = Math.Floor(rh);
            if (!(fw >= 1 && fh >= 1 && fw * fh < PixelLimit))
            {
                _capture.Release();
                return;
            }
            _owner.Place((int)fw, (int)fh, _capture.Take("\u0007"));
        }

        /// <summary>A JPEG whose frame header is past the prefix: decode the whole kept body, when it was kept.</summary>
        private bool TryDimensionsFromCapture(out long w, out long h)
        {
            w = h = 0;
            if (_capture.Overflowed) return false;
            var data = _capture.Data;
            var colon = data.IndexOf((byte)':');
            if (colon < 0) return false;
            var body = data[(colon + 1)..];
            var bytes = new byte[(body.Length + 3) / 4 * 3];
            if (!System.Buffers.Text.Base64.IsValid(body)) return false;
            var status = System.Buffers.Text.Base64.DecodeFromUtf8(body, bytes, out _, out var written);
            if (status != OperationStatus.Done) return false;
            return InlineImageDecoder.TryReadDimensions(bytes.AsSpan(0, written), out w, out h) && (w, h) != (0, 0);
        }
    }
}
