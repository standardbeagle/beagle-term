using System.Buffers.Binary;
using System.IO.Compression;

namespace BeagleTerm.Utilities;

/// <summary>
/// A 32-bit BGRA bitmap (top-down rows, no padding) and the two things the window screenshot needs
/// done to one: a box-filter downscale and a PNG encoding. Pure and dependency-free — the encoder is
/// IHDR + zlib IDAT + IEND over the BCL's <see cref="ZLibStream"/>, so no imaging package is pulled in
/// for one diagnostic verb.
/// </summary>
public sealed class PngImage
{
    /// <summary>BGRA, <c>Width * 4</c> bytes per row, top row first.</summary>
    public byte[] Bgra { get; }
    public int Width { get; }
    public int Height { get; }

    public PngImage(byte[] bgra, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(bgra);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "An image has at least one pixel");
        if (bgra.LongLength != (long)width * height * 4) throw new ArgumentException("Pixel buffer does not match the size", nameof(bgra));
        Bgra = bgra;
        Width = width;
        Height = height;
    }

    /// <summary>
    /// This image no wider than <paramref name="maxWidth"/>, aspect kept, each output pixel the mean of
    /// the source pixels it covers (a box filter: text stays legible where nearest-neighbour drops
    /// strokes). Returns this instance when it already fits.
    /// </summary>
    public PngImage DownscaleToWidth(int maxWidth)
    {
        if (maxWidth <= 0) throw new ArgumentOutOfRangeException(nameof(maxWidth));
        if (Width <= maxWidth) return this;
        var w = maxWidth;
        var h = Math.Max(1, (int)Math.Round((double)Height * w / Width));
        var dst = new byte[w * h * 4];
        var sum = new long[4];
        for (var y = 0; y < h; y++)
        {
            var sy0 = (int)((long)y * Height / h);
            var sy1 = Math.Max(sy0 + 1, (int)((long)(y + 1) * Height / h));
            for (var x = 0; x < w; x++)
            {
                var sx0 = (int)((long)x * Width / w);
                var sx1 = Math.Max(sx0 + 1, (int)((long)(x + 1) * Width / w));
                Array.Clear(sum);
                for (var sy = sy0; sy < sy1; sy++)
                {
                    var row = sy * Width * 4;
                    for (var sx = sx0; sx < sx1; sx++)
                    {
                        var i = row + sx * 4;
                        sum[0] += Bgra[i]; sum[1] += Bgra[i + 1]; sum[2] += Bgra[i + 2]; sum[3] += Bgra[i + 3];
                    }
                }
                var n = (long)(sy1 - sy0) * (sx1 - sx0);
                var o = (y * w + x) * 4;
                for (var c = 0; c < 4; c++) dst[o + c] = (byte)((sum[c] + n / 2) / n);
            }
        }
        return new PngImage(dst, w, h);
    }

    /// <summary>
    /// The image as a PNG: 8-bit RGB (alpha dropped — a window capture is opaque, and a DIB's alpha
    /// byte is often zero, which would make the picture invisible), filter type 0 on every row.
    /// </summary>
    public byte[] EncodePng()
    {
        using var output = new MemoryStream();
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), Height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // colour type: truecolour (RGB)
        ihdr[10] = 0; // compression: deflate
        ihdr[11] = 0; // filter method 0
        ihdr[12] = 0; // no interlace
        WriteChunk(output, "IHDR", ihdr);

        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
            {
                var line = new byte[1 + Width * 3];
                for (var y = 0; y < Height; y++)
                {
                    line[0] = 0; // filter: none
                    var src = y * Width * 4;
                    for (var x = 0; x < Width; x++)
                    {
                        var s = src + x * 4;
                        var d = 1 + x * 3;
                        line[d] = Bgra[s + 2];
                        line[d + 1] = Bgra[s + 1];
                        line[d + 2] = Bgra[s];
                    }
                    z.Write(line);
                }
            }
            WriteChunk(output, "IDAT", raw.ToArray());
        }
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        var crc = Crc32.Update(Crc32.Update(0xFFFFFFFFu, typeBytes), data) ^ 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    /// <summary>The PNG/zlib CRC-32 (polynomial 0xEDB88320). Exposed for tests.</summary>
    internal static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }

        public static uint Update(uint crc, ReadOnlySpan<byte> data)
        {
            foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        public static uint Compute(ReadOnlySpan<byte> data) => Update(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;
    }
}
