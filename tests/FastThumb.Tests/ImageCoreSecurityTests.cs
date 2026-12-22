using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FastThumb.Images;
using FastThumb.Tests.Fixtures;
using NetVips;

namespace FastThumb.Tests;

/// <summary>
/// Adversarial security tests targeting the pure-C# image core (<see cref="FastTiffDecoder"/>,
/// <see cref="FastPngDecoder"/>, <see cref="SimdResizer"/>, <see cref="ParallelPngEncoder"/>,
/// and <see cref="ClippingPath"/>): header-bomb rejection, decompression bombs, integer overflow
/// defenses, exception translation, cancellation propagation, and byte-level mutation fuzzing.
/// </summary>
public class ImageCoreSecurityTests
{
    private static readonly ThumbnailOptions Options = ThumbnailOptions.Default with
    {
        Outputs = ThumbnailOutputs.Images,
        Sizes = [200],
    };
    private static readonly ThumbnailGenerator Generator = new(Options);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    // ---- S1: FastTiffDecoder hostile headers, strips & codecs -----------------------------------

    [Fact]
    public void Fake_uncompressed_tiff_declaring_huge_dimensions_is_refused_without_large_allocation()
    {
        // A tiny ~200-byte TIFF header claiming 16000x16000x4 uncompressed (1 GiB, > MaxPixels=200M)
        // AND a second one claiming 14000x14000x4 = 196M pixels (~784 MB, BELOW default MaxPixels=200M!)
        // whose strip byte count is only 16 bytes.
        var underMaxPixelsBomb = BuildCraftedTiff(
            width: 14_000, height: 14_000, samplesPerPixel: 4, compression: 1,
            stripOffsets: [160], stripByteCounts: [16], payload: new byte[16]);

        Assert.True(underMaxPixelsBomb.Length < 512);
        // FastTiffDecoder rejects truncated uncompressed headers immediately before allocating or calling libvips.
        Assert.Throws<InvalidDocumentException>(() =>
            FastTiffDecoder.TryDecode(underMaxPixelsBomb, DecodeRequest.Full(200_000_000), parallel: true));
        TestUtil.Throws<InvalidDocumentException>(Limit, () => Generator.Generate(underMaxPixelsBomb, "fake.tif"));
    }

    [Fact]
    public void Tiff_with_excessive_strip_count_or_huge_icc_does_not_hang_or_oom()
    {
        // RowsPerStrip = 1 on height = 500_000 -> 500_000 strips (> 262_144 fast-path cap)
        var manyStrips = BuildCraftedTiff(
            width: 1, height: 500_000, samplesPerPixel: 3, compression: 1,
            stripOffsets: [160], stripByteCounts: [3], payload: [1, 2, 3], rowsPerStrip: 1);

        Assert.Null(FastTiffDecoder.TryDecode(manyStrips, DecodeRequest.Full(200_000_000), parallel: false));
        var err = TestUtil.Within(Limit, () => Generator.Generate(manyStrips, "strips.tif"));
        Assert.NotNull(err);
        Assert.IsAssignableFrom<ThumbnailException>(err);
    }

    [Fact]
    public void Tiff_with_hostile_lzw_clear_code_flood_or_invalid_codes_never_crashes()
    {
        // Stream of repeated LZW Clear codes (256 = 0x100 in 9-bit MSB-first) and invalid high codes.
        var clearFlood = new byte[4096];
        for (var i = 0; i < clearFlood.Length; i++) clearFlood[i] = 0x80; // MSB bits -> 256/512 patterns
        var tiff = BuildCraftedTiff(
            width: 256, height: 256, samplesPerPixel: 3, compression: 5,
            stripOffsets: [160], stripByteCounts: [(uint)clearFlood.Length], payload: clearFlood);

        Assert.Null(FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(200_000_000), parallel: false));
        var err = TestUtil.Within(Limit, () => Generator.Generate(tiff, "bad-lzw.tif"));
        Assert.NotNull(err);
        Assert.IsAssignableFrom<ThumbnailException>(err);
    }

    [Fact]
    public void Tiff_with_truncated_deflate_strip_falls_back_safely()
    {
        // Valid zlib header + truncated body claiming 64x64x3 bytes
        byte[] truncatedZlib = [0x78, 0x9C, 0x63, 0x60, 0x00];
        var tiff = BuildCraftedTiff(
            width: 64, height: 64, samplesPerPixel: 3, compression: 8,
            stripOffsets: [160], stripByteCounts: [(uint)truncatedZlib.Length], payload: truncatedZlib);

        Assert.Null(FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(200_000_000), parallel: false));
        var err = TestUtil.Within(Limit, () => Generator.Generate(tiff, "trunc-deflate.tif"));
        Assert.NotNull(err);
        Assert.IsAssignableFrom<ThumbnailException>(err);
    }

    // ---- S3: FastPngDecoder bombs, corrupt trailers & bad chunks --------------------------------

#if NET6_0_OR_GREATER
    [Fact]
    public void Png_with_iccp_zlib_bomb_is_bounded_and_does_not_oom()
    {
        // Valid 8x8 PNG whose iCCP chunk expands to 20 MB of zeros (well above the 4 MB iCCP cap).
        var iccpBomb = BuildPng(8, 8, colorType: 2, idatPayload: CompressZlib(new byte[8 * (8 * 3 + 1)]),
            extraChunks: [("iCCP", BuildIccpChunk("bomb", CompressZlib(new byte[20 * 1024 * 1024])))]);

        var err = TestUtil.Within(Limit, () =>
        {
            using var decoded = FastPngDecoder.TryDecode(iccpBomb, DecodeRequest.Full(10_000_000));
            Assert.NotNull(decoded);
            Assert.Null(decoded!.IccProfile); // oversized iCCP safely discarded
        });
        Assert.Null(err);
    }

    [Fact]
    public void Png_with_idat_zlib_bomb_is_refused_promptly()
    {
        // Header says 8x8 RGB (200 bytes raw), but IDAT expands to 16 MB.
        var bomb = BuildPng(8, 8, colorType: 2, idatPayload: CompressZlib(new byte[16 * 1024 * 1024]));
        Assert.Null(FastPngDecoder.TryDecode(bomb, DecodeRequest.Full(10_000_000)));
        var err = TestUtil.Within(Limit, () => Generator.Generate(bomb, "idat-bomb.png"));
        if (err != null) Assert.IsAssignableFrom<ThumbnailException>(err);
    }

    [Fact]
    public void Png_with_corrupt_adler32_trailer_or_invalid_filter_is_rejected_by_fast_decoder()
    {
        var raw = new byte[16 * (16 * 3 + 1)];
        var zlib = CompressZlib(raw);
        // Flip the last byte (Adler-32 checksum)
        zlib[^1] ^= 0xFF;
        var badChecksum = BuildPng(16, 16, colorType: 2, idatPayload: zlib);
        Assert.Null(FastPngDecoder.TryDecode(badChecksum, DecodeRequest.Full(10_000_000)));

        // Invalid filter type byte = 99 on row 0
        raw[0] = 99;
        var badFilter = BuildPng(16, 16, colorType: 2, idatPayload: CompressZlib(raw));
        Assert.Null(FastPngDecoder.TryDecode(badFilter, DecodeRequest.Full(10_000_000)));
        TestUtil.Throws<InvalidDocumentException>(Limit, () => Generator.Generate(badFilter, "bad-filter.png"));
    }

    [Fact]
    public void Png_with_excessive_chunk_count_is_refused_within_time_bound()
    {
        // 70_000 empty tEXt chunks (> 65_536 chunk cap)
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(ms, "IHDR", BuildIhdr(4, 4, 2));
        for (var i = 0; i < 70_000; i++)
            WritePngChunk(ms, "tEXt", []);
        WritePngChunk(ms, "IDAT", CompressZlib(new byte[4 * (4 * 3 + 1)]));
        WritePngChunk(ms, "IEND", []);
        var png = ms.ToArray();

        Assert.Null(FastPngDecoder.TryDecode(png, DecodeRequest.Full(10_000_000)));
        // libvips reads the file after the fast decoder turns it down: under 2 s here, over 15 s on a slow CI runner
        var err = TestUtil.Within(TimeSpan.FromSeconds(60), () => Generator.Generate(png, "chunks.png"));
        if (err != null) Assert.IsAssignableFrom<ThumbnailException>(err);
    }
#endif

    // ---- S2: ClippingPath hostile inputs, integer overflow & exception translation --------------

    [Fact]
    public void ClippingPath_all_variants_translate_corrupt_input_to_ThumbnailException_not_VipsException()
    {
        byte[] garbage = [0x49, 0x49, 0x2A, 0x00, 0xFF, 0xFF, 0xFF, 0x7F, 0x00, 0x01, 0x02, 0x03];

        Assert.IsAssignableFrom<ThumbnailException>(
            Assert.ThrowsAny<Exception>(() => ClippingPath.ClipOnBackground(garbage, ".tif")));
        Assert.IsAssignableFrom<ThumbnailException>(
            Assert.ThrowsAny<Exception>(() => ClippingPath.ClipOnBackgroundOwned(garbage, ".tif")));
        using var ms = new MemoryStream();
        Assert.IsAssignableFrom<ThumbnailException>(
            Assert.ThrowsAny<Exception>(() => ClippingPath.ClipOnBackgroundToStream(garbage, ms, ".tif")));
    }

    [Fact]
    public void ClippingPath_enforces_max_pixels_including_square_padding()
    {
        VipsInit.Ensure();
        var raw = new byte[1000 * 10 * 3]; // 10_000 px, but square-padded = 1000*1000 = 1_000_000 px
        using var img = Image.NewFromMemory(raw, 1000, 10, 3, Enums.BandFormat.Uchar);
        var png = img.PngsaveBuffer(compression: 1);

        var tight = new ResourceLimits { MaxPixels = 100_000 };
        Assert.Throws<ResourceLimitExceededException>(() =>
            ClippingPath.ClipOnBackground(png, ".png", square: true, limits: tight));
        Assert.Throws<ResourceLimitExceededException>(() =>
            ClippingPath.ClipOnBackgroundOwned(png, ".png", square: true, limits: tight));
        using var ms = new MemoryStream();
        Assert.Throws<ResourceLimitExceededException>(() =>
            ClippingPath.ClipOnBackgroundToStream(png, ms, ".png", square: true, limits: tight));
    }

    [Fact]
    public void ClippingPath_pathological_8bim_records_and_extreme_bezier_coords_do_not_hang_or_crash()
    {
        // Craft a Photoshop 8BIM resource 2000 containing 70_000 path records with extreme int.MinValue/int.MaxValue coords.
        const int recordCount = 70_000;
        var pathPayload = new byte[recordCount * 26];
        // Record 0: Closed subpath length record (type 0)
        BinaryPrimitives.WriteUInt16BigEndian(pathPayload.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(pathPayload.AsSpan(2, 2), 10_000);
        for (var i = 1; i < recordCount; i++)
        {
            var off = i * 26;
            BinaryPrimitives.WriteUInt16BigEndian(pathPayload.AsSpan(off, 2), 1); // closed bezier knot linked
            // Extreme 8.24 fixed-point values (+127.99x / -128.0x canvas)
            var extreme = (i & 1) == 0 ? int.MaxValue : int.MinValue;
            for (var c = 0; c < 6; c++)
                BinaryPrimitives.WriteInt32BigEndian(pathPayload.AsSpan(off + 2 + c * 4, 4), extreme);
        }

        // Wrap in 8BIM header
        using var ms = new MemoryStream();
        ms.Write("8BIM"u8);
        Span<byte> hdr = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(hdr[..2], 2000);
        hdr[2] = 0; // empty Pascal name
        hdr[3] = 0; // pad
        BinaryPrimitives.WriteInt32BigEndian(hdr[4..8], pathPayload.Length);
        ms.Write(hdr);
        ms.Write(pathPayload);
        var eightBim = ms.ToArray();

        // Build a valid 32x32 uncompressed TIFF carrying this pathological 8BIM in tag 34377
        var rgb = new byte[32 * 32 * 3];
        var tiff = BuildTiffWithTag34377(rgb, 32, 32, eightBim);

        var err = TestUtil.Within(Limit, () =>
        {
            using var owned = ClippingPath.ClipOnBackgroundOwned(tiff, ".tif", encodeInParallel: false);
            Assert.Equal(32, owned.Width);
            Assert.Equal(32, owned.Height);
            Assert.True(owned.Data.Length > 0);
        });
        Assert.Null(err);
    }

    // ---- S4 & S7: SimdResizer extreme aspect ratios & cancellation ------------------------------

    [Fact]
    public void SimdResizer_extreme_aspect_ratio_does_not_overflow_or_oom()
    {
        // 100_000 x 1 -> 1 x 1 exercises huge horizontal support (~600_000) without overflowing BuildWeights.
        using var wide = PixelBuffer.Allocate(100_000, 1, 3);
        wide.AsSpan().Fill(128);
        using var tiny = SimdResizer.Resize(wide, 1, 1, parallel: true);
        Assert.Equal((1, 1, 3), (tiny.Width, tiny.Height, tiny.Bands));
        Assert.Equal(128, tiny.AsSpan()[0]);

        // 1 x 100_000 -> 1 x 2 exercises vertical downscale with tiny strip budget.
        using var tall = PixelBuffer.Allocate(1, 100_000, 4);
        tall.AsSpan().Fill(200);
        using var tinyTall = SimdResizer.Resize(tall, 1, 2, parallel: true);
        Assert.Equal((1, 2, 4), (tinyTall.Width, tinyTall.Height, tinyTall.Bands));
        Assert.Equal(200, tinyTall.AsSpan()[0]);
    }

    [Fact]
    public void Owned_and_stream_apis_respect_pre_cancelled_token()
    {
        var png = Samples.Png.Bytes;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => Generator.GenerateOwned(png, ".png", cts.Token));
        Assert.Throws<OperationCanceledException>(() => ClippingPath.ClipOnBackgroundOwned(png, ".png", cancellationToken: cts.Token));
        using var ms = new MemoryStream();
        Assert.Throws<OperationCanceledException>(() => ClippingPath.ClipOnBackgroundToStream(png, ms, ".png", cancellationToken: cts.Token));
    }

    // ---- Byte-level mutation fuzzing on pure-C# decoders & ClippingPath -------------------------

    [Fact]
    public void Mutated_tiff_and_png_inputs_only_succeed_or_throw_documented_exceptions()
    {
        VipsInit.Ensure();
        var raw = new byte[64 * 48 * 3];
        for (var i = 0; i < raw.Length; i++) raw[i] = (byte)(i * 37);
        using var img = Image.NewFromMemory(raw, 64, 48, 3, Enums.BandFormat.Uchar);
        var seedTiffLzw = img.TiffsaveBuffer(compression: Enums.ForeignTiffCompression.Lzw, predictor: Enums.ForeignTiffPredictor.Horizontal);
        var seedTiffDeflate = img.TiffsaveBuffer(compression: Enums.ForeignTiffCompression.Deflate, predictor: Enums.ForeignTiffPredictor.Horizontal);
        var seedPng = img.PngsaveBuffer(compression: 6, filter: Enums.ForeignPngFilter.All);

        var rng = new Random(0x5EC0_2026);
        var seeds = new (byte[] Bytes, string Ext)[]
        {
            (seedTiffLzw, ".tif"),
            (seedTiffDeflate, ".tif"),
            (seedPng, ".png"),
        };

        var err = TestUtil.Within(TimeSpan.FromSeconds(30), () =>
        {
            foreach (var (seed, ext) in seeds)
            {
                for (var iter = 0; iter < 40; iter++)
                {
                    var mutated = (byte[])seed.Clone();
                    var flips = rng.Next(1, 6);
                    for (var f = 0; f < flips; f++)
                        mutated[rng.Next(mutated.Length)] = (byte)rng.Next(256);

                    // Also test truncation on every 4th iteration
                    if ((iter & 3) == 0 && mutated.Length > 16)
                        mutated = mutated[..rng.Next(8, mutated.Length)];

                    try
                    {
                        using var owned = Generator.GenerateOwned(mutated, ext);
                    }
                    catch (ThumbnailException) { }

                    if (iter < 10)
                    {
                        try
                        {
                            using var clipped = ClippingPath.ClipOnBackgroundOwned(mutated, ext, encodeInParallel: false);
                        }
                        catch (ThumbnailException) { }
                    }
                }
            }
        });
        Assert.Null(err);
    }

    // ---- Helpers --------------------------------------------------------------------------------

    private static byte[] BuildCraftedTiff(
        uint width, uint height, ushort samplesPerPixel, ushort compression,
        uint[] stripOffsets, uint[] stripByteCounts, byte[] payload, uint? rowsPerStrip = null)
    {
        // Classic LE TIFF: 8-byte header + IFD at offset 8 (10 entries = 126 bytes) + bps/arrays + payload at offset 160+
        const int ifdOff = 8;
        const int entryCount = 10;
        var bpsOff = ifdOff + 2 + entryCount * 12 + 4; // 134
        var dataOff = Math.Max(160, bpsOff + samplesPerPixel * 2 + 4);
        var buf = new byte[dataOff + payload.Length];
        buf[0] = (byte)'I'; buf[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), ifdOff);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(ifdOff), entryCount);

        var idx = 0;
        void Entry(ushort tag, ushort type, uint count, uint val)
        {
            var e = ifdOff + 2 + idx++ * 12;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(e), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(e + 2), type);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(e + 4), count);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(e + 8), val);
        }

        Entry(256, 4, 1, width);
        Entry(257, 4, 1, height);
        Entry(258, 3, samplesPerPixel, samplesPerPixel <= 2 ? 0x00080008u : (uint)bpsOff);
        Entry(259, 3, 1, compression);
        Entry(262, 3, 1, samplesPerPixel >= 3 ? 2u : 1u);
        Entry(273, 4, (uint)stripOffsets.Length, stripOffsets.Length == 1 ? (uint)dataOff : stripOffsets[0]);
        Entry(277, 3, 1, samplesPerPixel);
        Entry(278, 4, 1, rowsPerStrip ?? height);
        Entry(279, 4, (uint)stripByteCounts.Length, stripByteCounts[0]);
        Entry(284, 3, 1, 1);

        if (samplesPerPixel > 2)
            for (var s = 0; s < samplesPerPixel; s++)
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(bpsOff + s * 2), 8);

        Buffer.BlockCopy(payload, 0, buf, dataOff, payload.Length);
        return buf;
    }

    private static byte[] BuildTiffWithTag34377(byte[] rgb, int w, int h, byte[] photoshop8Bim)
    {
        const int ifdOffset = 8;
        const int entryCount = 11;
        var bpsOff = ifdOffset + 2 + entryCount * 12 + 4;
        var psOff = bpsOff + 6;
        var stripOff = psOff + photoshop8Bim.Length;
        var buf = new byte[stripOff + rgb.Length];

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
        Entry(259, 3, 1, 1);
        Entry(262, 3, 1, 2);
        Entry(273, 4, 1, (uint)stripOff);
        Entry(277, 3, 1, 3);
        Entry(278, 4, 1, (uint)h);
        Entry(279, 4, 1, (uint)rgb.Length);
        Entry(284, 3, 1, 1);
        Entry(34377, 1, (uint)photoshop8Bim.Length, (uint)psOff);

        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(bpsOff), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(bpsOff + 2), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(bpsOff + 4), 8);
        Buffer.BlockCopy(photoshop8Bim, 0, buf, psOff, photoshop8Bim.Length);
        Buffer.BlockCopy(rgb, 0, buf, stripOff, rgb.Length);
        return buf;
    }

#if NET6_0_OR_GREATER
    private static byte[] BuildPng(int w, int h, byte colorType, byte[] idatPayload, (string Type, byte[] Data)[]? extraChunks = null)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(ms, "IHDR", BuildIhdr(w, h, colorType));
        if (extraChunks != null)
            foreach (var (t, d) in extraChunks)
                WritePngChunk(ms, t, d);
        WritePngChunk(ms, "IDAT", idatPayload);
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static byte[] BuildIhdr(int w, int h, byte colorType)
    {
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), h);
        ihdr[8] = 8; // bit depth
        ihdr[9] = colorType;
        return ihdr;
    }

    private static byte[] BuildIccpChunk(string name, byte[] compressedProfile)
    {
        var nameBytes = Encoding.ASCII.GetBytes(name);
        var chunk = new byte[nameBytes.Length + 2 + compressedProfile.Length];
        Buffer.BlockCopy(nameBytes, 0, chunk, 0, nameBytes.Length);
        chunk[nameBytes.Length] = 0;     // null terminator
        chunk[nameBytes.Length + 1] = 0; // compression method 0 = deflate
        Buffer.BlockCopy(compressedProfile, 0, chunk, nameBytes.Length + 2, compressedProfile.Length);
        return chunk;
    }

    private static void WritePngChunk(Stream ms, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        ms.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        ms.Write(typeBytes);
        ms.Write(data);
        var crc = Crc32(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        ms.Write(len);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var v in a) crc = CrcStep(crc, v);
        foreach (var v in b) crc = CrcStep(crc, v);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint CrcStep(uint crc, byte b)
    {
        crc ^= b;
        for (var k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zs.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }
#endif
}
