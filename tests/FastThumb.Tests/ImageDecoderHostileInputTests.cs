using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using FastThumb.Images;
using FastThumb.Tests.Fixtures;

namespace FastThumb.Tests;

/// <summary>
/// The pointer-based decoders of the image core (<see cref="FastPngDecoder"/>, <see cref="FastTiffDecoder"/>, its LZW codec and
/// <see cref="SimdResizer"/>) against files written byte by byte (<see cref="CraftedImages"/>). Two kinds of test:
/// a hostile file must end in a documented exception or a picture, never in another exception type; and a well-formed file must
/// decode to exactly the pixels that were written, at every width where a SIMD loop hands over to its scalar tail, since a
/// wrong byte there is the visible sign of an index that is off.
/// </summary>
[Collection(Timed.Name)]
public class ImageDecoderHostileInputTests
{
    private static readonly ThumbnailOptions Options = ThumbnailOptions.Default with
    {
        Outputs = ThumbnailOutputs.Images,
        Sizes = [48],
        IncludeFullSize = false,
    };
    private static readonly ThumbnailGenerator Generator = new(Options);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private const long Pixels = 50_000_000;
    private static readonly int[] Widths = [1, 2, 3, 4, 5, 6, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129];

    private static byte[] Noise(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Half noise, half slow ramps: long LZW strings and short ones, small and large filter residues.</summary>
    private static byte[] Mixed(int length, int seed)
    {
        var bytes = Noise(length, seed);
        for (var i = 0; i < length; i++)
            if ((i / 97) % 2 == 0) bytes[i] = (byte)(i / 5);
        return bytes;
    }

    /// <summary>
    /// Every file through every call on one watched thread; a failure names the call, the file and the exception.
    /// </summary>
    private static void AllContained(IEnumerable<(string Name, byte[] File)> cases, params (string Name, Action<byte[], string> Call)[] calls)
    {
        var failures = new List<string>();
        var error = TestUtil.Within(Limit, () =>
        {
            foreach (var (name, file) in cases)
                foreach (var (callName, call) in calls)
                {
                    try { call(file, name); }
                    catch (ThumbnailException) { }
                    catch (Exception e) { failures.Add($"{callName}({name}): {e.GetType().Name}: {e.Message}"); }
                }
        });
        Assert.Null(error);
        if (failures.Count > 0) Assert.Fail($"{failures.Count} call(s) escaped the documented exceptions:\n" + string.Join("\n", failures.Take(30)));
    }

    private static readonly (string, Action<byte[], string>) FastPng = ("FastPngDecoder", DecodePng);
    private static readonly (string, Action<byte[], string>) FastTiff = ("FastTiffDecoder", DecodeTiff);
    private static readonly (string, Action<byte[], string>) ViaGenerate = ("Generate", Generate);
    private static readonly (string, Action<byte[], string>) ViaInspect = ("Inspect", Inspect);
    private static readonly (string, Action<byte[], string>) ViaClippingPath =
        ("ClipOnBackground", (file, name) => ClippingPath.ClipOnBackground(file, name, encodeInParallel: false));

    private static void Generate(byte[] file, string name) => Generator.Generate(file, name);

    private static void Inspect(byte[] file, string name) => Generator.Inspect(file, name);

    // The decoders are internal: besides a ThumbnailException they may let the inflater's IOException through, which
    // Thumbnailer turns into an InvalidDocumentException. The public entry points get no such allowance.
    private static void DecodePng(byte[] file, string name)
    {
        try
        {
            using var decoded = FastPngDecoder.TryDecode(file, DecodeRequest.Full(Pixels));
        }
        catch (IOException) { }
    }

    private static void DecodeTiff(byte[] file, string name)
    {
        try
        {
            using var serial = FastTiffDecoder.TryDecode(file, DecodeRequest.Full(Pixels), parallel: false);
            using var parallel = FastTiffDecoder.TryDecode(file, DecodeRequest.Full(Pixels), parallel: true);
        }
        catch (IOException) { }
    }

    // ---- the pixel limit -------------------------------------------------------------------------

    [Theory]
    [InlineData(4294967295L, 4294967295L)]
    [InlineData(4294967295L, 2147483649L)]
    [InlineData(3037000500L, 3037000500L)]
    public void Pixel_limit_holds_when_width_times_height_overflows_64_bits(long width, long height)
    {
        // both sides come from 32-bit header fields; their product does not fit a long and must not come out negative
        Assert.Throws<ResourceLimitExceededException>(() => DecodeRequest.Full(1_000_000).Check(width, height));
    }

    [Theory]
    [InlineData(0L, 1L)]
    [InlineData(1L, 0L)]
    [InlineData(0L, 0L)]
    [InlineData(2147483648L, 1L)]
    [InlineData(1L, 2147483648L)]
    [InlineData(4294967295L, 4294967295L)]
    [InlineData(65536L, 65536L)]
    [InlineData(2147483647L, 2147483647L)]
    [InlineData(2147483647L, 1L)]
    [InlineData(1L, 2147483647L)]
    [InlineData(46341L, 46341L)]
    [InlineData(16384L, 16385L)]
    [InlineData(8000L, 8000L)]      // within the limit, but the data is a few bytes
    public void Png_and_tiff_that_lie_about_their_size_are_refused(long width, long height)
    {
        var data = CraftedImages.Zlib(new byte[64]);
        var cases = new List<(string, byte[])>();
        foreach (var colourType in new byte[] { 0, 2, 3, 4, 6 })
            cases.Add(($"{width}x{height}-type{colourType}.png", CraftedImages.Png((uint)width, (uint)height, colourType,
                ("PLTE", new byte[6]), ("IDAT", data))));
        foreach (var compression in new ushort[] { 1, 5, 8 })
        {
            var tiff = CraftedImages.Tiff(4, 4, 3, compression, 1, 4, [compression == 5 ? CraftedImages.Lzw(new byte[48]) : compression == 8 ? CraftedImages.Zlib(new byte[48]) : new byte[48]]);
            tiff = CraftedImages.PatchTiff(tiff, 256, value: (uint)width);
            tiff = CraftedImages.PatchTiff(tiff, 257, value: (uint)height);
            tiff = CraftedImages.PatchTiff(tiff, 278, value: (uint)height);
            cases.Add(($"{width}x{height}-compression{compression}.tif", tiff));
        }

        AllContained(cases, FastPng, FastTiff, ViaInspect);
        foreach (var (name, file) in cases)
            TestUtil.Throws<ThumbnailException>(Limit, () => Generator.Generate(file, name));
    }

    // ---- PNG -------------------------------------------------------------------------------------

    private static byte[] RawPng(Action<MemoryStream> chunks, uint width = 16, uint height = 16, byte colourType = 2, byte bitDepth = 8, byte interlace = 0)
    {
        using var output = new MemoryStream();
        output.Write(CraftedImages.PngSignature, 0, 8);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), height);
        header[8] = bitDepth;
        header[9] = colourType;
        header[12] = interlace;
        CraftedImages.WriteChunk(output, "IHDR", header);
        chunks(output);
        return output.ToArray();
    }

    private static List<(string Name, byte[] File)> HostilePngs()
    {
        var pixels = Noise(16 * 16 * 3, 1);
        var lines = CraftedImages.PngScanlines(pixels, 16, 16, 3, y => y % 5);
        var data = CraftedImages.Zlib(lines);
        var indexLines = CraftedImages.PngScanlines(Noise(16 * 16, 2), 16, 16, 1, _ => 0);
        var indexData = CraftedImages.Zlib(indexLines);
        var cases = new List<(string, byte[])>();
        void Add(string name, byte[] file) => cases.Add((name + ".png", file));
        void Chunks(string name, byte colourType, params (string, byte[])[] chunks) => Add(name, CraftedImages.Png(16, 16, colourType, chunks));

        // chunk framing
        foreach (var length in new uint[] { 1000, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0xFFFFFFF4 })
            Add($"chunk-length-{length:x}", RawPng(o => CraftedImages.WriteChunk(o, "IDAT", data, length)));
        Add("no-iend", RawPng(o => CraftedImages.WriteChunk(o, "IDAT", data)));
        Add("header-only", RawPng(_ => { }));
        Add("chunk-cut-in-crc", RawPng(o => CraftedImages.WriteChunk(o, "IDAT", data)).AsSpan(0, 33 + 8 + data.Length + 2).ToArray());
        Chunks("no-idat", 2);
        Chunks("idat-empty", 2, ("IDAT", []));
        Chunks("idat-after-iend", 2, ("IEND", []), ("IDAT", data));
        Chunks("two-headers", 2, ("IHDR", new byte[13]), ("IDAT", data));

        // the compressed stream
        Chunks("idat-one-byte", 2, ("IDAT", [0x78]));
        Chunks("idat-half", 2, ("IDAT", data.AsSpan(0, data.Length / 2).ToArray()));
        Chunks("idat-no-checksum", 2, ("IDAT", data.AsSpan(0, data.Length - 4).ToArray()));
        Chunks("idat-raw-deflate", 2, ("IDAT", data.AsSpan(2).ToArray()));
        Chunks("idat-one-byte-short", 2, ("IDAT", CraftedImages.Zlib(lines.AsSpan(0, lines.Length - 1).ToArray())));
        Chunks("idat-one-byte-long", 2, ("IDAT", CraftedImages.Zlib([.. lines, 0])));
        Chunks("idat-twice-the-rows", 2, ("IDAT", CraftedImages.Zlib([.. lines, .. lines])));
        Chunks("idat-two-streams", 2, ("IDAT", [.. data, .. data]));
        Chunks("idat-small-window", 2, ("IDAT", [0x08, 0x1D, .. data.AsSpan(2)]));
        Chunks("idat-preset-dictionary", 2, ("IDAT", [0x78, 0xBB, .. data.AsSpan(2)]));
        Chunks("idat-not-deflate", 2, ("IDAT", [0x79, 0x9C, .. data.AsSpan(2)]));
        Chunks("idat-noise", 2, ("IDAT", Noise(400, 3)));
        foreach (var (row, filter) in new[] { (0, 5), (0, 255), (15, 5), (7, 128) })
        {
            var bad = (byte[])lines.Clone();
            bad[row * 49] = (byte)filter;
            Chunks($"filter-{filter}-row-{row}", 2, ("IDAT", CraftedImages.Zlib(bad)));
        }

        // the header
        foreach (var depth in new byte[] { 0, 1, 2, 3, 4, 16, 32, 255 })
            Add($"depth-{depth}", RawPng(o => { CraftedImages.WriteChunk(o, "IDAT", data); CraftedImages.WriteChunk(o, "IEND", []); }, bitDepth: depth));
        foreach (var type in new byte[] { 1, 5, 7, 8, 255 })
            Chunks($"colour-type-{type}", type, ("IDAT", data));
        foreach (var interlace in new byte[] { 1, 2, 255 })
            Add($"interlace-{interlace}", RawPng(o => { CraftedImages.WriteChunk(o, "IDAT", data); CraftedImages.WriteChunk(o, "IEND", []); }, interlace: interlace));
        foreach (var at in new[] { 26, 27 })    // compression method, filter method
        {
            var bad = CraftedImages.Png(16, 16, 2, ("IDAT", data));
            bad[at] = 1;
            Add($"header-byte-{at}", bad);
        }
        Chunks("data-for-another-colour-type", 6, ("IDAT", data));

        // palettes
        Chunks("indexed-no-palette", 3, ("IDAT", indexData));
        Chunks("indexed-palette-after-data", 3, ("IDAT", indexData), ("PLTE", Noise(768, 4)));
        foreach (var length in new[] { 0, 1, 2, 3, 4, 6, 765, 769, 1024, 3000 })
            Chunks($"indexed-palette-{length}-bytes", 3, ("PLTE", Noise(length, 5)), ("IDAT", indexData));
        foreach (var length in new[] { 0, 1, 255, 256, 257, 300, 70_000 })
            Chunks($"indexed-transparency-{length}-bytes", 3, ("PLTE", Noise(768, 6)), ("tRNS", Noise(length, 7)), ("IDAT", indexData));
        Chunks("indexed-one-colour-index-255", 3, ("PLTE", [1, 2, 3]), ("tRNS", [9]), ("IDAT", indexData));
        Chunks("palette-on-rgb", 2, ("PLTE", Noise(768, 8)), ("IDAT", data));
        Chunks("transparency-on-rgb", 2, ("tRNS", new byte[6]), ("IDAT", data));
        Chunks("transparency-on-rgb-short", 2, ("tRNS", [1]), ("IDAT", data));

        // colour profiles
        Chunks("profile-empty", 2, ("iCCP", []), ("IDAT", data));
        Chunks("profile-no-terminator", 2, ("iCCP", Noise(90, 9).Select(b => (byte)(b | 1)).ToArray()), ("IDAT", data));
        Chunks("profile-name-only", 2, ("iCCP", [(byte)'a', 0]), ("IDAT", data));
        Chunks("profile-method-1", 2, ("iCCP", [(byte)'a', 0, 1, .. CraftedImages.Zlib(new byte[300])]), ("IDAT", data));
        Chunks("profile-noise", 2, ("iCCP", [(byte)'a', 0, 0, .. Noise(300, 10)]), ("IDAT", data));
        Chunks("profile-cut", 2, ("iCCP", CraftedImages.IccpChunk(Noise(5000, 11)).AsSpan(0, 2000).ToArray()), ("IDAT", data));
        Chunks("profile-of-noise", 2, ("iCCP", CraftedImages.IccpChunk(Noise(5000, 12))), ("IDAT", data));
        Chunks("profile-twice", 2, ("iCCP", CraftedImages.IccpChunk(Noise(500, 13))), ("iCCP", []), ("IDAT", data));

        // EXIF: the orientation is read by hand
        foreach (var (name, exif) in HostileExif())
            Chunks("exif-" + name, 2, ("eXIf", exif), ("IDAT", data));
        return cases;
    }

    private static IEnumerable<(string Name, byte[] Exif)> HostileExif()
    {
        byte[] little = [(byte)'I', (byte)'I', 42, 0];
        byte[] big = [(byte)'M', (byte)'M', 0, 42];
        foreach (var offset in new uint[] { 0, 7, 8, 9, 10, 0x7FFFFFFF, 0x80000000, 0xFFFFFFF8, 0xFFFFFFFE, 0xFFFFFFFF })
        {
            var field = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(field, offset);
            yield return ($"little-ifd-at-{offset:x}", [.. little, .. field]);
            yield return ($"little-ifd-at-{offset:x}-prefixed", [.. "Exif\0\0"u8, .. little, .. field, 0xFF, 0xFF]);
            BinaryPrimitives.WriteUInt32BigEndian(field, offset);
            yield return ($"big-ifd-at-{offset:x}", [.. big, .. field]);
            yield return ($"big-ifd-at-{offset:x}-longer", [.. big, .. field, 0xFF, 0xFF, 0x01, 0x12]);
        }
        // 65535 entries declared, none present; then an orientation entry cut after each of its bytes
        yield return ("count-ffff", [.. little, 8, 0, 0, 0, 0xFF, 0xFF]);
        byte[] entry = [.. little, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, 9, 0, 0, 0];
        for (var length = 10; length <= entry.Length; length++)
            yield return ($"entry-cut-at-{length}", entry.AsSpan(0, length).ToArray());
        yield return ("orientation-ffff", [.. little, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, 0xFF, 0xFF, 0, 0]);
    }

    [Fact]
    public void Hostile_png_structure_ends_in_a_documented_exception_or_a_picture()
    {
        var cases = HostilePngs();
        AllContained(cases, FastPng, ViaGenerate, ViaInspect, ViaClippingPath);
    }

    [Fact]
    public void Png_exif_with_an_ifd_offset_that_wraps_around_does_not_break_the_picture()
    {
        // EXIF is advice about a picture that is itself intact: whatever the orientation says, the picture is still there
        var data = CraftedImages.PngData(Noise(16 * 16 * 3, 1), 16, 16, 3, _ => 1);
        foreach (var (name, exif) in HostileExif())
        {
            var png = CraftedImages.Png(16, 16, 2, ("eXIf", exif), ("IDAT", data));
            var error = TestUtil.Within(Limit, () => Assert.Single(Generator.Generate(png, "exif.png").Images));
            if (error != null) Assert.Fail($"eXIf {name}: {error.GetType().Name}: {error.Message}");
        }
    }

    [Fact]
    public void Every_prefix_of_a_png_and_of_a_tiff_ends_in_a_documented_exception_or_a_picture()
    {
        var pixels = Mixed(24 * 24 * 3, 5);
        var png = CraftedImages.Png(24, 24, 2,
            ("iCCP", CraftedImages.IccpChunk(Noise(40, 1))), ("eXIf", [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 0, 0]),
            ("IDAT", CraftedImages.PngData(pixels, 24, 24, 3, y => y % 5)));
        var tiff = SmallTiff(pixels, 24, 24, 3, compression: 5, predictor: 2, rowsPerStrip: 5);
        var cases = new List<(string, byte[])>();
        for (var length = 0; length < png.Length; length++) cases.Add(($"first-{length}-bytes.png", png.AsSpan(0, length).ToArray()));
        for (var length = 0; length < tiff.Length; length++) cases.Add(($"first-{length}-bytes.tif", tiff.AsSpan(0, length).ToArray()));

        AllContained(cases, FastPng, FastTiff, ViaGenerate);
    }

    [Fact]
    public void Every_header_byte_of_a_png_and_of_a_tiff_set_to_an_extreme_ends_in_a_documented_exception_or_a_picture()
    {
        var pixels = Mixed(24 * 24 * 4, 6);
        var png = CraftedImages.Png(24, 24, 6, ("IDAT", CraftedImages.PngData(pixels, 24, 24, 4, y => y % 5)));
        var tiff = SmallTiff(pixels, 24, 24, 4, compression: 8, predictor: 2, rowsPerStrip: 7);
        var cases = new List<(string, byte[])>();
        foreach (var (file, extension, headerLength) in new[] { (png, "png", 60), (tiff, "tif", 8 + 2 + 14 * 12 + 4 + 40) })
            for (var at = 0; at < Math.Min(headerLength, file.Length); at++)
                foreach (var value in new byte[] { 0x00, 0x01, 0x7F, 0x80, 0xFF })
                {
                    if (file[at] == value) continue;
                    var copy = (byte[])file.Clone();
                    copy[at] = value;
                    cases.Add(($"byte-{at}-is-{value:x2}.{extension}", copy));
                }

        AllContained(cases, FastPng, FastTiff, ViaGenerate);
    }

#if NET6_0_OR_GREATER
    [Fact]
    public void Png_decoder_returns_the_exact_pixels_for_every_filter_at_every_vector_boundary()
    {
        foreach (var (colourType, bands) in new[] { ((byte)0, 1), ((byte)2, 3), ((byte)4, 2), ((byte)6, 4) })
            foreach (var width in Widths)
                foreach (var height in new[] { 1, 2, 5 })
                    for (var mode = 0; mode < 7; mode++)
                    {
                        var pixels = mode % 2 == 0 ? Noise(width * height * bands, width * 31 + mode) : Mixed(width * height * bands, width * 31 + mode);
                        var filterMode = mode;
                        var png = CraftedImages.Png((uint)width, (uint)height, colourType,
                            ("IDAT", CraftedImages.PngData(pixels, width, height, bands, y => filterMode < 5 ? filterMode : (y * 3 + width + filterMode) % 5)));
                        using var decoded = FastPngDecoder.TryDecode(png, DecodeRequest.Full(Pixels));
                        Assert.NotNull(decoded);
                        Assert.Equal((width, height, bands), (decoded.Width, decoded.Height, decoded.Bands));
                        if (!decoded.AsSpan().SequenceEqual(pixels))
                            Assert.Fail($"colour type {colourType}, {width} x {height}, filter mode {mode}: the pixels differ");
                    }
    }

    [Fact]
    public void Png_decoder_returns_the_exact_pixels_for_palettes_of_every_length()
    {
        foreach (var colours in new[] { 1, 2, 3, 16, 255, 256 })
            foreach (var transparent in new[] { -1, 1, colours - 1, colours })
                foreach (var width in new[] { 1, 7, 16, 33 })
                {
                    if (transparent == 0) continue;
                    const int height = 3;
                    var palette = Noise(colours * 3, colours);
                    var alpha = transparent < 0 ? null : Noise(transparent, colours + 1);
                    var indexes = Noise(width * height, width).Select(b => (byte)(b % colours)).ToArray();
                    var chunks = new List<(string, byte[])> { ("PLTE", palette) };
                    if (alpha != null) chunks.Add(("tRNS", alpha));
                    chunks.Add(("IDAT", CraftedImages.PngData(indexes, width, height, 1, y => y % 5)));
                    var png = CraftedImages.Png((uint)width, height, 3, [.. chunks]);

                    using var decoded = FastPngDecoder.TryDecode(png, DecodeRequest.Full(Pixels));
                    Assert.NotNull(decoded);
                    var bands = alpha == null ? 3 : 4;
                    Assert.Equal((width, height, bands), (decoded.Width, decoded.Height, decoded.Bands));
                    var expected = new byte[width * height * bands];
                    for (var i = 0; i < indexes.Length; i++)
                    {
                        Array.Copy(palette, indexes[i] * 3, expected, i * bands, 3);
                        if (alpha != null) expected[i * 4 + 3] = indexes[i] < alpha.Length ? alpha[indexes[i]] : (byte)255;
                    }
                    if (!decoded.AsSpan().SequenceEqual(expected))
                        Assert.Fail($"{colours} colours, {transparent} alpha entries, width {width}: the pixels differ");
                }
    }

    [Fact]
    public void Png_data_split_over_thousands_of_chunks_decodes_to_the_same_pixels()
    {
        var pixels = Mixed(40 * 30 * 3, 7);
        var data = CraftedImages.PngData(pixels, 40, 30, 3, y => y % 5);
        foreach (var size in new[] { 1, 2, 3, 7 })
        {
            var chunks = new List<(string, byte[])>();
            for (var at = 0; at < data.Length; at += size)
            {
                chunks.Add(("IDAT", data.AsSpan(at, Math.Min(size, data.Length - at)).ToArray()));
                if (at % 5 == 0) chunks.Add(("IDAT", []));
            }
            var png = CraftedImages.Png(40, 30, 2, [.. chunks]);
            using var decoded = FastPngDecoder.TryDecode(png, DecodeRequest.Full(Pixels));
            Assert.NotNull(decoded);
            Assert.True(decoded.AsSpan().SequenceEqual(pixels), $"chunks of {size} byte(s): the pixels differ");
        }
    }

    [Fact]
    public void A_damaged_file_does_not_poison_the_decoder_state_kept_for_the_thread()
    {
        // the inflaters are kept per thread and reused: one that failed half way must start clean for the next file
        var pixels = Mixed(64 * 64 * 3, 8);
        var lines = CraftedImages.PngScanlines(pixels, 64, 64, 3, y => y % 5);
        var data = CraftedImages.Zlib(lines);
        var goodPng = CraftedImages.Png(64, 64, 2, ("IDAT", data));
        var goodTiff = SmallTiff(pixels, 64, 64, 3, compression: 8, predictor: 2, rowsPerStrip: 9);
        var wrongChecksum = (byte[])data.Clone();
        wrongChecksum[wrongChecksum.Length - 1] ^= 0x55;
        byte[][] bad =
        [
            data.AsSpan(0, data.Length / 3).ToArray(),
            wrongChecksum,
            CraftedImages.Zlib(new byte[4_000_000]),
            [0x78, 0x9C, .. Noise(500, 9)],
            [.. data.AsSpan(0, data.Length / 2), .. Noise(100, 10)],
        ];

        foreach (var stream in bad)
        {
            // whether the damaged file is refused or decoded as far as it goes is not the point: the next file is
            DecodePng(CraftedImages.Png(64, 64, 2, ("IDAT", stream)), "damaged.png");
            using (var decoded = FastPngDecoder.TryDecode(goodPng, DecodeRequest.Full(Pixels)))
            {
                Assert.NotNull(decoded);
                Assert.True(decoded.AsSpan().SequenceEqual(pixels), "PNG decoded after a damaged PNG: the pixels differ");
            }

            DecodeTiff(CraftedImages.Tiff(64, 64, 3, 8, 1, 64, [stream]), "damaged.tif");
            using (var decoded = FastTiffDecoder.TryDecode(goodTiff, DecodeRequest.Full(Pixels), parallel: false))
            {
                Assert.NotNull(decoded);
                Assert.True(decoded.AsSpan().SequenceEqual(pixels), "TIFF decoded after a damaged TIFF: the pixels differ");
            }
        }
    }
#endif

    // ---- TIFF ------------------------------------------------------------------------------------

    private static byte[] Compress(byte[] strip, ushort compression) => compression switch
    {
        5 => CraftedImages.Lzw(strip),
        8 => CraftedImages.Zlib(strip),
        _ => strip,
    };

    /// <summary>A TIFF of the given pixels, cut into strips of <paramref name="rowsPerStrip"/> rows.</summary>
    private static byte[] SmallTiff(byte[] pixels, int width, int height, int bands, ushort compression, ushort predictor, int rowsPerStrip,
        byte[]? photoshop = null, byte[]? icc = null, ushort photometric = 0xFFFF)
    {
        var stored = predictor == 2 ? CraftedImages.Predict(pixels, width, height, bands) : pixels;
        var strips = new List<byte[]>();
        for (var y = 0; y < height; y += rowsPerStrip)
        {
            var rows = Math.Min(rowsPerStrip, height - y);
            strips.Add(Compress(stored.AsSpan(y * width * bands, rows * width * bands).ToArray(), compression));
        }
        return CraftedImages.Tiff((uint)width, (uint)height, bands, compression, predictor, (uint)rowsPerStrip, strips, photoshop, icc, photometric);
    }

    /// <summary>Deflate strips need zlib, which the library has from .NET 6 on; before that such a file goes to libvips.</summary>
    private static bool FastPathHas(ushort compression) =>
#if NET6_0_OR_GREATER
        true;
#else
        compression != 8;
#endif

    [Fact]
    public void Tiff_decoder_returns_the_exact_pixels_for_every_codec_predictor_and_strip_layout()
    {
        const int height = 7;
        foreach (var bands in new[] { 1, 2, 3, 4 })
            foreach (var width in Widths)
                foreach (var compression in new ushort[] { 1, 5, 8 })
                    foreach (var predictor in new ushort[] { 1, 2 })
                        foreach (var rowsPerStrip in new[] { 1, 3, 7 })
                        {
                            if (compression == 1 && predictor == 2) continue;
                            var pixels = Mixed(width * height * bands, width * 7 + bands);
                            var tiff = SmallTiff(pixels, width, height, bands, compression, predictor, rowsPerStrip);
                            foreach (var parallel in new[] { false, true })
                            {
                                using var decoded = FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(Pixels), parallel);
                                var what = $"{width} x {height}, {bands} band(s), compression {compression}, predictor {predictor}, {rowsPerStrip} row(s) a strip, parallel {parallel}";
                                if (decoded == null)
                                {
                                    if (FastPathHas(compression)) Assert.Fail($"{what}: not decoded");
                                    continue;
                                }
                                Assert.Equal((width, height, bands), (decoded.Width, decoded.Height, decoded.Bands));
                                if (!decoded.AsSpan().SequenceEqual(pixels)) Assert.Fail($"{what}: the pixels differ");
                            }
                        }
    }

    [Fact]
    public void Tiff_strips_decoded_in_parallel_land_where_they_belong()
    {
        const int width = 640, height = 481;
        foreach (var bands in new[] { 1, 3, 4 })
            foreach (var compression in new ushort[] { 1, 5, 8 })
                foreach (var predictor in new ushort[] { 1, 2 })
                    foreach (var rowsPerStrip in new[] { 16, 37 })
                    {
                        if (compression == 1 && predictor == 2) continue;
                        if (!FastPathHas(compression)) continue;
                        var pixels = Mixed(width * height * bands, bands * 13 + compression);
                        var tiff = SmallTiff(pixels, width, height, bands, compression, predictor, rowsPerStrip);
                        using var decoded = FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(Pixels), parallel: true);
                        Assert.NotNull(decoded);
                        Assert.True(decoded.AsSpan().SequenceEqual(pixels), $"{bands} band(s), compression {compression}, predictor {predictor}, {rowsPerStrip} rows a strip: the pixels differ");
                    }
    }

    [Fact]
    public void White_is_zero_tiff_is_inverted_once()
    {
        var pixels = Mixed(33 * 9, 3);
        foreach (var compression in new ushort[] { 1, 5 })
        {
            var tiff = SmallTiff(pixels, 33, 9, 1, compression, 1, 4, photometric: 0);
            using var decoded = FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(Pixels), parallel: false);
            Assert.NotNull(decoded);
            Assert.True(decoded.AsSpan().SequenceEqual(pixels.Select(b => (byte)~b).ToArray()), $"compression {compression}: the pixels differ");
        }
    }

    [Fact]
    public void Tiff_directory_with_any_field_set_to_an_extreme_ends_in_a_documented_exception_or_a_picture()
    {
        var pixels = Mixed(64 * 64 * 3, 4);
        var resources = CraftedImages.Resource(2000, "Path 1", CraftedImages.PathData([(0.25, 0.25), (0.75, 0.25), (0.75, 0.75), (0.25, 0.75)]));
        var cases = new List<(string, byte[])>();
        foreach (var compression in new ushort[] { 1, 5, 8 })
        {
            var tiff = SmallTiff(pixels, 64, 64, 3, compression, (ushort)(compression == 1 ? 1 : 2), 16, resources, Noise(200, 1));
            var entries = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(8));
            var length = (uint)tiff.Length;
            uint[] values = [0, 1, 2, 3, 5, 8, 0xFFFF, 0x10000, 0x7FFFFFFF, 0x80000000, 0xFFFFFFF0, 0xFFFFFFFF, length - 1, length, length + 1, length - 4];
            ushort[] types = [0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 13, 16, 0xFFFF];
            for (var i = 0; i < entries; i++)
            {
                var tag = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(10 + i * 12));
                foreach (var type in types) cases.Add(($"c{compression}-tag-{tag}-type-{type}.tif", CraftedImages.PatchTiff(tiff, tag, type: type)));
                foreach (var value in values)
                {
                    cases.Add(($"c{compression}-tag-{tag}-count-{value:x}.tif", CraftedImages.PatchTiff(tiff, tag, count: value)));
                    cases.Add(($"c{compression}-tag-{tag}-value-{value:x}.tif", CraftedImages.PatchTiff(tiff, tag, value: value)));
                    cases.Add(($"c{compression}-tag-{tag}-both-{value:x}.tif", CraftedImages.PatchTiff(tiff, tag, count: value, value: value)));
                }
            }

            // the header and the directory itself
            foreach (var value in values)
            {
                var copy = (byte[])tiff.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(4), value);
                cases.Add(($"c{compression}-directory-at-{value:x}.tif", copy));
                copy = (byte[])tiff.Clone();
                BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(8), (ushort)value);
                cases.Add(($"c{compression}-directory-of-{(ushort)value:x}-entries.tif", copy));
                copy = (byte[])tiff.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(10 + entries * 12), value);
                cases.Add(($"c{compression}-next-directory-at-{value:x}.tif", copy));
            }
            var bigEndian = (byte[])tiff.Clone();
            bigEndian[0] = bigEndian[1] = (byte)'M';
            cases.Add(($"c{compression}-big-endian-mark.tif", bigEndian));
            var bigTiff = (byte[])tiff.Clone();
            bigTiff[2] = 43;
            cases.Add(($"c{compression}-bigtiff-mark.tif", bigTiff));

            // the strip table pointing at itself, at the directory and past the end
            var offsetsAt = BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(CraftedImages.TiffEntry(tiff, 273) + 8));
            var countsAt = BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(CraftedImages.TiffEntry(tiff, 279) + 8));
            foreach (var value in values)
                for (var strip = 0; strip < 4; strip += 3)
                {
                    var copy = (byte[])tiff.Clone();
                    BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan((int)offsetsAt + strip * 4), value);
                    cases.Add(($"c{compression}-strip-{strip}-at-{value:x}.tif", copy));
                    copy = (byte[])tiff.Clone();
                    BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan((int)countsAt + strip * 4), value);
                    cases.Add(($"c{compression}-strip-{strip}-of-{value:x}-bytes.tif", copy));
                }
        }

        AllContained(cases, FastTiff, ViaGenerate, ViaInspect, ViaClippingPath);
    }

    [Fact]
    public void Hostile_tiff_strips_end_in_a_documented_exception_or_a_picture()
    {
        var pixels = Mixed(40 * 30 * 3, 9);
        var zlib = CraftedImages.Zlib(pixels);
        var lzw = CraftedImages.Lzw(pixels);
        var cases = new List<(string, byte[])>();
        void Add(string name, ushort compression, params byte[][] strips) =>
            cases.Add((name + ".tif", CraftedImages.Tiff(40, 30, 3, compression, 1, (uint)(30 / strips.Length), strips)));

        Add("deflate-empty", 8, Array.Empty<byte>());
        Add("deflate-one-byte", 8, [0x78]);
        Add("deflate-header-only", 8, [0x78, 0x9C]);
        Add("deflate-half", 8, zlib.AsSpan(0, zlib.Length / 2).ToArray());
        Add("deflate-no-checksum", 8, zlib.AsSpan(0, zlib.Length - 4).ToArray());
        Add("deflate-raw", 8, zlib.AsSpan(2).ToArray());
        Add("deflate-preset-dictionary", 8, [0x78, 0xBB, .. zlib.AsSpan(2)]);
        Add("deflate-small-window", 8, [0x08, 0x1D, .. zlib.AsSpan(2)]);
        Add("deflate-not-deflate", 8, [0x79, 0x9C, .. zlib.AsSpan(2)]);
        Add("deflate-noise", 8, Noise(700, 1));
        Add("deflate-too-long", 8, CraftedImages.Zlib(new byte[2_000_000]));
        Add("deflate-two-streams", 8, [.. zlib, .. zlib]);
        Add("deflate-good-then-bad", 8, CraftedImages.Zlib(pixels.AsSpan(0, 1800).ToArray()), [0x78, 0xBB, 1, 2, 3]);
        Add("deflate-lzw-data", 8, lzw);
        Add("lzw-empty", 5, Array.Empty<byte>());
        Add("lzw-one-byte", 5, [0x80]);
        Add("lzw-half", 5, lzw.AsSpan(0, lzw.Length / 2).ToArray());
        Add("lzw-noise", 5, Noise(700, 2));
        Add("lzw-zlib-data", 5, zlib);
        Add("lzw-too-long", 5, CraftedImages.Lzw(new byte[2_000_000]));
        Add("lzw-never-cleared", 5, CraftedImages.Lzw(Noise(3600, 3), clearWhenFull: false));
        Add("lzw-good-then-bad", 5, CraftedImages.Lzw(pixels.AsSpan(0, 1800).ToArray()), Noise(300, 4));
        Add("raw-too-short", 1, pixels.AsSpan(0, 3599).ToArray());

        AllContained(cases, FastTiff, ViaGenerate, ViaClippingPath);
    }

    // ---- TIFF LZW --------------------------------------------------------------------------------

    private static byte[] GreyLzwTiff(int width, int height, byte[] stream) => CraftedImages.Tiff((uint)width, (uint)height, 1, 5, 1, (uint)height, [stream]);

    [Fact]
    public void Lzw_decoder_returns_the_exact_bytes_for_runs_noise_and_a_table_that_fills_up()
    {
        const int width = 1000, height = 120;
        var sources = new (string Name, byte[] Data)[]
        {
            ("zeros", new byte[width * height]),                                               // one string growing by a byte each code
            ("noise", Noise(width * height, 1)),                                               // the table fills and is cleared, many times
            ("mixed", Mixed(width * height, 2)),
            ("two-values", Noise(width * height, 3).Select(b => (byte)(b & 1)).ToArray()),
            ("period-3", Enumerable.Range(0, width * height).Select(i => (byte)(i % 3)).ToArray()),
        };
        foreach (var (name, data) in sources)
        {
            // as libtiff writes it
            using (var decoded = FastTiffDecoder.TryDecode(GreyLzwTiff(width, height, CraftedImages.Lzw(data)), DecodeRequest.Full(Pixels), parallel: false))
            {
                Assert.NotNull(decoded);
                Assert.True(decoded.AsSpan().SequenceEqual(data), $"{name}: the bytes differ");
            }

            // a table left full, and a stream that goes on past the strip: refused, or exactly the strip
            var longer = new byte[data.Length + 9000];
            data.CopyTo(longer, 0);
            new Random(4).NextBytes(longer.AsSpan(data.Length));
            foreach (var (variant, stream) in new[] { ("never cleared", CraftedImages.Lzw(data, clearWhenFull: false)), ("too long", CraftedImages.Lzw(longer)) })
            {
                using var decoded = FastTiffDecoder.TryDecode(GreyLzwTiff(width, height, stream), DecodeRequest.Full(Pixels), parallel: false);
                if (decoded != null) Assert.True(decoded.AsSpan().SequenceEqual(data), $"{name}, {variant}: the bytes differ");
            }
        }
    }

    /// <summary>
    /// The LZW decoder writes through raw pointers with copies of eight bytes at a time. Here it decodes into the middle of a
    /// block whose every other byte is a known value, from the middle of another: after any stream, well formed or not, the
    /// bytes around the output are untouched, the result does not depend on what lies after the input, and a stream the
    /// reference decoder accepts gives the reference's bytes.
    /// </summary>
    [Fact]
    public void Lzw_decoder_never_writes_outside_its_output_nor_reads_outside_its_input()
    {
        var method = typeof(FastTiffDecoder).GetMethod("DecodeLzw", BindingFlags.NonPublic | BindingFlags.Static);
        if (method == null || method.GetParameters().Length != 5 || method.ReturnType != typeof(bool))
            Assert.Fail("FastTiffDecoder.DecodeLzw(byte* src, int srcLen, byte* dst, int dstLen, CancellationToken) has changed: update this test.");

        const int guard = 256;
        var random = new Random(11);
        var streams = new List<byte[]>();
        var seeds = new[]
        {
            CraftedImages.Lzw(new byte[5000]),
            CraftedImages.Lzw(Noise(9000, 1)),
            CraftedImages.Lzw(Mixed(9000, 2)),
            CraftedImages.Lzw(Noise(20_000, 3), clearWhenFull: false),
            CraftedImages.Lzw(Enumerable.Range(0, 6000).Select(i => (byte)(i % 2)).ToArray()),
        };
        streams.AddRange(seeds);
        streams.Add([]);
        streams.Add([0x80]);
        streams.Add([0x80, 0x00]);
        streams.Add(Enumerable.Repeat((byte)0x80, 3000).ToArray());                        // clear codes and codes far ahead of the table
        streams.Add(Enumerable.Repeat((byte)0xFF, 3000).ToArray());                        // code 511 from an empty table
        streams.Add(Enumerable.Repeat((byte)0x00, 3000).ToArray());
        // the code one past the table as the very first code, and after a clear
        var bits = new CraftedImages.LzwBits();
        bits.Write(256, 9); bits.Write(258, 9); bits.Write(258, 9); bits.Write(257, 9);
        streams.Add(bits.ToArray());
        bits = new CraftedImages.LzwBits();
        bits.Write(65, 9); bits.Write(258, 9); bits.Write(259, 9); bits.Write(260, 9); bits.Write(300, 9);
        streams.Add(bits.ToArray());
        // one string doubled until it is far longer than any output
        bits = new CraftedImages.LzwBits();
        bits.Write(256, 9); bits.Write(0, 9);
        for (int code = 258, size = 9; code < 4094; code++)
        {
            bits.Write(code, size);
            if (code + 1 is 511 or 1023 or 2047) size++;
        }
        streams.Add(bits.ToArray());
        for (var i = 0; i < 1500; i++)
        {
            var mutated = (byte[])seeds[i % seeds.Length].Clone();
            var changes = 1 + random.Next(4);
            for (var c = 0; c < changes; c++)
            {
                var at = random.Next(Math.Min(mutated.Length, i % 3 == 0 ? 40 : mutated.Length));
                mutated[at] = (byte)(i % 2 == 0 ? mutated[at] ^ (1 << random.Next(8)) : random.Next(256));
            }
            streams.Add(i % 4 == 0 ? mutated.AsSpan(0, random.Next(mutated.Length)).ToArray() : mutated);
        }
        for (var i = 0; i < 500; i++) streams.Add(Noise(1 + random.Next(600), 1000 + i));

        int[] outputLengths = [0, 1, 2, 7, 8, 9, 15, 16, 17, 255, 256, 257, 4095, 5000, 9000];
        var largest = streams.Max(s => s.Length);
        var input = Marshal.AllocHGlobal(guard + largest + guard);
        var output = Marshal.AllocHGlobal(guard + outputLengths.Max() + guard);
        try
        {
            var checkedAgainstReference = 0;
            for (var s = 0; s < streams.Count; s++)
            {
                var stream = streams[s];
                foreach (var length in s < 20 ? outputLengths : [outputLengths[s % outputLengths.Length], 9000])
                {
                    byte[]? first = null;
                    var firstResult = false;
                    foreach (var after in new byte[] { 0x00, 0xFF })
                    {
                        // what follows the input differs between the two runs; what surrounds the output is 0xA5
                        var inputBlock = new byte[guard + largest + guard];
                        inputBlock.AsSpan().Fill(after);
                        stream.CopyTo(inputBlock, guard);
                        Marshal.Copy(inputBlock, 0, input, inputBlock.Length);
                        var outputBlock = new byte[guard + length + guard];
                        outputBlock.AsSpan().Fill(0xA5);
                        Marshal.Copy(outputBlock, 0, output, outputBlock.Length);

                        var result = (bool)method.Invoke(null, [input + guard, stream.Length, output + guard, length, CancellationToken.None])!;

                        Marshal.Copy(output, outputBlock, 0, outputBlock.Length);
                        for (var i = 0; i < guard; i++)
                            if (outputBlock[i] != 0xA5 || outputBlock[guard + length + i] != 0xA5)
                                Assert.Fail($"stream {s} ({stream.Length} bytes) into {length} bytes: wrote outside the output, {(outputBlock[i] != 0xA5 ? guard - i + " byte(s) before" : i + " byte(s) after")}");
                        var decoded = outputBlock.AsSpan(guard, length).ToArray();
                        if (first == null)
                        {
                            first = decoded;
                            firstResult = result;
                            continue;
                        }
                        if (result != firstResult || (result && !decoded.AsSpan().SequenceEqual(first)))
                            Assert.Fail($"stream {s} ({stream.Length} bytes) into {length} bytes: the result depends on the bytes after the input");

                        var (expected, wellFormed) = CraftedImages.LzwReference(stream, length);
                        if (result && wellFormed && expected.Length == length)
                        {
                            checkedAgainstReference++;
                            if (!decoded.AsSpan().SequenceEqual(expected))
                                Assert.Fail($"stream {s} ({stream.Length} bytes) into {length} bytes: accepted, but the bytes differ from the reference decoder's");
                        }
                    }
                }
            }
            Assert.True(checkedAgainstReference > 50, $"only {checkedAgainstReference} streams were compared with the reference decoder");
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }

    // ---- the resizer -----------------------------------------------------------------------------

    [Fact]
    public void Resizer_keeps_a_flat_colour_flat_for_every_tiny_source_and_target()
    {
        // a weight that is read from outside its table, or a row from outside the picture, shows as a wrong value
        int[] sides = [1, 2, 3, 5, 17, 64];
        int[] targets = [1, 2, 3, 7, 16, 100];
        foreach (var bands in new[] { 1, 2, 3, 4 })
            foreach (var width in sides)
                foreach (var height in sides)
                {
                    using var source = PixelBuffer.Allocate(width, height, bands);
                    source.AsSpan().Fill(200);
                    foreach (var targetWidth in targets)
                        foreach (var targetHeight in targets)
                            foreach (var parallel in new[] { false, true })
                            {
                                using var resized = SimdResizer.Resize(source, targetWidth, targetHeight, parallel);
                                Assert.Equal((targetWidth, targetHeight, bands), (resized.Width, resized.Height, resized.Bands));
                                foreach (var value in resized.AsSpan())
                                    if (value is < 199 or > 201)
                                        Assert.Fail($"{width} x {height} x {bands} to {targetWidth} x {targetHeight}, parallel {parallel}: a flat 200 came out as {value}");
                            }
                }
    }

    /// <summary>
    /// The resizer premultiplies the rows it reads into a scratch, eight pixels at a time where it can. Every colour with
    /// every alpha must come out as the rounded product, from any first column to any last one, and nothing else is written.
    /// </summary>
    [Fact]
    public void Premultiplying_rows_gives_the_rounded_product_for_every_colour_and_alpha_and_writes_nothing_else()
    {
        var method = typeof(SimdResizer).GetMethod("PremultiplyRows", BindingFlags.NonPublic | BindingFlags.Static);
        if (method == null || method.GetParameters().Length != 7)
            Assert.Fail("SimdResizer.PremultiplyRows(byte* src, byte* dst, int rowBytes, int rows, int bands, int from, int to) has changed: update this test.");

        const int width = 256, rows = 256, guard = 64;
        (int From, int To)[] ranges = [(0, 256), (1, 256), (3, 250), (7, 8), (5, 5), (0, 9), (0, 8), (0, 7), (250, 256), (11, 28), (16, 48)];
        foreach (var bands in new[] { 4, 2 })
        {
            var rowBytes = width * bands;
            var pixels = new byte[rows * rowBytes];
            for (var alpha = 0; alpha < rows; alpha++)
                for (var x = 0; x < width; x++)
                {
                    var at = alpha * rowBytes + x * bands;
                    pixels[at] = (byte)x;
                    if (bands == 4)
                    {
                        pixels[at + 1] = (byte)(255 - x);
                        pixels[at + 2] = (byte)(x * 7 + alpha);
                    }
                    pixels[at + bands - 1] = (byte)alpha;
                }

            var source = Marshal.AllocHGlobal(pixels.Length);
            var target = Marshal.AllocHGlobal(pixels.Length + 2 * guard);
            try
            {
                Marshal.Copy(pixels, 0, source, pixels.Length);
                var block = new byte[pixels.Length + 2 * guard];
                foreach (var (from, to) in ranges)
                {
                    block.AsSpan().Fill(0xA5);
                    Marshal.Copy(block, 0, target, block.Length);
                    method.Invoke(null, [source, target + guard, rowBytes, rows, bands, from, to]);
                    Marshal.Copy(target, block, 0, block.Length);

                    for (var i = 0; i < block.Length; i++)
                    {
                        var at = i - guard;
                        var inside = at >= 0 && at < pixels.Length && at % rowBytes / bands >= from && at % rowBytes / bands < to;
                        byte expected = 0xA5;
                        if (inside)
                        {
                            var pixel = at - at % bands;
                            int alpha = pixels[pixel + bands - 1];
                            expected = at % bands == bands - 1 ? (byte)alpha : (byte)((pixels[at] * alpha + 127) / 255);
                        }
                        if (block[i] != expected)
                            Assert.Fail($"{bands} bands, columns {from} to {to}: byte {at} (row {at / rowBytes}, column {at % rowBytes / bands}, band {at % bands}) is {block[i]}, expected {expected}");
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(source);
                Marshal.FreeHGlobal(target);
            }
        }
    }

    [Fact]
    public void Resizer_keeps_a_flat_translucent_colour_flat_when_it_crops()
    {
        // the columns outside the crop are never premultiplied: a filter that read one of them would show it here
        (int Width, int Height)[] sources = [(301, 97), (97, 301), (1000, 37), (64, 64), (2100, 1300)];
        (int Width, int Height)[] targets = [(50, 50), (33, 77), (128, 16), (1, 1), (700, 900)];
        foreach (var bands in new[] { 2, 4 })
            foreach (var alpha in new[] { 64, 128, 200, 255 })
                foreach (var (width, height) in sources)
                {
                    using var source = PixelBuffer.Allocate(width, height, bands);
                    byte[] colour = bands == 4 ? [200, 100, 50, (byte)alpha] : [200, (byte)alpha];
                    var span = source.AsSpan();
                    for (var i = 0; i < span.Length; i++) span[i] = colour[i % bands];
                    var tolerance = (int)Math.Ceiling(1.5 * 255 / alpha) + 1;

                    foreach (var (targetWidth, targetHeight) in targets)
                        foreach (var crop in new[] { SimdResizer.CropMode.Centre, SimdResizer.CropMode.Low })
                            foreach (var parallel in new[] { false, true })
                            {
                                using var resized = SimdResizer.Cover(source, targetWidth, targetHeight, crop, parallel);
                                Assert.Equal((targetWidth, targetHeight, bands), (resized.Width, resized.Height, resized.Bands));
                                var result = resized.AsSpan();
                                for (var i = 0; i < result.Length; i++)
                                {
                                    var band = i % bands;
                                    var allowed = band == bands - 1 ? 1 : tolerance;
                                    if (Math.Abs(result[i] - colour[band]) > allowed)
                                        Assert.Fail($"{width} x {height} x {bands}, alpha {alpha}, to {targetWidth} x {targetHeight}, {crop}, parallel {parallel}: band {band} of pixel {i / bands} is {result[i]}, not {colour[band]}");
                                }
                            }
                }
    }

    /// <summary>
    /// A zlib stream of <paramref name="literals"/> and then one match of <paramref name="length"/> (3 to 10) bytes,
    /// 10 back: the match an AVX-512 build of zlib-ng loads as 16 bytes. Returns the stream and what it inflates to.
    /// </summary>
    private static (byte[] Stream, byte[] Raw) EndingInMatch(byte[] literals, int length)
    {
        byte[] raw = [.. literals, .. literals.AsSpan(literals.Length - 10, length).ToArray()];
        var bits = new List<bool>();
        void Low(int value, int count) { for (var i = 0; i < count; i++) bits.Add((value >> i & 1) != 0); }
        void Code(int value, int count) { for (var i = count - 1; i >= 0; i--) bits.Add((value >> i & 1) != 0); }
        Low(1, 1);                                          // the last block, with the fixed codes
        Low(1, 2);
        foreach (var b in literals)
            if (b < 144) Code(0x30 + b, 8);
            else Code(0x190 + b - 144, 9);
        Code(length - 2, 7);                                // length codes 257 to 264 stand for 3 to 10
        Code(6, 5);                                         // distance 9 to 12, by two more bits
        Low(1, 2);
        Code(0, 7);
        uint a = 1, c = 0;
        foreach (var b in raw) { a = (a + b) % 65521; c = (c + a) % 65521; }
        var packed = new byte[(bits.Count + 7) / 8];
        for (var i = 0; i < bits.Count; i++) if (bits[i]) packed[i / 8] |= (byte)(1 << i % 8);
        return ([0x78, 0x01, .. packed, (byte)(c >> 8), (byte)c, (byte)(a >> 8), (byte)a], raw);
    }

    [Fact]
    public void Inflating_never_reads_past_the_end_of_the_pixels()
    {
        // seen on an Intel Xeon with AVX-512 only; elsewhere this checks that the end of the data arrives unharmed
        var before = NativeBuffers.Guarded;
        NativeBuffers.Guarded = true;
        try
        {
            for (var size = 10; size <= 400; size += size < 100 ? 1 : 37)
                for (var length = 3; length <= 10; length++)
                {
                    var literals = Enumerable.Range(0, size).Select(i => (byte)(i == 0 ? 0 : i * 37)).ToArray();
                    var (stream, raw) = EndingInMatch(literals, length);

                    var png = CraftedImages.Png((uint)raw.Length - 1, 1, 0, ("IDAT", stream));
                    using var fromPng = FastPngDecoder.TryDecode(png, DecodeRequest.Full(1_000_000));
#if NET6_0_OR_GREATER
                    Assert.NotNull(fromPng);
#endif
                    if (fromPng != null) Assert.Equal(raw.AsSpan(1).ToArray(), fromPng.AsSpan().ToArray());

                    var tiff = CraftedImages.Tiff((uint)raw.Length, 1, 1, 8, 1, 1, [stream]);
                    using var fromTiff = FastTiffDecoder.TryDecode(tiff, DecodeRequest.Full(1_000_000), parallel: false);
                    Assert.NotNull(fromTiff);
                    Assert.Equal(raw, fromTiff!.AsSpan().ToArray());
                }
        }
        finally { NativeBuffers.Guarded = before; }
    }

    [Fact]
    public void Zlib_is_never_given_the_last_bytes_of_a_buffer()
    {
        foreach (var length in new[] { 1, 15, 16, 17, 64, 262_143, 262_144, 262_160, 262_161, 600_000 })
            for (var done = 0; done < length;)
            {
                var next = InflateTail.Next(done, length, out var viaTail);
                Assert.True(next > 0);
                if (viaTail) Assert.True(next + InflateTail.Margin <= InflateTail.Scratch && done + next == length);
                else Assert.True(done + next + InflateTail.Margin <= length);
                done += next;
            }
    }
}
