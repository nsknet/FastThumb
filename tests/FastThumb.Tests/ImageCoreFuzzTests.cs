using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using FastThumb.Images;
using FastThumb.Tests.Fixtures;

namespace FastThumb.Tests;

/// <summary>
/// Generated files and pictures by the thousand against the code of the image core that works through pointers: the PNG
/// and TIFF decoders, the clipping path reader, the resizer and the PNG encoder. They run with
/// <see cref="NativeBuffers.Guarded"/> set, so one byte read or written outside a pixel buffer or a scratch buffer stops the
/// test process on the spot instead of passing unnoticed; what a test here asserts on top is that a call ends in a picture,
/// in nothing, or in a documented exception, and that what can be checked of a picture is right.
/// <para>
/// Each case is made from a seed and its number alone, so a failure names the case to run again. As part of the suite
/// a fixed number of cases run. For a long run set <c>FASTTHUMB_FUZZ_SECONDS</c> (per test; cases then go on from
/// <c>FASTTHUMB_FUZZ_START</c>, default 0, until the time is up), and <c>FASTTHUMB_FUZZ_MARKER</c> to a file that is
/// rewritten with the case about to run, which is the one to look at when the process dies. <c>FASTTHUMB_FUZZ_SEED</c>
/// changes the seed. <c>FASTTHUMB_GUARD_PAGES=1</c> runs every test of the assembly with guarded buffers.
/// </para>
/// </summary>
[Collection(Timed.Name)]
public class ImageCoreFuzzTests
{
    private static readonly int Seed = int.TryParse(Environment.GetEnvironmentVariable("FASTTHUMB_FUZZ_SEED"), out var seed) ? seed : 20261222;
    private static readonly double Seconds = double.TryParse(Environment.GetEnvironmentVariable("FASTTHUMB_FUZZ_SECONDS"), out var seconds) ? seconds : 0;
    private static readonly int Start = int.TryParse(Environment.GetEnvironmentVariable("FASTTHUMB_FUZZ_START"), out var start) ? start : 0;
    private static readonly string? Marker = Environment.GetEnvironmentVariable("FASTTHUMB_FUZZ_MARKER");
    private static readonly DecodeRequest Request = DecodeRequest.Full(4_000_000);

    [ModuleInitializer]
    internal static void GuardEveryTestWhenAsked()
    {
        if (Environment.GetEnvironmentVariable("FASTTHUMB_GUARD_PAGES") == "1") NativeBuffers.Guarded = true;
    }

    /// <summary>Runs <paramref name="one"/> for case after case with guarded buffers; it gets the case's own random source.</summary>
    private static void Run(string target, int cases, Action<Random, int> one)
    {
        var before = NativeBuffers.Guarded;
        NativeBuffers.Guarded = true;
        var clock = Stopwatch.StartNew();
        var number = Seconds > 0 ? Start : 0;
        try
        {
            for (var done = 0; Seconds > 0 ? clock.Elapsed.TotalSeconds < Seconds : done < cases; done++, number++)
            {
                if (Marker != null) File.WriteAllText(Marker, $"{target} seed {Seed} case {number}");
                try { one(new Random(unchecked(Seed * 31 + number)), number); }
                catch (Exception e) when (e is not Xunit.Sdk.XunitException)
                {
                    Assert.Fail($"{target}, seed {Seed}, case {number}: {e}");
                }
            }
            if (Marker != null) File.WriteAllText(Marker, $"{target} seed {Seed}: finished at case {number} without a failure");
        }
        finally { NativeBuffers.Guarded = before; }
    }

    /// <summary>What a decoder of the image core may answer to any bytes at all: these exceptions, or a value.</summary>
    private static T? Contained<T>(Func<T?> call) where T : class
    {
        try { return call(); }
        catch (Exception caught)
        {
            var e = ThumbnailGenerator.Unwrap(caught);
            if (e is ThumbnailException or IOException) return null;
            throw;
        }
    }

    private static readonly uint[] Interesting = [0, 1, 2, 3, 4, 7, 8, 9, 15, 16, 17, 255, 256, 257, 65535, 65536, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFE, 0xFFFFFFFF];

    private static uint Pick(Random random, int around) => random.Next(3) switch
    {
        0 => Interesting[random.Next(Interesting.Length)],
        1 => (uint)Math.Max(0, around + random.Next(-3, 4)),
        _ => (uint)random.Next(),
    };

    /// <summary>Bytes that compress the way pictures do: runs, repeats of what came before, and noise.</summary>
    private static byte[] Content(Random random, int length)
    {
        var bytes = new byte[length];
        for (var at = 0; at < length;)
        {
            var run = Math.Min(length - at, 1 + random.Next(random.Next(2) == 0 ? 8 : 600));
            switch (random.Next(3))
            {
                case 0:
                    bytes.AsSpan(at, run).Fill((byte)random.Next(256));
                    break;
                case 1 when at > 0:
                    var from = random.Next(at);
                    for (var i = 0; i < run; i++) bytes[at + i] = bytes[from + i % (at - from)];
                    break;
                default:
                    for (var i = 0; i < run; i++) bytes[at + i] = (byte)random.Next(256);
                    break;
            }
            at += run;
        }
        return bytes;
    }

    /// <summary>The file with a few bytes changed, cut, repeated or dropped, as a damaged or hostile copy would be.</summary>
    private static byte[] Damage(Random random, byte[] file)
    {
        var bytes = new List<byte>(file);
        for (var changes = random.Next(1, 4); changes > 0 && bytes.Count > 0; changes--)
        {
            var at = random.Next(bytes.Count);
            switch (random.Next(6))
            {
                case 0: bytes[at] = (byte)random.Next(256); break;
                case 1: bytes[at] = (byte)(bytes[at] ^ (1 << random.Next(8))); break;
                case 2:
                    var value = Interesting[random.Next(Interesting.Length)];
                    for (var i = 0; i < 4 && at + i < bytes.Count; i++)
                        bytes[at + i] = (byte)(random.Next(2) == 0 ? value >> (8 * i) : value >> (24 - 8 * i));
                    break;
                case 3: bytes.RemoveRange(at, bytes.Count - at); break;
                case 4: bytes.RemoveRange(at, Math.Min(bytes.Count - at, 1 + random.Next(40))); break;
                default: bytes.InsertRange(at, bytes.GetRange(at, Math.Min(bytes.Count - at, 1 + random.Next(40)))); break;
            }
        }
        return [.. bytes];
    }

    private static int PngBytesPerPixel(int colourType) => colourType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };

    /// <summary>
    /// A PNG of a random shape: usually well formed apart from what the case sets out to get wrong (scanline data of another
    /// length, filter types that do not exist, a palette shorter than its indices, data split anywhere), sometimes damaged
    /// on top. Returns the pixels the file holds when it is one a decoder must read exactly.
    /// </summary>
    private static (byte[] File, byte[]? Pixels, int Width, int Height, int Bands) MakePng(Random random)
    {
        int[] types = [0, 2, 3, 4, 6];
        var colourType = types[random.Next(types.Length)];
        var width = random.Next(4) == 0 ? 1 + random.Next(300) : 1 + random.Next(70);
        var height = 1 + random.Next(random.Next(4) == 0 ? 60 : 12);
        var bpp = PngBytesPerPixel(colourType);
        var pixels = Content(random, width * height * bpp);
        var exact = true;

        var paletteEntries = 256;
        var chunks = new List<(string Type, byte[] Data)>();
        if (colourType == 3)
        {
            var paletteBytes = 768;
            if (random.Next(4) == 0)
            {
                paletteBytes = random.Next(0, 800);
                exact = false;
            }
            paletteEntries = paletteBytes / 3;
            chunks.Add(("PLTE", Content(random, paletteBytes)));
            if (random.Next(2) == 0) chunks.Add(("tRNS", Content(random, random.Next(0, 300))));
        }
        else if (random.Next(8) == 0)
        {
            chunks.Add(("tRNS", Content(random, random.Next(0, 8))));
            exact = false;
        }
        if (random.Next(6) == 0) chunks.Add(("iCCP", CraftedImages.IccpChunk(Content(random, random.Next(0, 400)))));
        if (random.Next(6) == 0) chunks.Add(("eXIf", Content(random, random.Next(0, 60))));

        var filterKind = random.Next(7);
        var raw = CraftedImages.PngScanlines(pixels, width, height, bpp, y => filterKind < 5 ? filterKind : (y * 7 + filterKind) % 5);
        if (random.Next(5) == 0)
        {
            exact = false;
            switch (random.Next(4))
            {
                case 0: raw = raw.AsSpan(0, random.Next(raw.Length)).ToArray(); break;
                case 1: raw = [.. raw, .. Content(random, 1 + random.Next(200))]; break;
                case 2: raw[random.Next(height) * (width * bpp + 1)] = (byte)random.Next(5, 256); break;
                default: raw = Content(random, raw.Length); break;
            }
        }
        var data = CraftedImages.Zlib(raw);
        if (random.Next(10) == 0)
        {
            data = Damage(random, data);
            exact = false;
        }
        for (var at = 0; at < data.Length;)
        {
            var part = random.Next(3) == 0 ? Math.Min(data.Length - at, 1 + random.Next(9)) : data.Length - at;
            chunks.Add(("IDAT", data.AsSpan(at, part).ToArray()));
            at += part;
        }

        uint declaredWidth = (uint)width, declaredHeight = (uint)height;
        if (random.Next(8) == 0)
        {
            exact = false;
            if (random.Next(2) == 0) declaredWidth = Pick(random, width);
            else declaredHeight = Pick(random, height);
        }
        var file = CraftedImages.Png(declaredWidth, declaredHeight, (byte)colourType, [.. chunks]);
        if (random.Next(8) == 0)
        {
            file = Damage(random, file);
            exact = false;
        }
        if (colourType == 3 || chunks.Any(chunk => chunk.Type == "eXIf")) exact = false;        // expanded through the palette, or turned
        _ = paletteEntries;
        return (file, exact ? pixels : null, width, height, bpp);
    }

    [Fact]
    public void Png_decoder_survives_generated_files_and_reads_the_well_formed_ones_exactly()
    {
        Run("png", 2500, (random, number) =>
        {
            var (file, pixels, width, height, bands) = MakePng(random);
            using var picture = Contained(() => FastPngDecoder.TryDecode(file, Request));
            if (picture == null)
            {
#if NET6_0_OR_GREATER
                Assert.True(pixels == null, $"case {number}: a well-formed {width} x {height} x {bands} PNG was not decoded");
#endif
                return;
            }
            Assert.True(picture.Width > 0 && picture.Height > 0 && picture.ByteLength == picture.Width * picture.Height * picture.Bands);
            _ = picture.AsSpan().IndexOf((byte)1);                                               // every byte can be read
            if (pixels != null)
            {
                Assert.Equal((width, height, bands), (picture.Width, picture.Height, picture.Bands));
                Assert.True(picture.AsSpan().SequenceEqual(pixels), $"case {number}: the {width} x {height} x {bands} pixels differ from those written");
            }
        });
    }

    [Fact]
    public void Tiff_decoder_survives_generated_files_and_reads_the_well_formed_ones_exactly()
    {
        ushort[] tags = [256, 257, 258, 259, 262, 273, 277, 278, 279, 284, 317, 338, 339];
        Run("tiff", 2000, (random, number) =>
        {
            var bands = 1 + random.Next(4);
            var width = random.Next(4) == 0 ? 1 + random.Next(300) : 1 + random.Next(70);
            var height = 1 + random.Next(random.Next(4) == 0 ? 80 : 14);
            ushort[] compressions = [1, 5, 5, 8, 32946];
            var compression = compressions[random.Next(compressions.Length)];
            var predictor = (ushort)(random.Next(3) == 0 ? 2 : 1);
            var rowsPerStrip = random.Next(3) == 0 ? height : 1 + random.Next(height);
            var pixels = Content(random, width * height * bands);
            var stored = predictor == 2 ? CraftedImages.Predict(pixels, width, height, bands) : pixels;
            var exact = true;

            var strips = new List<byte[]>();
            for (var y = 0; y < height; y += rowsPerStrip)
            {
                var rows = Math.Min(rowsPerStrip, height - y);
                var raw = stored.AsSpan(y * width * bands, rows * width * bands).ToArray();
                if (random.Next(12) == 0)
                {
                    exact = false;
                    raw = random.Next(2) == 0 ? raw.AsSpan(0, random.Next(raw.Length)).ToArray() : [.. raw, .. Content(random, 1 + random.Next(100))];
                }
                var strip = compression switch
                {
                    1 => raw,
                    5 => CraftedImages.Lzw(raw, clearWhenFull: random.Next(4) != 0),
                    _ => CraftedImages.Zlib(raw),
                };
                if (random.Next(15) == 0)
                {
                    exact = false;
                    strip = random.Next(2) == 0 ? Damage(random, strip) : Content(random, random.Next(1, 300));
                }
                strips.Add(strip);
            }

            byte[]? resources = random.Next(8) == 0 ? Content(random, random.Next(0, 200)) : null;
            byte[]? profile = random.Next(8) == 0 ? Content(random, random.Next(0, 400)) : null;
            var file = CraftedImages.Tiff((uint)width, (uint)height, bands, compression, predictor, (uint)rowsPerStrip, strips, resources, profile);
            if (random.Next(5) == 0)
            {
                exact = false;
                var tag = tags[random.Next(tags.Length)];
                try
                {
                    file = random.Next(3) switch
                    {
                        0 => CraftedImages.PatchTiff(file, tag, value: Pick(random, width)),
                        1 => CraftedImages.PatchTiff(file, tag, count: Pick(random, strips.Count)),
                        _ => CraftedImages.PatchTiff(file, tag, type: (ushort)random.Next(0, 14)),
                    };
                }
                catch (InvalidOperationException) { }                                        // the file has no such tag
            }
            if (random.Next(10) == 0)
            {
                exact = false;
                file = Damage(random, file);
            }

            using var picture = Contained(() => FastTiffDecoder.TryDecode(file, Request, parallel: random.Next(2) == 0));
            if (picture == null)
            {
                Assert.True(!exact, $"case {number}: a well-formed {width} x {height} x {bands} TIFF (compression {compression}, predictor {predictor}, {strips.Count} strip(s)) was not decoded");
                return;
            }
            Assert.True(picture.Width > 0 && picture.Height > 0 && picture.ByteLength == picture.Width * picture.Height * picture.Bands);
            _ = picture.AsSpan().IndexOf((byte)1);
            if (exact)
            {
                Assert.Equal((width, height, bands), (picture.Width, picture.Height, picture.Bands));
                Assert.True(picture.AsSpan().SequenceEqual(pixels), $"case {number}: the {width} x {height} x {bands} pixels (compression {compression}, predictor {predictor}) differ from those written");
            }
        });
    }

    [Fact]
    public void Clipping_path_reader_survives_generated_resources()
    {
        Run("clipping path", 600, (random, _) =>
        {
            using var resources = new MemoryStream();
            for (var blocks = random.Next(0, 4); blocks > 0; blocks--)
            {
                using var data = new MemoryStream();
                for (var records = random.Next(0, 40); records > 0; records--)
                {
                    var record = random.Next(6) == 0
                        ? Content(random, random.Next(0, 27))
                        : CraftedImages.PathRecord(
                            (ushort)(random.Next(8) == 0 ? random.Next(65536) : random.Next(9)),
                            random.Next(6) == 0 ? (random.NextDouble() - 0.5) * 300 : random.NextDouble() * 1.4 - 0.2,
                            random.Next(6) == 0 ? (random.NextDouble() - 0.5) * 300 : random.NextDouble() * 1.4 - 0.2);
                    data.Write(record, 0, record.Length);
                }
                ushort id = random.Next(5) switch { 0 => 2999, 1 => (ushort)random.Next(65536), _ => (ushort)(2000 + random.Next(3)) };
                var block = CraftedImages.Resource(id, random.Next(3) == 0 ? "path" : "", data.ToArray(), random.Next(8) == 0 ? Pick(random, (int)data.Length) : null);
                resources.Write(block, 0, block.Length);
            }
            var all = random.Next(6) == 0 ? Damage(random, resources.ToArray()) : resources.ToArray();
            var file = CraftedImages.Tiff(8, 8, 1, 1, 1, 8, [new byte[64]], all);
            int width = 1 + random.Next(90), height = 1 + random.Next(90);
            using var mask = Contained(() => ClippingPath.RenderClipMask(file, width, height, random.Next(3) == 0 ? 1 + random.Next(40) : 0));
            if (mask != null) Assert.Equal((width, height), (mask.Width, mask.Height));
        });
    }

    [Fact]
    public void Resizer_reads_and_writes_inside_its_buffers_for_generated_sizes_and_keeps_a_flat_colour_flat()
    {
        Run("resizer", 500, (random, number) =>
        {
            var bands = 1 + random.Next(4);
            int width, height;
            switch (random.Next(8))
            {
                case 0: (width, height) = (1 + random.Next(4), 1 + random.Next(3000)); break;
                case 1: (width, height) = (1 + random.Next(3000), 1 + random.Next(4)); break;
                case 2: (width, height) = (1 + random.Next(1500), 1 + random.Next(1500)); break;
                default: (width, height) = (1 + random.Next(200), 1 + random.Next(200)); break;
            }
            int targetWidth = 1 + random.Next(random.Next(5) == 0 ? 900 : 120), targetHeight = 1 + random.Next(random.Next(5) == 0 ? 900 : 120);
            var parallel = random.Next(2) == 0;
            var flat = random.Next(2) == 0;

            using var source = PixelBuffer.Allocate(width, height, bands);
            var colour = new byte[bands];
            random.NextBytes(colour);
            if (bands is 2 or 4) colour[bands - 1] = (byte)(random.Next(3) == 0 ? 255 : 96 + random.Next(160));
            var span = source.AsSpan();
            if (flat)
                for (var i = 0; i < span.Length; i++) span[i] = colour[i % bands];
            else
                Content(random, span.Length).CopyTo(span);

            var how = random.Next(4);
            using var resized = how switch
            {
                0 => SimdResizer.Resize(source, targetWidth, targetHeight, parallel),
                1 => SimdResizer.Cover(source, targetWidth, targetHeight, SimdResizer.CropMode.Centre, parallel),
                2 => SimdResizer.Cover(source, targetWidth, targetHeight, SimdResizer.CropMode.Low, parallel),
                _ => SimdResizer.FitDown(source, targetWidth, parallel),
            };
            if (how != 3) Assert.Equal((targetWidth, targetHeight, bands), (resized.Width, resized.Height, resized.Bands));
            var result = resized.AsSpan();
            if (!flat)
            {
                _ = result.IndexOf((byte)1);
                return;
            }
            int alpha = bands is 2 or 4 ? colour[bands - 1] : 255;
            var tolerance = bands is 2 or 4 ? (int)Math.Ceiling(1.5 * 255 / alpha) + 1 : 1;
            for (var i = 0; i < result.Length; i++)
            {
                var band = i % bands;
                var allowed = (bands is 2 or 4) && band == bands - 1 ? 1 : tolerance;
                if (Math.Abs(result[i] - colour[band]) > allowed)
                    Assert.Fail($"case {number}: {width} x {height} x {bands} of [{string.Join(", ", colour)}] to {resized.Width} x {resized.Height} (mode {how}, parallel {parallel}): band {band} of pixel {i / bands} is {result[i]}");
            }
        });
    }

#if NET8_0_OR_GREATER
    [Fact]
    public void Png_encoder_reads_inside_the_picture_and_its_output_decodes_to_the_same_pixels()
    {
        Run("png encoder", 200, (random, number) =>
        {
            var bands = 1 + random.Next(4);
            var (width, height) = random.Next(6) == 0 ? (300 + random.Next(600), 200 + random.Next(500)) : (1 + random.Next(120), 1 + random.Next(120));
            using var picture = PixelBuffer.Allocate(width, height, bands);
            Content(random, picture.ByteLength).CopyTo(picture.AsSpan());
            var level = random.Next(0, 10);
            var filter = random.Next(2) == 0 ? PngFilter.Up : PngFilter.None;
            var parallel = random.Next(2) == 0;

            var png = ParallelPngEncoder.Encode(picture, level, filter, parallel);
            using var back = FastPngDecoder.TryDecode(png, Request);
            Assert.True(back != null, $"case {number}: the PNG of a {width} x {height} x {bands} picture (level {level}, {filter}, parallel {parallel}) was not decoded");
            Assert.Equal((width, height, bands), (back.Width, back.Height, back.Bands));
            Assert.True(back.AsSpan().SequenceEqual(picture.AsSpan()), $"case {number}: {width} x {height} x {bands} (level {level}, {filter}, parallel {parallel}) came back with other pixels");
        });
    }
#endif
}
