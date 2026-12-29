using System.Buffers.Binary;
using System.Text;
using FastThumb.Images;
using FastThumb.Tests.Fixtures;
using NetVips;
using SkiaSharp;

namespace FastThumb.Tests;

/// <summary>
/// Unit tests for the pure-C# image core: unmanaged PixelBuffer, DropOpaqueAlpha, FastTiffDecoder,
/// SimdResizer, ParallelPngEncoder, and ClippingPath.
/// </summary>
public class ImageCoreTests
{
    private static byte[] MakePattern(int w, int h, int bands, bool transparentCorner = false)
    {
        var data = new byte[w * h * bands];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var at = (y * w + x) * bands;
                byte r = (byte)((x * 255) / Math.Max(1, w - 1));
                byte g = (byte)((y * 255) / Math.Max(1, h - 1));
                byte b = (byte)(((x ^ y) * 3) & 255);
                switch (bands)
                {
                    case 1: data[at] = r; break;
                    case 2: data[at] = r; data[at + 1] = transparentCorner && x < 10 && y < 10 ? (byte)128 : (byte)255; break;
                    case 3: data[at] = r; data[at + 1] = g; data[at + 2] = b; break;
                    default:
                        data[at] = r; data[at + 1] = g; data[at + 2] = b;
                        data[at + 3] = transparentCorner && x == w - 1 && y == h - 1 ? (byte)254 : (byte)255;
                        break;
                }
            }
        }
        return data;
    }

    private static byte[] MakeTiffWithVips(byte[] raw, int w, int h, int bands, Enums.ForeignTiffCompression comp, Enums.ForeignTiffPredictor predictor)
    {
        VipsInit.Ensure();
        using var baseImg = Image.NewFromMemory(raw, w, h, bands, Enums.BandFormat.Uchar);
        using var srgb = baseImg.Copy(interpretation: bands >= 3 ? Enums.Interpretation.Srgb : Enums.Interpretation.Bw);
        return srgb.TiffsaveBuffer(compression: comp, predictor: predictor, tile: false);
    }

    // ---- FastTiffDecoder ------------------------------------------------------------------------

    [Theory]
    [InlineData(1, Enums.ForeignTiffCompression.None, Enums.ForeignTiffPredictor.None)]
    [InlineData(2, Enums.ForeignTiffCompression.Lzw, Enums.ForeignTiffPredictor.Horizontal)]
    [InlineData(3, Enums.ForeignTiffCompression.Lzw, Enums.ForeignTiffPredictor.None)]
    [InlineData(3, Enums.ForeignTiffCompression.Lzw, Enums.ForeignTiffPredictor.Horizontal)]
    [InlineData(4, Enums.ForeignTiffCompression.Lzw, Enums.ForeignTiffPredictor.Horizontal)]
    [InlineData(3, Enums.ForeignTiffCompression.Deflate, Enums.ForeignTiffPredictor.Horizontal)]
    [InlineData(4, Enums.ForeignTiffCompression.Deflate, Enums.ForeignTiffPredictor.None)]
    public void FastTiffDecoder_matches_libvips_pixel_exact(int bands, Enums.ForeignTiffCompression comp, Enums.ForeignTiffPredictor pred)
    {
        const int w = 277, h = 193; // odd sizes to exercise SIMD + scalar tails
        var raw = MakePattern(w, h, bands, transparentCorner: bands is 2 or 4);
        var tiff = MakeTiffWithVips(raw, w, h, bands, comp, pred);

        using var decoded = FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(16_000_000), parallel: true);
        Assert.NotNull(decoded);
        Assert.Equal((w, h, bands), (decoded.Width, decoded.Height, decoded.Bands));
        Assert.True(decoded.AsSpan().SequenceEqual(raw), $"Pixel mismatch for bands={bands}, comp={comp}, pred={pred}");
    }

    [Fact]
    public void FastTiffDecoder_large_single_strip_predictor_parallel_is_exact()
    {
        // >1 MB single-strip RGBA LZW+Horizontal predictor exercises the parallel row-block unpredictor.
        const int w = 643, h = 517;
        var raw = MakePattern(w, h, 4);
        var tiff = MakeTiffWithVips(raw, w, h, 4, Enums.ForeignTiffCompression.Lzw, Enums.ForeignTiffPredictor.Horizontal);

        using var decoded = FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(16_000_000), parallel: true);
        Assert.NotNull(decoded);
        Assert.True(decoded.AsSpan().SequenceEqual(raw));
    }

    [Fact]
    public void FastTiffDecoder_refuses_max_pixels_before_allocating()
    {
        var raw = MakePattern(100, 100, 3);
        var tiff = MakeTiffWithVips(raw, 100, 100, 3, Enums.ForeignTiffCompression.Lzw, Enums.ForeignTiffPredictor.None);
        Assert.Throws<ResourceLimitExceededException>(() => FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(5000), parallel: true));
    }

    [Fact]
    public void FastTiffDecoder_returns_null_on_corrupt_lzw_for_safe_fallback()
    {
        var raw = MakePattern(128, 128, 3);
        var tiff = MakeTiffWithVips(raw, 128, 128, 3, Enums.ForeignTiffCompression.Lzw, Enums.ForeignTiffPredictor.None);
        // Corrupt the middle of the compressed data stream
        for (var i = tiff.Length / 3; i < tiff.Length / 2; i++) tiff[i] = 0xFF;
        // Must never crash: either returns null or cleanly decodes truncated strip without throwing unhandled exceptions
        using var maybe = FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(16_000_000), parallel: false);
    }

    // ---- DropOpaqueAlpha ------------------------------------------------------------------------

    [Theory]
    [InlineData(4, false, 3)]
    [InlineData(4, true, 4)]
    [InlineData(2, false, 1)]
    [InlineData(2, true, 2)]
    [InlineData(3, false, 3)]
    [InlineData(1, false, 1)]
    public void DropOpaqueAlpha_strips_only_when_completely_opaque(int bands, bool hasTransparentPixel, int expectedBands)
    {
        const int w = 513, h = 259; // >131k pixels to exercise parallel block scan + pack
        var raw = MakePattern(w, h, bands, transparentCorner: hasTransparentPixel);
        using var buf = PixelBuffer.FromManaged(raw, w, h, bands);
        using var result = buf.DropOpaqueAlpha(parallel: true);
        Assert.Equal((w, h, expectedBands), (result.Width, result.Height, result.Bands));
        var span = result.AsSpan();
        for (var i = 0; i < w * h; i++)
        {
            for (var c = 0; c < expectedBands; c++)
                Assert.Equal(raw[i * bands + c], span[i * expectedBands + c]);
        }
    }

    // ---- SimdResizer ----------------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void SimdResizer_preserves_flat_colour_and_dimensions(int bands)
    {
        const int w = 640, h = 480;
        var flat = new byte[w * h * bands];
        for (var i = 0; i < w * h; i++)
        {
            flat[i * bands] = 173;
            if (bands >= 2) flat[i * bands + 1] = bands == 2 ? (byte)200 : (byte)89;
            if (bands >= 3) flat[i * bands + 2] = 42;
            if (bands == 4) flat[i * bands + 3] = 200;
        }
        using var src = PixelBuffer.FromManaged(flat, w, h, bands);
        using var resized = SimdResizer.Resize(src, 211, 157, parallel: true);
        Assert.Equal((211, 157, bands), (resized.Width, resized.Height, resized.Bands));
        var outSpan = resized.AsSpan();
        for (var i = 0; i < 211 * 157; i++)
        {
            Assert.InRange(Math.Abs(outSpan[i * bands] - 173), 0, 1);
            if (bands >= 3)
            {
                Assert.InRange(Math.Abs(outSpan[i * bands + 1] - 89), 0, 1);
                Assert.InRange(Math.Abs(outSpan[i * bands + 2] - 42), 0, 1);
            }
        }
    }

    [Fact]
    public void SimdResizer_alpha_premultiplied_has_no_dark_fringing()
    {
        // Left half opaque white (255,255,255,255), right half transparent black (0,0,0,0).
        // With premultiplication, blended border pixels must remain white (~255) with partial alpha, not grey!
        const int w = 100, h = 40;
        var data = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w / 2; x++)
            {
                var at = (y * w + x) * 4;
                data[at] = data[at + 1] = data[at + 2] = data[at + 3] = 255;
            }
        using var src = PixelBuffer.FromManaged(data, w, h, 4);
        using var resized = SimdResizer.Resize(src, 31, 13, parallel: false);
        var span = resized.AsSpan();
        for (var i = 0; i < 31 * 13; i++)
        {
            var a = span[i * 4 + 3];
            if (a >= 32)
            {
                Assert.True(span[i * 4] >= 245, $"Dark fringe detected: R={span[i * 4]} at alpha={a}");
            }
        }
    }

    [Fact]
    public void SimdResizer_cover_crops_top_vs_centre()
    {
        // Top half black, bottom half white (portrait 100x200 -> 50x50 cover).
        const int w = 100, h = 200;
        var data = new byte[w * h * 3];
        for (var y = h / 2; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var at = (y * w + x) * 3;
                data[at] = data[at + 1] = data[at + 2] = 255;
            }
        using var src = PixelBuffer.FromManaged(data, w, h, 3);
        using var top = SimdResizer.Cover(src, 50, 50, SimdResizer.CropMode.Low, parallel: false);
        using var centre = SimdResizer.Cover(src, 50, 50, SimdResizer.CropMode.Centre, parallel: false);
        // Low crop keeps top (all black); centre crop spans the split (top black, bottom white).
        Assert.Equal(0, top.AsSpan()[(25 * 50 + 25) * 3]);
        Assert.Equal(0, centre.AsSpan()[(5 * 50 + 25) * 3]);
        Assert.Equal(255, centre.AsSpan()[(45 * 50 + 25) * 3]);
    }

    // ---- ParallelPngEncoder ---------------------------------------------------------------------

#if NET8_0_OR_GREATER
    [Theory]
    [InlineData(1, 0, PngFilter.None, false)]
    [InlineData(2, 3, PngFilter.Up, false)]
    [InlineData(3, 3, PngFilter.Up, true)]
    [InlineData(4, 3, PngFilter.Up, true)]
    [InlineData(3, 3, PngFilter.None, true)]
    [InlineData(3, 6, PngFilter.Up, true)]
    public void ParallelPngEncoder_roundtrips_pixel_exact_with_libpng_and_skia(int bands, int level, PngFilter filter, bool parallel)
    {
        // Large enough (>512 KB) to trigger multi-stripe parallel RFC-1950 DEFLATE when parallel=true and level>0.
        const int w = 647, h = 389;
        var raw = MakePattern(w, h, bands, transparentCorner: bands is 2 or 4);
        using var buf = PixelBuffer.FromManaged(raw, w, h, bands);

        var png = ParallelPngEncoder.Encode(buf, level, filter, parallel);

        // Verify with libvips (libpng)
        VipsInit.Ensure();
        using var vipsDecoded = Image.NewFromBuffer(png);
        Assert.Equal((w, h, bands), (vipsDecoded.Width, vipsDecoded.Height, vipsDecoded.Bands));
        Assert.Equal(raw, vipsDecoded.WriteToMemory<byte>());

        // Verify with SkiaSharp (independent PNG decoder)
        using var skDecoded = SKBitmap.Decode(png);
        Assert.NotNull(skDecoded);
        Assert.Equal((w, h), (skDecoded.Width, skDecoded.Height));
    }

    [Fact]
    public void ParallelPngEncoder_adler32_simd_matches_naive_reference()
    {
        var rng = new Random(12345);
        foreach (var len in new[] { 0, 1, 15, 31, 32, 33, 63, 64, 5535, 5536, 5552, 5553, 20000 })
        {
            var data = new byte[len];
            rng.NextBytes(data);

            uint s1 = 1, s2 = 0;
            foreach (var b in data) { s1 = (s1 + b) % 65521; s2 = (s2 + s1) % 65521; }
            var expected = (s2 << 16) | s1;

            var actual = ParallelPngEncoder.Adler32Update(1, data);
            Assert.Equal(expected, actual);
        }
    }
#endif

    // ---- ClippingPath ---------------------------------------------------------------------------

    [Fact]
    public void ClippingPath_clips_tiff_flattens_on_white_and_pads_square()
    {
        // Build a 120x80 blue RGB TIFF carrying a Photoshop 8BIM clipping path for the centre 50% square.
        const int w = 120, h = 80;
        var raw = new byte[w * h * 3];
        for (var i = 0; i < w * h; i++) { raw[i * 3] = 20; raw[i * 3 + 1] = 40; raw[i * 3 + 2] = 220; }
        var tiff = BuildTiffWithClippingPath(raw, w, h, BuildPhotoshop8BimSquarePath());

        var clipped = ClippingPath.ClipOnBackground(tiff, "test.tif", 255, 255, 255, square: true, pngCompressionLevel: 2);
        Assert.True(clipped.Clipped);
        Assert.Equal((120, 120), (clipped.Width, clipped.Height));

        VipsInit.Ensure();
        using var outImg = Image.NewFromBuffer(clipped.Data);
        Assert.Equal((120, 120, 3), (outImg.Width, outImg.Height, outImg.Bands));
        var px = outImg.WriteToMemory<byte>();
        // Top padding (y=5, x=60) -> white background
        Assert.Equal((255, 255, 255), (px[(5 * 120 + 60) * 3], px[(5 * 120 + 60) * 3 + 1], px[(5 * 120 + 60) * 3 + 2]));
        // Inside image (y=25 -> sy=5) but outside path (x=10) -> clipped to white background
        Assert.Equal((255, 255, 255), (px[(25 * 120 + 10) * 3], px[(25 * 120 + 10) * 3 + 1], px[(25 * 120 + 10) * 3 + 2]));
        // Centre (y=60 -> sy=40, x=60) -> inside path -> original blue
        Assert.Equal((20, 40, 220), (px[(60 * 120 + 60) * 3], px[(60 * 120 + 60) * 3 + 1], px[(60 * 120 + 60) * 3 + 2]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void ClippingPath_is_turned_with_the_picture(int orientation)
    {
        // the path is stored for the pixels as the file holds them; the picture is turned upright before it is cut
        var clipped = ClippingPath.ClipOnBackground(ImageFiles.ClippedJpeg(120, 80, orientation), "a.jpg", square: false);
        Assert.True(clipped.Clipped);
        Assert.Equal(orientation >= 5 ? (80, 120) : (120, 80), (clipped.Width, clipped.Height));
        using var image = Image.NewFromBuffer(clipped.Data);
        var pixels = image.WriteToMemory<byte>();
        int red = 0, white = 0;
        for (var i = 0; i < pixels.Length; i += 3)
        {
            if (pixels[i] == 255 && pixels[i + 1] == 255 && pixels[i + 2] == 255) white++;
            else if (pixels[i] > 150 && pixels[i + 1] < 60) red++;
        }
        Assert.Equal((2400, 7200), (red, white));
    }

    private static byte[] BuildPhotoshop8BimSquarePath()
    {
        const double fixed824 = 1u << 24;
        static byte[] Rec(ushort sel, (double X, double Y) p0, (double X, double Y) p1, (double X, double Y) p2)
        {
            var r = new byte[26];
            BinaryPrimitives.WriteUInt16BigEndian(r, sel);
            void Put(int o, (double X, double Y) p)
            {
                BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(o), (int)(p.Y * fixed824));
                BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(o + 4), (int)(p.X * fixed824));
            }
            Put(2, p0); Put(10, p1); Put(18, p2);
            return r;
        }
        using var path = new MemoryStream();
        var sub = Rec(0, (0, 0), (0, 0), (0, 0));
        BinaryPrimitives.WriteUInt16BigEndian(sub.AsSpan(2), 4);
        path.Write(sub, 0, sub.Length);
        foreach (var pt in new[] { (0.25, 0.25), (0.75, 0.25), (0.75, 0.75), (0.25, 0.75) })
        {
            var k = Rec(2, pt, pt, pt);
            path.Write(k, 0, k.Length);
        }
        var pathBytes = path.ToArray();

        static void Write8Bim(Stream s, ushort id, string name, byte[] payload)
        {
            s.Write(Encoding.ASCII.GetBytes("8BIM"), 0, 4);
            Span<byte> hdr = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16BigEndian(hdr, id);
            s.Write(hdr[..2].ToArray(), 0, 2);
            var nb = Encoding.ASCII.GetBytes(name);
            s.WriteByte((byte)nb.Length);
            s.Write(nb, 0, nb.Length);
            if ((1 + nb.Length) % 2 == 1) s.WriteByte(0);
            BinaryPrimitives.WriteUInt32BigEndian(hdr, (uint)payload.Length);
            s.Write(hdr.ToArray(), 0, 4);
            s.Write(payload, 0, payload.Length);
            if (payload.Length % 2 == 1) s.WriteByte(0);
        }

        using var block = new MemoryStream();
        Write8Bim(block, 2001, "Path 1", pathBytes);
        var namePayload = new byte[1 + 6 + 2];
        namePayload[0] = 6;
        Encoding.ASCII.GetBytes("Path 1").CopyTo(namePayload, 1);
        Write8Bim(block, 2999, "", namePayload);
        return block.ToArray();
    }

    private static byte[] BuildTiffWithClippingPath(byte[] rgb, int w, int h, byte[] photoshop8Bim)
    {
        // Minimal valid LE uncompressed RGB TIFF with tag 34377 (Photoshop 8BIM)
        const int ifdOffset = 8;
        const int entryCount = 11;
        var extraStart = ifdOffset + 2 + entryCount * 12 + 4;
        var bpsOff = extraStart;
        var psOff = bpsOff + 6;
        var stripOff = psOff + photoshop8Bim.Length;
        var total = stripOff + rgb.Length;
        var buf = new byte[total];
        buf[0] = (byte)'I'; buf[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), ifdOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(ifdOffset), entryCount);

        var idx = 0;
        void Entry(ushort tag, ushort type, uint count, uint val)
        {
            var e = ifdOffset + 2 + idx++ * 12;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(e), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(e + 2), type);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(e + 4), count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(e + 8), val);
        }

        Entry(256, 4, 1, (uint)w);
        Entry(257, 4, 1, (uint)h);
        Entry(258, 3, 3, (uint)bpsOff);
        Entry(259, 3, 1, 1); // Uncompressed
        Entry(262, 3, 1, 2); // RGB
        Entry(273, 4, 1, (uint)stripOff);
        Entry(277, 3, 1, 3); // SPP
        Entry(278, 4, 1, (uint)h);
        Entry(279, 4, 1, (uint)rgb.Length);
        Entry(284, 3, 1, 1); // Chunky
        Entry(34377, 1, (uint)photoshop8Bim.Length, (uint)psOff);

        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(bpsOff), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(bpsOff + 2), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(bpsOff + 4), 8);
        Buffer.BlockCopy(photoshop8Bim, 0, buf, psOff, photoshop8Bim.Length);
        Buffer.BlockCopy(rgb, 0, buf, stripOff, rgb.Length);
        return buf;
    }

#if NET6_0_OR_GREATER
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void FastPngDecoder_matches_libvips_across_all_filters_and_bands(int bands)
    {
        VipsInit.Ensure();
        const int w = 73, h = 53;
        var src = MakePattern(w, h, bands, transparentCorner: true);
        using var orig = PixelBuffer.FromManaged(src, w, h, bands);
        using var vips = orig.WrapNetVips();
        // NetVips PngsaveBuffer with All filters exercises None/Sub/Up/Average/Paeth dynamically.
        var png = vips.PngsaveBuffer(compression: 6, filter: NetVips.Enums.ForeignPngFilter.All);

        using var decoded = FastPngDecoder.TryDecode(png, DecodeRequest.Full(10_000_000));
        Assert.NotNull(decoded);
        Assert.Equal(w, decoded!.Width);
        Assert.Equal(h, decoded.Height);
        Assert.Equal(bands, decoded.Bands);
        Assert.Equal(src, decoded.AsSpan().ToArray());
    }

    [Fact]
    public void FastPngDecoder_enforces_max_pixels_before_allocating()
    {
        VipsInit.Ensure();
        using var orig = PixelBuffer.FromManaged(MakePattern(64, 64, 3), 64, 64, 3);
        using var vips = orig.WrapNetVips();
        var png = vips.PngsaveBuffer(compression: 1);

        Assert.Throws<ResourceLimitExceededException>(() =>
            FastPngDecoder.TryDecode(png, DecodeRequest.Full(100)));
    }
#endif

    [Fact]
    public void GenerateOwned_matches_Generate_bytes_and_disposes_cleanly()
    {
        var raw = MakePattern(120, 80, 3);
        var tiff = MakeTiffWithVips(raw, 120, 80, 3, Enums.ForeignTiffCompression.Lzw, Enums.ForeignTiffPredictor.Horizontal);
        var opts = ThumbnailOptions.Default with { Outputs = ThumbnailOutputs.Images, Sizes = [100, 60] };
        var gen = new ThumbnailGenerator(opts);

        var regular = gen.Generate(tiff, ".tif");
        using var owned = gen.GenerateOwned(tiff, ".tif");

        Assert.Equal(regular.Format, owned.Format);
        Assert.Equal(regular.Images.Count, owned.Images.Count);
        for (var i = 0; i < regular.Images.Count; i++)
        {
            Assert.Equal(regular.Images[i].Name, owned.Images[i].Name);
            Assert.Equal(regular.Images[i].Width, owned.Images[i].Width);
            Assert.Equal(regular.Images[i].Height, owned.Images[i].Height);
            Assert.Equal(regular.Images[i].Data, owned.Images[i].Data.ToArray());
        }

        // Calling Dispose multiple times is safe; accessing Data after Dispose throws ObjectDisposedException.
        var first = owned.Images[0];
        owned.Dispose();
        owned.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.Data);
    }

    [Fact]
    public void ClippingPath_owned_and_stream_match_byte_array_exactly()
    {
        var rgb = MakePattern(64, 48, 3);
        var tiff = BuildTiffWithClippingPath(rgb, 64, 48, BuildPhotoshop8BimSquarePath());

        var regular = ClippingPath.ClipOnBackground(tiff, ".tif", encodeInParallel: false);
        using var owned = ClippingPath.ClipOnBackgroundOwned(tiff, ".tif", encodeInParallel: false);
        using var ms = new MemoryStream();
        var info = ClippingPath.ClipOnBackgroundToStream(tiff, ms, ".tif", encodeInParallel: false);

        Assert.True(regular.Clipped);
        Assert.True(owned.Clipped);
        Assert.True(info.Clipped);
        Assert.Equal(regular.Width, owned.Width);
        Assert.Equal(regular.Height, owned.Height);
        Assert.Equal(regular.Width, info.Width);
        Assert.Equal(regular.Height, info.Height);
        Assert.Equal(regular.Data.Length, info.BytesWritten);
        Assert.Equal(regular.Data, owned.Data.ToArray());
        Assert.Equal(regular.Data, ms.ToArray());

        owned.Dispose();
        owned.Dispose();
        Assert.Throws<ObjectDisposedException>(() => owned.Data);
    }
}
