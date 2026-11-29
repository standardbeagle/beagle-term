using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Imaging;

/// <summary>
/// The window screenshot's dependency-free PNG encoder and downscale (<see cref="PngImage"/>): the
/// output is decoded here by hand — chunk walk, CRC check, IDAT inflate, filter-0 rows — so the test
/// proves a real decoder would read the pixels that went in.
/// </summary>
public sealed class PngImageTests
{
    private sealed record Decoded(int Width, int Height, byte BitDepth, byte ColorType, byte[] Rgb, List<string> Chunks);

    private static Decoded Decode(byte[] png)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        var pos = 8;
        int w = 0, h = 0;
        byte depth = 0, type = 0;
        using var idat = new MemoryStream();
        var chunks = new List<string>();
        while (pos < png.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var name = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, len);
            var crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + len));
            Assert.Equal(PngImage.Crc32.Compute(png.AsSpan(pos + 4, 4 + len)), crc);
            chunks.Add(name);
            if (name == "IHDR")
            {
                w = BinaryPrimitives.ReadInt32BigEndian(data);
                h = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                depth = data[8];
                type = data[9];
            }
            else if (name == "IDAT") idat.Write(data);
            pos += 12 + len;
        }
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var bytes = raw.ToArray();
        Assert.Equal(h * (1 + w * 3), bytes.Length);
        var rgb = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            Assert.Equal(0, bytes[y * (1 + w * 3)]); // filter type none
            Array.Copy(bytes, y * (1 + w * 3) + 1, rgb, y * w * 3, w * 3);
        }
        return new Decoded(w, h, depth, type, rgb, chunks);
    }

    private static PngImage Solid(int w, int h, byte b, byte g, byte r)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 0; }
        return new PngImage(px, w, h);
    }

    [Fact]
    public void Crc32_MatchesTheKnownCheckValue()
    {
        Assert.Equal(0xCBF43926u, PngImage.Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void Encode_RoundTripsSizeAndEveryPixel_AsRgb()
    {
        const int w = 7, h = 5;
        var px = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                px[i] = (byte)(x * 30);      // B
                px[i + 1] = (byte)(y * 40);  // G
                px[i + 2] = (byte)(x + y);   // R
                px[i + 3] = 0;               // a DIB's alpha is often zero; it must not matter
            }
        var decoded = Decode(new PngImage(px, w, h).EncodePng());

        Assert.Equal(["IHDR", "IDAT", "IEND"], decoded.Chunks);
        Assert.Equal((w, h, (byte)8, (byte)2), (decoded.Width, decoded.Height, decoded.BitDepth, decoded.ColorType));
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var o = (y * w + x) * 3;
                Assert.Equal((byte)(x + y), decoded.Rgb[o]);
                Assert.Equal((byte)(y * 40), decoded.Rgb[o + 1]);
                Assert.Equal((byte)(x * 30), decoded.Rgb[o + 2]);
            }
    }

    [Fact]
    public void Downscale_KeepsTheAspect_AndAveragesTheBox()
    {
        // 4x2 → 2x1: the left box is black + white columns, so mid grey; the right box is all red.
        var px = new byte[4 * 2 * 4];
        void Set(int x, int y, byte b, byte g, byte r) { var i = (y * 4 + x) * 4; px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255; }
        for (var y = 0; y < 2; y++)
        {
            Set(0, y, 0, 0, 0); Set(1, y, 255, 255, 255);
            Set(2, y, 0, 0, 255); Set(3, y, 0, 0, 255);
        }
        var small = new PngImage(px, 4, 2).DownscaleToWidth(2);
        Assert.Equal((2, 1), (small.Width, small.Height));
        Assert.Equal(new byte[] { 128, 128, 128, 255, 0, 0, 255, 255 }, small.Bgra);

        var wide = Solid(3000, 1000, 1, 2, 3).DownscaleToWidth(1600);
        Assert.Equal((1600, 533), (wide.Width, wide.Height));
        Assert.All(Enumerable.Range(0, 16), i => Assert.Equal(new byte[] { 1, 2, 3, 0 }[i % 4], wide.Bgra[i]));
    }

    [Fact]
    public void Downscale_OfAnImageThatFits_IsTheSameImage()
    {
        var img = Solid(100, 50, 9, 9, 9);
        Assert.Same(img, img.DownscaleToWidth(100));
        Assert.Same(img, img.DownscaleToWidth(4096));
    }

    [Fact]
    public void APixelBufferOfTheWrongSize_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => new PngImage(new byte[10], 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PngImage([], 0, 1));
    }
}
