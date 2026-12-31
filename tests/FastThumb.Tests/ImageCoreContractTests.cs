using System.Buffers.Binary;
using FastThumb.Images;
using FastThumb.Tests.Fixtures;

namespace FastThumb.Tests;

/// <summary>
/// What the image core promises a caller who feeds it untrusted files, whatever the file: only the documented exceptions
/// (<see cref="ThumbnailException"/>, <see cref="TimeoutException"/>, <see cref="OperationCanceledException"/>), a time limit
/// that is kept, state that does not leak from one call into the next, and unmanaged results that cannot be read once freed.
/// The clipping path reader (<see cref="ClippingPath"/>) is public and takes the file as it is, so it gets the same files.
/// </summary>
[Collection(Timed.Name)]
public class ImageCoreContractTests
{
    private static readonly ThumbnailOptions Options = ThumbnailOptions.Default with
    {
        Outputs = ThumbnailOutputs.Images,
        Sizes = [48],
        IncludeFullSize = false,
    };
    private static readonly ThumbnailGenerator Generator = new(Options);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private static byte[] Noise(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Describe(Exception e) => $"{e.GetType().FullName}: {e.Message}";

    private static bool IsDocumented(Exception e) => e is ThumbnailException or TimeoutException or OperationCanceledException;

    // ---- only the documented exceptions ----------------------------------------------------------

    [Theory]
    [InlineData(1, 23_000_000)]
    [InlineData(23_000_000, 1)]
    public void A_picture_of_extreme_proportions_fails_with_a_documented_exception_whatever_the_sizes(int width, int height)
    {
        // a line of pixels 23 million long is within MaxPixels; reducing it needs a weight table the resizer refuses,
        // and it refuses from inside a parallel loop when two sizes are made side by side
        var png = CraftedImages.Png((uint)width, (uint)height, 0, ("IDAT", CraftedImages.Zlib(new byte[(width + 1) * height])));
        int[][] sizeSets = [[300], [300, 400], [2500, 1000, 500, 300, 100]];
        // every pair of fit, parallel and owned, not every combination: each run decodes 23 megapixels
        foreach (var sizes in sizeSets)
            foreach (var fit in new[] { ThumbnailFit.Contain, ThumbnailFit.Cover })
                foreach (var parallel in new[] { true, false })
                {
                    var generator = new ThumbnailGenerator(Options with { Sizes = sizes, Fit = fit, EncodeInParallel = parallel });
                    var owned = parallel == (fit == ThumbnailFit.Cover);
                    var error = TestUtil.Within(Limit, () =>
                    {
                        if (owned) generator.GenerateOwned(png, "line.png").Dispose();
                        else generator.Generate(png, "line.png");
                    });
                    if (error != null && !IsDocumented(error))
                        Assert.Fail($"{width} x {height}, sizes {string.Join(",", sizes)}, {fit}, parallel {parallel}, owned {owned}: {Describe(error)}");
                }
    }

    [Fact]
    public void A_time_limit_that_runs_out_anywhere_in_the_image_pipeline_is_a_TimeoutException()
    {
        // a few milliseconds end the call in the decoder, the resizer or an encoder, serial or inside a parallel loop:
        // wherever it is, the caller sees the documented exception and not what the loop wrapped it in
        var pixels = Noise(1600 * 1200 * 3, 1);
        for (var i = 0; i < pixels.Length; i++) if ((i / 4800) % 3 != 0) pixels[i] = (byte)(i / 9);
        var files = new (string Name, byte[] File)[]
        {
            ("big.png", CraftedImages.Png(1600, 1200, 2, ("IDAT", CraftedImages.PngData(pixels, 1600, 1200, 3, y => y % 5)))),
            ("big.tif", StripTiff(pixels, 1600, 1200, 3, 5, 16)),
        };
        var failures = new List<string>();
        foreach (var (name, file) in files)
            foreach (var milliseconds in new[] { 1, 3, 8, 20, 50, 100 })
                foreach (var parallel in new[] { true, false })
                {
                    var limits = new ResourceLimits { Timeout = TimeSpan.FromMilliseconds(milliseconds) };
                    var generator = new ThumbnailGenerator(ThumbnailOptions.Default with { Outputs = ThumbnailOutputs.Images, Sizes = [1000, 700, 300, 250], EncodeInParallel = parallel, Limits = limits });
                    var convert = new ImageConvertOptions { Trim = new TrimOptions { Margin = 9 }, MaxWidth = 900, PadToSquare = true, EncodeInParallel = parallel, Limits = limits };
                    var calls = new (string Name, Action Call)[]
                    {
                        ("Generate", () => generator.Generate(file, name)),
                        ("GenerateOwned", () => generator.GenerateOwned(file, name).Dispose()),
                        ("ClipOnBackground", () => ClippingPath.ClipOnBackground(file, name, encodeInParallel: parallel, limits: limits)),
                        ("ClipOnBackgroundToStream", () => ClippingPath.ClipOnBackgroundToStream(file, new MemoryStream(), name, encodeInParallel: parallel, limits: limits)),
                        ("Convert", () => ImageConverter.Convert(file, name, convert)),
                    };
                    foreach (var (callName, call) in calls)
                    {
                        var error = TestUtil.Within(Limit, call);
                        if (error is not (null or TimeoutException))
                            failures.Add($"{callName}({name}), {milliseconds} ms, parallel {parallel}: {Describe(error)}");
                    }
                }
        if (failures.Count > 0) Assert.Fail($"{failures.Count} call(s) ended in something else than a TimeoutException:\n" + string.Join("\n", failures.Take(20)));

        // and with the limit out of the way the same files are pictures
        foreach (var (name, file) in files) Assert.Single(Generator.Generate(file, name).Images);
    }

    [Fact]
    public void A_failed_call_leaves_no_cancellation_behind_on_the_thread()
    {
        // the time limit and the caller's token are kept per thread while a call runs; a call that fails must put back
        // what was there, or the next call on a pooled thread is cancelled by a token that is not its own
        var before = Guard.Cancellation;
        var good = CraftedImages.Png(16, 16, 2, ("IDAT", CraftedImages.PngData(Noise(768, 1), 16, 16, 3, _ => 0)));
        var bad = good.AsSpan(0, good.Length / 2).ToArray();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var tight = new ResourceLimits { MaxPixels = 10 };
        var actions = new Action[]
        {
            () => Generator.Generate(bad, "bad.png"),
            () => Generator.GenerateOwned(bad, "bad.png"),
            () => Generator.Inspect(bad.AsSpan(0, 20).ToArray(), "bad.png"),
            () => Generator.Generate(good, "good.png", cancelled.Token),
            () => ClippingPath.ClipOnBackground(bad, "bad.png"),
            () => ClippingPath.ClipOnBackgroundOwned(bad, "bad.png"),
            () => ClippingPath.ClipOnBackgroundToStream(bad, new MemoryStream(), "bad.png"),
            () => ClippingPath.ClipOnBackground(good, "good.png", limits: tight),
            () => ClippingPath.ClipOnBackgroundOwned(good, "good.png", limits: tight),
            () => ClippingPath.ClipOnBackgroundToStream(good, new MemoryStream(), "good.png", limits: tight),
            () => ClippingPath.ClipOnBackground(good, "good.png", cancellationToken: cancelled.Token),
            () => ClippingPath.ClipOnBackground(good, "good.png", pngCompressionLevel: 99),
            () => ClippingPath.ClipOnBackgroundToStream(good, new ThrowingStream(0), "good.png"),
            () => ClippingPath.ClipOnBackgroundToStream(good, new ThrowingStream(20), "good.png"),
            () => ImageConverter.Convert(bad, "bad.png"),
            () => ImageConverter.Convert(good, "good.png", new ImageConvertOptions { Limits = tight }),
            () => ImageConverter.Convert(good, "good.png", cancellationToken: cancelled.Token),
        };
        for (var i = 0; i < actions.Length; i++)
        {
            Assert.ThrowsAny<Exception>(actions[i]);
            Assert.True(Guard.Cancellation == before, $"call {i} left its cancellation token on the thread");
        }
        Assert.Single(Generator.Generate(good, "good.png").Images);
        Assert.Equal(16, ClippingPath.ClipOnBackground(good, "good.png").Width);
        Assert.True(Guard.Cancellation == before, "a call that succeeded left its cancellation token on the thread");
    }

    /// <summary>A destination that fails after some bytes, as a closed connection does.</summary>
    private sealed class ThrowingStream(int failAfter) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > failAfter) throw new IOException("The connection was closed.");
            base.Write(buffer, offset, count);
        }

#if NET6_0_OR_GREATER
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Length + buffer.Length > failAfter) throw new IOException("The connection was closed.");
            base.Write(buffer);
        }
#endif
    }

    [Fact]
    public void A_destination_stream_that_fails_gives_its_own_exception_and_nothing_else_breaks()
    {
        var pixels = Noise(300 * 200 * 3, 2);
        var png = CraftedImages.Png(300, 200, 2, ("IDAT", CraftedImages.PngData(pixels, 300, 200, 3, _ => 0)));
        foreach (var failAfter in new[] { 0, 8, 33, 1000, 50_000 })
            foreach (var parallel in new[] { true, false })
            {
                var error = TestUtil.Within(Limit, () => ClippingPath.ClipOnBackgroundToStream(png, new ThrowingStream(failAfter), ".png", encodeInParallel: parallel));
                Assert.NotNull(error);
                if (error is not IOException) Assert.Fail($"failing after {failAfter} bytes, parallel {parallel}: {Describe(error)}");
            }
        using var destination = new MemoryStream();
        var info = ClippingPath.ClipOnBackgroundToStream(png, destination, ".png");
        Assert.Equal(destination.Length, info.BytesWritten);
    }

    // ---- unmanaged results -----------------------------------------------------------------------

    [Fact]
    public void Owned_results_cannot_be_read_after_they_are_disposed()
    {
        var png = CraftedImages.Png(64, 64, 2, ("IDAT", CraftedImages.PngData(Noise(64 * 64 * 3, 3), 64, 64, 3, _ => 0)));

        var result = Generator.GenerateOwned(png, "a.png");
        var image = Assert.Single(result.Images);
        var kept = image.Data;
        Assert.True(kept.Length > 8);
        Assert.Equal(0x89, kept.Span[0]);
        result.Dispose();
        result.Dispose();
        Assert.Throws<ObjectDisposedException>(() => image.Data);

        var clipped = ClippingPath.ClipOnBackgroundOwned(png, ".png");
        var keptClipped = clipped.Data;
        Assert.Equal(0x89, keptClipped.Span[0]);
        clipped.Dispose();
        clipped.Dispose();
        Assert.Throws<ObjectDisposedException>(() => clipped.Data);

#if NET8_0_OR_GREATER
        // the memory is unmanaged from .NET 8 on: a slice taken before the dispose points at freed memory, and reading
        // it must be an exception, not whatever the allocator has put there since
        Assert.Throws<ObjectDisposedException>(() => kept.Span.Length);
        Assert.Throws<ObjectDisposedException>(() => kept.ToArray());
        Assert.Throws<ObjectDisposedException>(() => kept.Slice(4, 4).Span[0]);
        Assert.Throws<ObjectDisposedException>(() => kept.Pin().Dispose());
        Assert.Throws<ObjectDisposedException>(() => new MemoryStream().Write(kept.Span));
        Assert.Throws<ObjectDisposedException>(() => keptClipped.Span.Length);
        Assert.Throws<ObjectDisposedException>(() => keptClipped.ToArray());
#endif
    }

    // ---- clipping paths --------------------------------------------------------------------------

    private static byte[] StripTiff(byte[] pixels, int width, int height, int bands, ushort compression, int rowsPerStrip, byte[]? photoshop = null, byte[]? icc = null)
    {
        var strips = new List<byte[]>();
        for (var y = 0; y < height; y += rowsPerStrip)
        {
            var strip = pixels.AsSpan(y * width * bands, Math.Min(rowsPerStrip, height - y) * width * bands).ToArray();
            strips.Add(compression switch { 5 => CraftedImages.Lzw(strip), 8 => CraftedImages.Zlib(strip), _ => strip });
        }
        return CraftedImages.Tiff((uint)width, (uint)height, bands, compression, 1, (uint)rowsPerStrip, strips, photoshop, icc);
    }

    private static readonly (double X, double Y)[] Square = [(0.25, 0.25), (0.75, 0.25), (0.75, 0.75), (0.25, 0.75)];

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static List<(string Name, byte[] Resources)> HostileResources()
    {
        var square = CraftedImages.PathData(Square);
        var valid = CraftedImages.Resource(2000, "Path 1", square);
        var cases = new List<(string, byte[])>
        {
            ("valid", valid),
            ("valid-named", Concat(valid, CraftedImages.Resource(2999, "", [6, .. "Path 1"u8]))),
            ("empty", []),
            ("signature-only", "8BIM"u8.ToArray()),
            ("signature-and-id", [.. "8BIM"u8, 0x07, 0xD0]),
            ("eleven-bytes", valid.AsSpan(0, 11).ToArray()),
            ("twelve-zero-bytes", new byte[12]),
            ("name-255-no-bytes", [.. "8BIM"u8, 0x07, 0xD0, 255, 0, 0, 0, 0, 0]),
            ("name-255", CraftedImages.Resource(2000, new string('n', 255), square)),
            ("name-254", CraftedImages.Resource(2000, new string('n', 254), square)),
            ("clip-name-empty-resource", Concat(valid, CraftedImages.Resource(2999, "", []))),
            ("clip-name-longer-than-data", Concat(valid, CraftedImages.Resource(2999, "", [255, 1, 2]))),
            ("clip-name-unknown", Concat(valid, CraftedImages.Resource(2999, "", [3, .. "abc"u8]))),
            ("clip-name-first", Concat(CraftedImages.Resource(2999, "", [6, .. "Path 1"u8]), valid)),
            ("clip-name-only", CraftedImages.Resource(2999, "", [6, .. "Path 1"u8])),
            ("five-thousand-resources-then-a-path", Concat([.. Enumerable.Repeat(CraftedImages.Resource(1000, "", []), 5000), valid])),
            ("thousand-paths", Concat([.. Enumerable.Range(0, 998).Select(i => CraftedImages.Resource((ushort)(2000 + i), "p", square))])),
            ("only-length-records", CraftedImages.Resource(2000, "", new byte[26 * 10_000])),
            ("knots-before-any-length-record", CraftedImages.Resource(2000, "", Concat([.. Enumerable.Range(0, 50).Select(i => CraftedImages.PathRecord(1, i / 50.0, 0.5))]))),
            ("one-knot-closed", CraftedImages.Resource(2000, "", CraftedImages.PathData([(0.5, 0.5)]))),
            ("two-equal-knots", CraftedImages.Resource(2000, "", CraftedImages.PathData([(0.5, 0.5), (0.5, 0.5)]))),
            ("all-knots-at-the-extremes", CraftedImages.Resource(2000, "", CraftedImages.PathData([.. Enumerable.Range(0, 4000).Select(i => (i % 2 == 0 ? -128.0 : 127.99, i % 3 == 0 ? 127.99 : -128.0))]))),
            ("sixty-five-thousand-knots", CraftedImages.Resource(2000, "", CraftedImages.PathData([.. Enumerable.Range(0, 65_535).Select(i => (i % 2 == 0 ? 0.0 : 1.0, i / 65_535.0))]))),
            ("more-records-than-the-cap", CraftedImages.Resource(2000, "", CraftedImages.PathData([.. Enumerable.Range(0, 70_000).Select(i => (i % 2 == 0 ? 0.1 : 0.9, i % 7 / 7.0))]))),
        };
        foreach (var declared in new uint[] { 0, 1, 25, 27, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFE, 0xFFFFFFFF })
            cases.Add(($"declares-{declared:x}-bytes", CraftedImages.Resource(2000, "", square, declared)));
        foreach (var length in new[] { 0, 1, 25, 26, 27, 51, 52, 53, 78 })
            cases.Add(($"path-of-{length}-bytes", CraftedImages.Resource(2000, "", square.AsSpan(0, Math.Min(length, square.Length)).ToArray())));
        foreach (var selector in new ushort[] { 3, 6, 7, 8, 9, 0x100, 0x8000, 0xFFFF })
        {
            var data = (byte[])square.Clone();
            for (var record = 0; record < data.Length / 26; record += selector == 3 ? 5 : 2) BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(record * 26), selector);
            cases.Add(($"selector-{selector:x}", CraftedImages.Resource(2000, "", data)));
        }
        var random = new Random(21);
        for (var i = 0; i < 150; i++)
        {
            var mutated = Concat(valid, CraftedImages.Resource(2999, "", [6, .. "Path 1"u8]));
            for (var change = 0; change <= i % 4; change++) mutated[random.Next(mutated.Length)] = (byte)random.Next(256);
            cases.Add(($"mutation-{i}", i % 5 == 0 ? mutated.AsSpan(0, random.Next(mutated.Length)).ToArray() : mutated));
        }
        for (var i = 0; i < 60; i++)
            cases.Add(($"noise-{i}", [.. "8BIM"u8, 0x07, (byte)(0xD0 + i % 3), .. Noise(4 + random.Next(300), 100 + i)]));
        return cases;
    }

    [Fact]
    public void Hostile_photoshop_resources_in_tiff_jpeg_and_psd_end_in_a_documented_exception_or_a_picture()
    {
        const int width = 48, height = 32;
        var pixels = Noise(width * height * 3, 4);
        var jpeg = ImageFiles.BareJpeg(width, height);
        var psd = RasterFiles.Psd(width, height);
        var failures = new List<string>();
        var clippedByValid = 0;
        var error = TestUtil.Within(TimeSpan.FromSeconds(120), () =>
        {
            foreach (var (name, resources) in HostileResources())
            {
                var files = new List<(string, byte[])>
                {
                    ("tif", StripTiff(pixels, width, height, 3, 1, height, resources.Length > 0 ? resources : null)),
                    ("jpg", CraftedImages.JpegWithResources(jpeg, resources)),
                    ("psd", CraftedImages.PsdWithResources(psd, resources)),
                };
                foreach (var (extension, file) in files)
                {
                    try
                    {
                        var clipped = ClippingPath.ClipOnBackground(file, "x." + extension, square: false, encodeInParallel: false);
                        if ((clipped.Width, clipped.Height) != (width, height)) failures.Add($"{name}.{extension}: {clipped.Width} x {clipped.Height}");
                        if (name == "valid" && clipped.Clipped) clippedByValid++;
                        Generator.Generate(file, "x." + extension);
                    }
                    catch (ThumbnailException) { }
                    catch (Exception e) { failures.Add($"{name}.{extension}: {Describe(e)}"); }
                }
            }
        });
        Assert.Null(error);
        if (failures.Count > 0) Assert.Fail($"{failures.Count} file(s) escaped the documented exceptions:\n" + string.Join("\n", failures.Take(25)));
        Assert.Equal(3, clippedByValid);   // the three containers are really read: the control path clips in each
    }

    [Fact]
    public void Hostile_jpeg_segments_and_psd_section_lengths_end_in_a_documented_exception_or_a_picture()
    {
        var jpeg = ImageFiles.BareJpeg(48, 32);
        var psd = RasterFiles.Psd(48, 32);
        var resources = CraftedImages.Resource(2000, "Path 1", CraftedImages.PathData(Square));
        byte[] signature = [.. "Photoshop 3.0\0"u8];
        var cases = new List<(string, byte[])>();
        byte[] Segment(int declared, params byte[][] content) => [0xFF, 0xED, (byte)(declared >> 8), (byte)declared, .. Concat(content)];
        byte[] WithSegments(params byte[][] segments) => [.. jpeg.AsSpan(0, 2), .. Concat(segments), .. jpeg.AsSpan(2)];

        foreach (var declared in new[] { 0, 1, 2, 3, 15, 16, 17, 0x7FFF, 0xFFFF })
            cases.Add(($"app13-declares-{declared}.jpg", WithSegments(Segment(declared, signature, resources))));
        cases.Add(("app13-no-signature.jpg", WithSegments(Segment(2 + resources.Length, resources))));
        cases.Add(("app13-signature-only.jpg", WithSegments(Segment(2 + signature.Length, signature))));
        cases.Add(("app13-split-inside-a-resource.jpg", WithSegments(
            Segment(2 + signature.Length + 20, signature, resources.AsSpan(0, 20).ToArray()),
            Segment(2 + signature.Length + resources.Length - 20, signature, resources.AsSpan(20).ToArray()))));
        cases.Add(("app13-two-thousand-segments.jpg", WithSegments([.. Enumerable.Repeat(Segment(2 + signature.Length + resources.Length, signature, resources), 2000)])));
        cases.Add(("app13-fill-bytes.jpg", [.. jpeg.AsSpan(0, 2), .. Enumerable.Repeat((byte)0xFF, 5000), .. Segment(2 + signature.Length + resources.Length, signature, resources).AsSpan(1), .. jpeg.AsSpan(2)]));
        cases.Add(("app13-at-the-end.jpg", [.. jpeg.AsSpan(0, 2), 0xFF, 0xED, 0xFF]));
        cases.Add(("app13-then-nothing.jpg", [.. jpeg.AsSpan(0, 2), .. Segment(2 + signature.Length + resources.Length, signature, resources)]));
        cases.Add(("only-markers.jpg", [0xFF, 0xD8, .. Enumerable.Repeat((byte)0xFF, 70_000)]));
        cases.Add(("restart-markers.jpg", [0xFF, 0xD8, .. Enumerable.Range(0, 30_000).SelectMany(i => new byte[] { 0xFF, (byte)(0xD0 + i % 8) })]));

        var withPath = CraftedImages.PsdWithResources(psd, resources);
        var colourLength = (int)BinaryPrimitives.ReadUInt32BigEndian(withPath.AsSpan(26));
        foreach (var value in new uint[] { 0, 1, 4, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFB, 0xFFFFFFFC, 0xFFFFFFFF, (uint)withPath.Length, (uint)withPath.Length - 30, (uint)withPath.Length - 34 })
        {
            var copy = (byte[])withPath.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(26), value);
            cases.Add(($"colour-data-of-{value:x}-bytes.psd", copy));
            copy = (byte[])withPath.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(30 + colourLength), value);
            cases.Add(($"resources-of-{value:x}-bytes.psd", copy));
        }
        for (var length = 0; length < Math.Min(withPath.Length, 30 + colourLength + 4 + resources.Length + 8); length++)
            cases.Add(($"first-{length}-bytes.psd", withPath.AsSpan(0, length).ToArray()));

        var failures = new List<string>();
        var error = TestUtil.Within(TimeSpan.FromSeconds(120), () =>
        {
            foreach (var (name, file) in cases)
            {
                try { ClippingPath.ClipOnBackground(file, name, encodeInParallel: false); }
                catch (ThumbnailException) { }
                catch (Exception e) { failures.Add($"{name}: {Describe(e)}"); }
            }
        });
        Assert.Null(error);
        if (failures.Count > 0) Assert.Fail($"{failures.Count} file(s) escaped the documented exceptions:\n" + string.Join("\n", failures.Take(25)));
    }

    /// <summary>Knots that go from the top of the picture to the bottom and back: every row of the mask crosses every edge.</summary>
    private static byte[] DenseClippingPath(int knots, int side)
    {
        var path = CraftedImages.Resource(2000, "", CraftedImages.PathData([.. Enumerable.Range(0, knots).Select(i => (i / (double)knots, i % 2 == 0 ? 0.0 : 1.0))]));
        return CraftedImages.Tiff((uint)side, (uint)side, 1, 5, 1, (uint)side, [CraftedImages.Lzw(new byte[side * side])], path);
    }

    [Fact]
    public void A_clipping_path_that_would_take_minutes_to_draw_is_refused_at_once()
    {
        // under 2 MB of file; drawn in one call, its mask took Skia 7 s at 1000 px a side, 50 s at 2000 px and six minutes
        // at 4000 px, whatever the time limit said, because one call into Skia cannot be stopped
        foreach (var side in new[] { 1200, 4000 })
        {
            var tiff = DenseClippingPath(65_535, side);
            Assert.True(tiff.Length < 2_000_000);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            TestUtil.Throws<ResourceLimitExceededException>(TimeSpan.FromSeconds(10), () => ClippingPath.ClipOnBackgroundOwned(tiff, ".tif").Dispose());
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"{side} px: refused after {clock.Elapsed.TotalSeconds:0.0} s");
        }
    }

    [Fact]
    public void A_heavy_clipping_path_below_that_limit_is_ended_by_the_time_limit()
    {
        // a third of the knots: some three seconds of drawing, done in bands of rows with the time limit checked between them
        var tiff = DenseClippingPath(20_000, 1200);
        var limits = new ResourceLimits { Timeout = TimeSpan.FromMilliseconds(500) };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TestUtil.Throws<TimeoutException>(TimeSpan.FromSeconds(10), () => ClippingPath.ClipOnBackgroundOwned(tiff, ".tif", limits: limits).Dispose());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5), $"ended after {clock.Elapsed.TotalSeconds:0.0} s with a limit of 0.5 s");

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        clock.Restart();
        TestUtil.Throws<OperationCanceledException>(TimeSpan.FromSeconds(10), () => ClippingPath.ClipOnBackground(tiff, ".tif", cancellationToken: cancel.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5), $"cancelled after {clock.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void A_mask_drawn_in_bands_is_the_mask_drawn_in_one_call_to_within_a_fraction_of_a_pixel()
    {
        // Bands are how a heavy path is made stoppable. Skia approximates a curve anew once it is cut at a band, so an edge
        // may move by a fraction of a pixel; what must not happen is a band that is missing, shifted by a row or filled
        // the wrong way round. So: straight edges are identical, flat areas are identical, and no edge pixel changes by
        // more than half its range.
        // A dense path is measured against the true coverage of its outline instead. Its edges are less than two pixels
        // apart and hundreds of rows tall, and there Skia's drawing in one call is the less exact of the two: it follows a
        // tall curve in fixed-point steps from the top of the curve, while a band starts each piece afresh (SkiaSharp
        // 4.159: 23 grey levels from the truth on average in one call, 1 to 2 in bands). So: bands are no further from the
        // truth than one call, and every row holds the coverage it should.
        const int width = 700, height = 500;
        (double X, double Y)[] Blob(int knots) =>
            [.. Enumerable.Range(0, knots).Select(i =>
            {
                var angle = i * 2 * Math.PI / knots;
                var radius = 0.33 + 0.12 * Math.Sin(angle * 9);
                return (0.5 + radius * Math.Cos(angle), 0.5 + radius * Math.Sin(angle));
            })];
        var paths = new (string Name, bool Exact, bool Dense, (double X, double Y)[] Points)[]
        {
            ("square", true, false, Square),
            ("blob of 40 knots", false, false, Blob(40)),
            ("blob of 3000 knots", false, false, Blob(3000)),
            ("zigzag", false, true, [.. Enumerable.Range(0, 400).Select(i => (i / 400.0, i % 2 == 0 ? 0.05 : 0.95))]),
            ("partly outside", false, false, [(-0.5, -0.5), (0.5, 1.7), (1.6, 0.3), (0.2, 0.4)]),
        };
        var failures = new List<string>();
        foreach (var (name, exact, dense, points) in paths)
        {
            var tiff = StripTiff(new byte[width * height], width, height, 1, 1, height, CraftedImages.Resource(2000, "", CraftedImages.PathData(points)));
            using var whole = ClippingPath.RenderClipMask(tiff, width, height);
            Assert.NotNull(whole);
            var one = whole.GetPixelSpan().ToArray();
            Assert.Contains((byte)255, one);
            Assert.Contains((byte)0, one);
            // flat: the pixel and its eight neighbours are all inside or all outside the path
            var flat = new bool[one.Length];
            for (var y = 1; y < height - 1; y++)
                for (var x = 1; x < width - 1; x++)
                {
                    var value = one[y * width + x];
                    if (value is not (0 or 255)) continue;
                    var same = true;
                    for (var dy = -1; dy <= 1 && same; dy++)
                        for (var dx = -1; dx <= 1; dx++)
                            if (one[(y + dy) * width + x + dx] != value) { same = false; break; }
                    flat[y * width + x] = same;
                }

            var truth = dense ? Coverage(points, width, height) : null;
            foreach (var rows in new[] { 1, 7, 64, 499, 500, 9000 })
            {
                using var banded = ClippingPath.RenderClipMask(tiff, width, height, rows);
                Assert.NotNull(banded);
                var many = banded.GetPixelSpan();
                if (truth != null && rows < height)
                {
                    double oneOff = 0, manyOff = 0, worstRow = 0;
                    for (var y = 0; y < height; y++)
                    {
                        double held = 0, due = 0;
                        for (var x = 0; x < width; x++)
                        {
                            var i = y * width + x;
                            oneOff += Math.Abs(one[i] - truth[i]);
                            manyOff += Math.Abs(many[i] - truth[i]);
                            held += many[i];
                            due += truth[i];
                        }
                        worstRow = Math.Max(worstRow, Math.Abs(held - due) / width);
                    }
                    oneOff /= one.Length;
                    manyOff /= one.Length;
                    if (manyOff > oneOff + DenseSlack || worstRow > DenseRowSlack)
                        failures.Add($"{name}, bands of {rows} row(s): {manyOff:0.00} grey levels from the true coverage on average, one call {oneOff:0.00}; the worst row holds {worstRow:0.00} levels a pixel more or less than it should");
                    continue;
                }
                int differing = 0, largest = 0, inFlat = 0;
                for (var i = 0; i < one.Length; i++)
                {
                    var difference = Math.Abs(one[i] - many[i]);
                    if (difference == 0) continue;
                    differing++;
                    largest = Math.Max(largest, difference);
                    if (flat[i]) inFlat++;
                }
                if (inFlat > 0 || largest > 128 || (exact && differing > 0) || (rows >= height && differing > 0))
                    failures.Add($"{name}, bands of {rows} row(s): {differing} px differ, by up to {largest}, {inFlat} of them away from any edge");
            }
        }
        if (failures.Count > 0) Assert.Fail(string.Join("\n", failures));
    }

    /// <summary>How much further from the true coverage, in grey levels on average, a dense mask drawn in bands may be than one drawn in one call.</summary>
    private const double DenseSlack = 1;

    /// <summary>How far the mean of one row of a dense mask may be from the coverage that row should hold, in grey levels (a missing or inverted row is out by tens).</summary>
    private const double DenseRowSlack = 12;

    /// <summary>
    /// The true coverage (0 to 255) of every pixel by the closed outline through <paramref name="points"/>, filled even-odd as
    /// a clipping path is: exact across a pixel, 32 samples down it.
    /// </summary>
    private static double[] Coverage((double X, double Y)[] points, int width, int height)
    {
        const int samples = 32;
        var xs = points.Select(point => (double)(float)(point.X * width)).ToArray();
        var ys = points.Select(point => (double)(float)(point.Y * height)).ToArray();
        var coverage = new double[width * height];
        var crossings = new List<double>();
        for (var line = 0; line < height * samples; line++)
        {
            var y = (line + 0.5) / samples;
            crossings.Clear();
            for (var i = 0; i < xs.Length; i++)
            {
                var j = (i + 1) % xs.Length;
                if ((ys[i] <= y) != (ys[j] <= y)) crossings.Add(xs[i] + (y - ys[i]) / (ys[j] - ys[i]) * (xs[j] - xs[i]));
            }
            crossings.Sort();
            var row = line / samples * width;
            for (var k = 0; k + 1 < crossings.Count; k += 2)
            {
                double from = Math.Max(0, crossings[k]), to = Math.Min(width, crossings[k + 1]);
                for (var x = (int)from; x < to; x++)
                    coverage[row + x] += Math.Max(0, Math.Min(to, x + 1) - Math.Max(from, x)) * 255 / samples;
            }
        }
        return coverage;
    }

    /// <summary>
    /// A profile with a well-formed header (an RGB monitor profile with one tag: libvips drops a profile that has none),
    /// <paramref name="length"/> bytes long and declaring <paramref name="declared"/> of them.
    /// </summary>
    private static byte[] Profile(int length, uint? declared = null, bool signature = true, string kind = "mntrRGB XYZ ")
    {
        var profile = new byte[length];
        for (var i = 164; i < length; i++) profile[i] = (byte)(i * 31 + i / 251);
        if (length < 164) return profile;
        BinaryPrimitives.WriteUInt32BigEndian(profile, declared ?? (uint)length);
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(8), 0x02100000);
        System.Text.Encoding.ASCII.GetBytes(kind).CopyTo(profile, 12);
        if (signature) System.Text.Encoding.ASCII.GetBytes("acsp").CopyTo(profile, 36);
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(68), 0x0000F6D6);
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(72), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(76), 0x0000D32D);
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(128), 1);
        System.Text.Encoding.ASCII.GetBytes("desc").CopyTo(profile, 132);
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(136), 144);
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(140), 20);
        return profile;
    }

    /// <summary>
    /// The profile of a picture is copied into every PNG made from it, so only a profile is kept, only up to
    /// <see cref="ResourceLimits.MaxIccProfileBytes"/>, and only one for the kind of pixel the picture has: the same answer
    /// whichever decoder reads the file.
    /// </summary>
    [Fact]
    public void An_icc_profile_is_kept_only_when_it_is_a_profile_within_the_limit()
    {
        const int standard = 4 << 20;
        var good = Profile(3000);
        var grey = Profile(3000, kind: "mntrGRAYXYZ ");
        var cases = new (string Name, byte[] Block, int Limit, byte[]? Kept, bool Grey)[]
        {
            ("small profile", Profile(200), standard, Profile(200), false),   // libvips itself drops one much shorter
            ("profile", good, standard, good, false),
            ("grey profile of a grey picture", grey, standard, grey, true),
            ("grey profile of a colour picture", grey, standard, null, false),
            ("colour profile of a grey picture", good, standard, null, true),
            ("print profile", Profile(3000, kind: "prtrCMYKLab "), standard, null, false),
            ("Lab profile", Profile(3000, kind: "abstLab Lab "), standard, null, false),
            ("profile followed by other bytes", [.. good, 1, 2, 3, 4, 5], standard, good, false),
            ("noise", Noise(3000, 5), standard, null, false),
            ("no signature", Profile(3000, signature: false), standard, null, false),
            ("declares more than there is", Profile(3000, declared: 3001), standard, null, false),
            ("declares 4 GiB", Profile(3000, declared: uint.MaxValue), standard, null, false),
            ("declares less than a header", Profile(3000, declared: 100), standard, null, false),
            ("shorter than a header", Profile(164).AsSpan(0, 100).ToArray(), standard, null, false),
            ("one byte over the limit", good, 2999, null, false),
            ("exactly the limit", good, 3000, good, false),
            ("limit of none", good, 0, null, false),
            ("as large as the default allows", Profile(standard), standard, Profile(standard), false),
            ("larger than the default allows", Profile(standard + 4), standard, null, false),
        };
        foreach (var (name, block, limit, kept, greyPicture) in cases)
        {
            var bands = greyPicture ? 1 : 3;
            var colourType = (byte)(greyPicture ? 0 : 2);
            var pixels = new byte[4 * 4 * bands];
            var files = new (string Decoder, string Extension, byte[] File)[]
            {
                ("fast png", ".png", CraftedImages.Png(4, 4, colourType, ("iCCP", CraftedImages.IccpChunk(block)), ("IDAT", CraftedImages.PngData(pixels, 4, 4, bands, _ => 0)))),
                ("fast tiff", ".tif", CraftedImages.Tiff(4, 4, bands, 1, 1, 4, [pixels], icc: block)),
                // an interlaced png is left to libvips
                ("libvips", ".png", CraftedImages.Png(1, 1, colourType, 8, 1, ("iCCP", CraftedImages.IccpChunk(block)), ("IDAT", CraftedImages.PngData(new byte[bands], 1, 1, bands, _ => 0)))),
            };
            Assert.Null(FastPngDecoder.TryDecode(files[2].File, DecodeRequest.Full(1000)));
            foreach (var (decoder, extension, file) in files)
            {
                var request = DecodeRequest.Full(1000) with { MaxIccBytes = limit };
                using var picture = Thumbnailer.DecodeToBuffer(file, extension, request, parallel: false, dropOpaqueAlpha: false);
                if (kept == null) Assert.True(picture.IccProfile == null, $"{name}, {decoder}: a profile of {picture.IccProfile?.Length} bytes was kept");
                else Assert.True(picture.IccProfile != null && picture.IccProfile.AsSpan().SequenceEqual(kept), $"{name}, {decoder}: kept {picture.IccProfile?.Length.ToString() ?? "no"} bytes, expected the {kept.Length} of the profile");
            }
        }
    }

    [Fact]
    public void A_cmyk_picture_does_not_carry_its_print_profile_into_its_rgb_thumbnails()
    {
        // a print profile is half a megabyte to a few megabytes, and says nothing about pixels that are RGB by now
        var profile = Profile(500_000, kind: "prtrCMYKLab ");
        using var black = NetVips.Image.Black(64, 64, bands: 4);
        using var cmyk = black.Copy(interpretation: NetVips.Enums.Interpretation.Cmyk).Cast(NetVips.Enums.BandFormat.Uchar);
        using var tagged = cmyk.Mutate(image => image.Set(NetVips.GValue.BlobType, "icc-profile-data", profile));
        var generator = new ThumbnailGenerator(ThumbnailOptions.Default with { Outputs = ThumbnailOutputs.Images, Sizes = [16] });
        foreach (var (name, file) in new[] { ("cmyk.jpg", tagged.JpegsaveBuffer()), ("cmyk.tif", tagged.TiffsaveBuffer()) })
        {
            using (var back = NetVips.Image.NewFromBuffer(file))
                Assert.True(back.Interpretation == NetVips.Enums.Interpretation.Cmyk && back.GetTypeOf("icc-profile-data") != 0, $"{name}: not a CMYK file with a profile");
            var images = generator.Generate(file, name).Images;
            Assert.Equal(2, images.Count);
            foreach (var image in images)
                Assert.DoesNotContain(CraftedImages.PngChunks(image.Data), chunk => chunk.Type == "iCCP");
        }
    }

    [Fact]
    public void A_block_that_is_not_a_profile_does_not_multiply_into_every_output()
    {
        // 64 x 64 px carrying four megabytes that are no profile: before, each of the six PNG outputs carried them too
        var pixels = new byte[64 * 64 * 3];
        var junk = Noise(3_900_000, 21);
        var file = CraftedImages.Png(64, 64, 2, ("iCCP", CraftedImages.IccpChunk(junk)), ("IDAT", CraftedImages.PngData(pixels, 64, 64, 3, _ => 0)));
        var all = new ThumbnailGenerator(ThumbnailOptions.Default with { Outputs = ThumbnailOutputs.Images });
        ThumbnailResult? result = null;
        Assert.Null(TestUtil.Within(Limit, () => result = all.Generate(file, "junk-profile.png")));
        Assert.Equal(6, result!.Images.Count);
        Assert.True(result.Images.Sum(image => (long)image.Data.Length) < 100_000, $"the outputs come to {result.Images.Sum(image => (long)image.Data.Length):N0} bytes");

        // a profile is still carried, and by every output; with a limit below its size, by none
        var profile = Profile(3000);
        file = CraftedImages.Png(64, 64, 2, ("iCCP", CraftedImages.IccpChunk(profile)), ("IDAT", CraftedImages.PngData(pixels, 64, 64, 3, _ => 0)));
        foreach (var (limit, carried) in new[] { (4 << 20, true), (2999, false) })
        {
            var generator = new ThumbnailGenerator(ThumbnailOptions.Default with
            {
                Outputs = ThumbnailOutputs.Images,
                Sizes = [32, 16],
                Limits = ResourceLimits.Default with { MaxIccProfileBytes = limit },
            });
            foreach (var image in generator.Generate(file, "profile.png").Images)
                Assert.Equal(carried, CraftedImages.PngChunks(image.Data).Any(chunk => chunk.Type == "iCCP"));
        }
    }

    [Fact]
    public void A_sparse_clipping_path_with_as_many_knots_is_drawn()
    {
        // the same number of knots laid out as a real outline is: each row crosses a few edges, and the picture is made
        const int side = 1500;
        var path = CraftedImages.Resource(2000, "", CraftedImages.PathData([.. Enumerable.Range(0, 65_535).Select(i => (i % 2 == 0 ? 0.1 : 0.9, i / 65_535.0))]));
        var tiff = CraftedImages.Tiff(side, side, 1, 5, 1, side, [CraftedImages.Lzw(new byte[side * side])], path);
        var error = TestUtil.Within(TimeSpan.FromSeconds(20), () =>
        {
            using var clipped = ClippingPath.ClipOnBackgroundOwned(tiff, ".tif");
            Assert.True(clipped.Clipped);
            Assert.Equal((side, side), (clipped.Width, clipped.Height));
        });
        Assert.Null(error);
    }

    // ---- loaders that are switched off -----------------------------------------------------------

    [Fact]
    public void Formats_libvips_marks_as_unsafe_for_untrusted_input_are_not_decoded_by_any_entry_point()
    {
        // libvips has loaders it does not vouch for (PPM, Radiance, CSV, matrix, its own .v): VipsInit blocks them, and the
        // clipping path entry point, which hands the bytes to libvips without detecting the format first, must not unblock them
        var files = new (string Name, byte[] File)[]
        {
            ("ppm", [.. "P6\n2 2\n255\n"u8, .. new byte[12]]),
            ("pgm", [.. "P5\n2 2\n255\n"u8, .. new byte[4]]),
            ("pfm", [.. "PF\n2 2\n-1.0\n"u8, .. new byte[48]]),
            ("hdr", [.. "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 2 +X 2\n"u8, .. new byte[16]]),
            ("csv", "1,2\n3,4\n"u8.ToArray()),
            ("mat", "2 2\n1 2\n3 4\n"u8.ToArray()),
            ("v", [0x08, 0xf2, 0xa6, 0xb6, 2, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0, .. new byte[100]]),
            ("v", [0xb6, 0xa6, 0xf2, 0x08, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 1, .. new byte[100]]),
        };
        foreach (var (name, file) in files)
            foreach (var fileName in new[] { "x." + name, "x.png", "x.tif", null })
            {
                TestUtil.Throws<UnsupportedFormatException>(Limit, () => ClippingPath.ClipOnBackground(file, fileName));
                TestUtil.Throws<UnsupportedFormatException>(Limit, () => ClippingPath.ClipOnBackgroundOwned(file, fileName));
                TestUtil.Throws<UnsupportedFormatException>(Limit, () => ClippingPath.ClipOnBackgroundToStream(file, new MemoryStream(), fileName));
                var error = TestUtil.Within(Limit, () => Assert.NotEqual(DocumentFormat.Image, Generator.Generate(file, fileName).Format));
                if (error is not (null or ThumbnailException)) Assert.Fail($"{name} as {fileName}: {Describe(error)}");
            }
    }

    // ---- many callers at once --------------------------------------------------------------------

    [Fact]
    public void Hostile_and_good_files_on_many_threads_at_once_do_not_disturb_each_other()
    {
        var pixels = Noise(200 * 150 * 3, 6);
        for (var i = 0; i < pixels.Length; i++) if ((i / 600) % 2 == 0) pixels[i] = (byte)(i / 7);
        var path = CraftedImages.Resource(2000, "Path 1", CraftedImages.PathData(Square));
        var goodPng = CraftedImages.Png(200, 150, 2, ("IDAT", CraftedImages.PngData(pixels, 200, 150, 3, y => y % 5)));
        var goodTiff = StripTiff(pixels, 200, 150, 3, 5, 16, path);
        var hostile = new List<(string Name, byte[] File)>
        {
            ("cut.png", goodPng.AsSpan(0, goodPng.Length * 2 / 3).ToArray()),
            ("cut.tif", goodTiff.AsSpan(0, goodTiff.Length * 2 / 3).ToArray()),
            ("bomb.png", CraftedImages.Png(200, 150, 2, ("IDAT", CraftedImages.Zlib(new byte[3_000_000])))),
            ("noise.png", CraftedImages.Png(200, 150, 2, ("IDAT", Noise(5000, 7)))),
            ("lzw.tif", CraftedImages.Tiff(200, 150, 3, 5, 1, 150, [Noise(5000, 8)])),
            ("huge.png", CraftedImages.Png(60_000, 60_000, 2, ("IDAT", CraftedImages.Zlib(new byte[100])))),
            ("strips.tif", CraftedImages.PatchTiff(goodTiff, 279, value: 0xFFFFFFF0)),
        };
        var options = Options with { Sizes = [120, 60] };
        var generator = new ThumbnailGenerator(options);
        var expectedPng = generator.Generate(goodPng, "good.png").Images.Select(i => i.Data).ToArray();
        var expectedTiff = generator.Generate(goodTiff, "good.tif").Images.Select(i => i.Data).ToArray();
        var expectedClip = ClippingPath.ClipOnBackground(goodTiff, ".tif").Data;

        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var error = TestUtil.Within(TimeSpan.FromSeconds(120), () =>
        {
            var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
            {
                for (var round = 0; round < 12; round++)
                {
                    var (name, file) = hostile[(t + round) % hostile.Count];
                    try { generator.Generate(file, name); }
                    catch (ThumbnailException) { }
                    catch (Exception e) { failures.Enqueue($"{name}: {Describe(e)}"); }
                    try { ClippingPath.ClipOnBackground(file, name); }
                    catch (ThumbnailException) { }
                    catch (Exception e) { failures.Enqueue($"clip {name}: {Describe(e)}"); }
                    try
                    {
                        var png = generator.Generate(goodPng, "good.png").Images.Select(i => i.Data).ToArray();
                        var tiff = generator.Generate(goodTiff, "good.tif").Images.Select(i => i.Data).ToArray();
                        using var owned = generator.GenerateOwned(goodPng, "good.png");
                        var ownedPng = owned.Images.Select(i => i.Data.ToArray()).ToArray();
                        var clip = ClippingPath.ClipOnBackground(goodTiff, ".tif").Data;
                        for (var i = 0; i < expectedPng.Length; i++)
                        {
                            if (!png[i].AsSpan().SequenceEqual(expectedPng[i])) failures.Enqueue($"thread {t}, round {round}: PNG thumbnail {i} differs");
                            if (!ownedPng[i].AsSpan().SequenceEqual(expectedPng[i])) failures.Enqueue($"thread {t}, round {round}: owned PNG thumbnail {i} differs");
                            if (!tiff[i].AsSpan().SequenceEqual(expectedTiff[i])) failures.Enqueue($"thread {t}, round {round}: TIFF thumbnail {i} differs");
                        }
                        if (!clip.AsSpan().SequenceEqual(expectedClip)) failures.Enqueue($"thread {t}, round {round}: clipped picture differs");
                    }
                    catch (Exception e) { failures.Enqueue($"thread {t}, round {round}: a good file failed: {Describe(e)}"); }
                }
            })).ToList();
            threads.ForEach(thread => thread.Start());
            threads.ForEach(thread => thread.Join());
        });
        Assert.Null(error);
        if (!failures.IsEmpty) Assert.Fail($"{failures.Count} failure(s):\n" + string.Join("\n", failures.Take(20)));
    }
}
