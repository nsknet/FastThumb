using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FastThumb.Images;
using SkiaSharp;

namespace FastThumb;

/// <summary>Result of <see cref="ClippingPath.ClipOnBackground"/>.</summary>
/// <param name="Data">Encoded RGB PNG bytes.</param>
/// <param name="Width">Output width in pixels.</param>
/// <param name="Height">Output height in pixels.</param>
/// <param name="Clipped">True when a Photoshop clipping path was found and applied; false when only existing alpha was flattened.</param>
public sealed record ClippedImage(byte[] Data, int Width, int Height, bool Clipped);

/// <summary>Metadata returned by <see cref="ClippingPath.ClipOnBackgroundToStream"/>.</summary>
/// <param name="Width">Output width in pixels.</param>
/// <param name="Height">Output height in pixels.</param>
/// <param name="BytesWritten">Total PNG bytes written to the destination stream.</param>
/// <param name="Clipped">True when a Photoshop clipping path was found and applied; false when only existing alpha was flattened.</param>
public readonly record struct ClippedImageInfo(int Width, int Height, long BytesWritten, bool Clipped);

/// <summary>
/// Disposable zero-LOH result of <see cref="ClippingPath.ClipOnBackgroundOwned"/>. Dispose when finished writing or
/// uploading <see cref="Data"/> to immediately release the underlying unmanaged buffer back to the allocator.
/// </summary>
public sealed class ClippedImageBuffer : IDisposable
{
    private IMemoryOwner<byte>? _owner;

    internal ClippedImageBuffer(IMemoryOwner<byte> owner, int width, int height, bool clipped)
    {
        _owner = owner;
        Width = width;
        Height = height;
        Clipped = clipped;
    }

    /// <summary>Encoded RGB PNG bytes backed by unmanaged memory (zero Large Object Heap allocation on .NET 8+).</summary>
    public ReadOnlyMemory<byte> Data => (_owner ?? throw new ObjectDisposedException(nameof(ClippedImageBuffer))).Memory;

    /// <summary>Output width in pixels.</summary>
    public int Width { get; }

    /// <summary>Output height in pixels.</summary>
    public int Height { get; }

    /// <summary>True when a Photoshop clipping path was found and applied; false when only existing alpha was flattened.</summary>
    public bool Clipped { get; }

    /// <summary>Releases the underlying output buffer immediately.</summary>
    public void Dispose()
    {
        Interlocked.Exchange(ref _owner, null)?.Dispose();
    }
}

/// <summary>
/// Photoshop clipping path (8BIM image resources) parser and renderer: reads path records directly from TIFF (tag 34377),
/// JPEG (APP13 "Photoshop 3.0"), or PSD files, rasterizes the anti-aliased even-odd mask with SkiaSharp (no SVG / librsvg),
/// and fuses clipping, background flattening, and optional square padding into a single parallel pass.
/// </summary>
public static unsafe class ClippingPath
{
    private const ushort TiffPhotoshopTag = 34377;
    private const ushort PathFirst = 2000;
    private const ushort PathLast = 2997;
    private const ushort ClippingPathName = 2999;
    private const double Fixed824 = 1u << 24;
    private const int MaxRecords = 65_536;
    private const int MaxResources = 4_096;
    private const int MaxResourceBytes = 32 * 1024 * 1024;

    private readonly struct Resource
    {
        public readonly ushort Id;
        public readonly int NameOffset;
        public readonly int NameLength;
        public readonly int DataOffset;
        public readonly int DataLength;

        public Resource(ushort id, int nameOffset, int nameLength, int dataOffset, int dataLength)
        {
            Id = id;
            NameOffset = nameOffset;
            NameLength = nameLength;
            DataOffset = dataOffset;
            DataLength = dataLength;
        }
    }

    /// <summary>
    /// Decodes the image at full size, replaces its alpha with the embedded Photoshop clipping path (keeping its own alpha
    /// when none is present), flattens onto <c>(backgroundR, backgroundG, backgroundB)</c>, optionally centres onto a square
    /// of that colour, and encodes as an RGB PNG.
    /// </summary>
    public static ClippedImage ClipOnBackground(
        ReadOnlyMemory<byte> data,
        string? fileName = null,
        byte backgroundR = 255,
        byte backgroundG = 255,
        byte backgroundB = 255,
        bool square = true,
        int pngCompressionLevel = 2,
        PngFilter pngFilter = PngFilter.Auto,
        bool encodeInParallel = true,
        ResourceLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        var (flat, clipped) = PrepareClipped(
            data, fileName, backgroundR, backgroundG, backgroundB, square,
            pngCompressionLevel, pngFilter, encodeInParallel, limits, cancellationToken, out var deadline, out var prevToken);
        try
        {
            using (flat)
            {
                var resolvedFilter = ParallelPngEncoder.ResolveFilter(pngFilter, isPicture: true);
                byte[] png;
#if NET8_0_OR_GREATER
                png = ParallelPngEncoder.Encode(flat, pngCompressionLevel, resolvedFilter, encodeInParallel);
#else
                VipsInit.Ensure();
                using var vips = flat.WrapNetVips(attachIcc: true);
                var vf = resolvedFilter == PngFilter.Up ? NetVips.Enums.ForeignPngFilter.Up : NetVips.Enums.ForeignPngFilter.None;
                png = VipsInit.RunWithKill(vips, () => vips.PngsaveBuffer(compression: pngCompressionLevel, filter: vf));
#endif
                return new ClippedImage(png, flat.Width, flat.Height, clipped);
            }
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested && deadline is { IsCancellationRequested: true })
        {
            throw new TimeoutException($"The file took longer than {(limits ?? ResourceLimits.Default).Timeout!.Value.TotalSeconds:0.#} s (ResourceLimits.Timeout).", e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ThumbnailGenerator.ThrowTranslated(e);
            throw;
        }
        finally
        {
            Guard.Cancellation = prevToken;
            deadline?.Dispose();
        }
    }

    /// <summary>
    /// Same as <see cref="ClipOnBackground"/>, returning an <see cref="IDisposable"/> <see cref="ClippedImageBuffer"/>
    /// backed by unmanaged memory on .NET 8+ (zero LOH allocation for multi-megabyte PNGs).
    /// </summary>
    public static ClippedImageBuffer ClipOnBackgroundOwned(
        ReadOnlyMemory<byte> data,
        string? fileName = null,
        byte backgroundR = 255,
        byte backgroundG = 255,
        byte backgroundB = 255,
        bool square = true,
        int pngCompressionLevel = 2,
        PngFilter pngFilter = PngFilter.Auto,
        bool encodeInParallel = true,
        ResourceLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        var (flat, clipped) = PrepareClipped(
            data, fileName, backgroundR, backgroundG, backgroundB, square,
            pngCompressionLevel, pngFilter, encodeInParallel, limits, cancellationToken, out var deadline, out var prevToken);
        try
        {
            using (flat)
            {
                var resolvedFilter = ParallelPngEncoder.ResolveFilter(pngFilter, isPicture: true);
                IMemoryOwner<byte> owner;
#if NET8_0_OR_GREATER
                owner = ParallelPngEncoder.EncodeOwned(flat, pngCompressionLevel, resolvedFilter, encodeInParallel);
#else
                VipsInit.Ensure();
                using var vips = flat.WrapNetVips(attachIcc: true);
                var vf = resolvedFilter == PngFilter.Up ? NetVips.Enums.ForeignPngFilter.Up : NetVips.Enums.ForeignPngFilter.None;
                owner = new ArrayMemoryOwner(vips.PngsaveBuffer(compression: pngCompressionLevel, filter: vf));
#endif
                return new ClippedImageBuffer(owner, flat.Width, flat.Height, clipped);
            }
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested && deadline is { IsCancellationRequested: true })
        {
            throw new TimeoutException($"The file took longer than {(limits ?? ResourceLimits.Default).Timeout!.Value.TotalSeconds:0.#} s (ResourceLimits.Timeout).", e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ThumbnailGenerator.ThrowTranslated(e);
            throw;
        }
        finally
        {
            Guard.Cancellation = prevToken;
            deadline?.Dispose();
        }
    }

    /// <summary>
    /// Same as <see cref="ClipOnBackground"/>, streaming the encoded PNG directly into <paramref name="destination"/>
    /// with zero Large Object Heap allocation and without materializing the complete output in memory on .NET 8+.
    /// </summary>
    public static ClippedImageInfo ClipOnBackgroundToStream(
        ReadOnlyMemory<byte> data,
        Stream destination,
        string? fileName = null,
        byte backgroundR = 255,
        byte backgroundG = 255,
        byte backgroundB = 255,
        bool square = true,
        int pngCompressionLevel = 2,
        PngFilter pngFilter = PngFilter.Auto,
        bool encodeInParallel = true,
        ResourceLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var (flat, clipped) = PrepareClipped(
            data, fileName, backgroundR, backgroundG, backgroundB, square,
            pngCompressionLevel, pngFilter, encodeInParallel, limits, cancellationToken, out var deadline, out var prevToken);
        try
        {
            using (flat)
            {
                var resolvedFilter = ParallelPngEncoder.ResolveFilter(pngFilter, isPicture: true);
                long written;
#if NET8_0_OR_GREATER
                written = ParallelPngEncoder.EncodeToStream(flat, pngCompressionLevel, resolvedFilter, encodeInParallel, destination);
#else
                VipsInit.Ensure();
                using var vips = flat.WrapNetVips(attachIcc: true);
                var vf = resolvedFilter == PngFilter.Up ? NetVips.Enums.ForeignPngFilter.Up : NetVips.Enums.ForeignPngFilter.None;
                var png = vips.PngsaveBuffer(compression: pngCompressionLevel, filter: vf);
                destination.Write(png, 0, png.Length);
                written = png.Length;
#endif
                return new ClippedImageInfo(flat.Width, flat.Height, written, clipped);
            }
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested && deadline is { IsCancellationRequested: true })
        {
            throw new TimeoutException($"The file took longer than {(limits ?? ResourceLimits.Default).Timeout!.Value.TotalSeconds:0.#} s (ResourceLimits.Timeout).", e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ThumbnailGenerator.ThrowTranslated(e);
            throw;
        }
        finally
        {
            Guard.Cancellation = prevToken;
            deadline?.Dispose();
        }
    }

    private static (PixelBuffer Flat, bool Clipped) PrepareClipped(
        ReadOnlyMemory<byte> data,
        string? fileName,
        byte backgroundR,
        byte backgroundG,
        byte backgroundB,
        bool square,
        int pngCompressionLevel,
        PngFilter pngFilter,
        bool encodeInParallel,
        ResourceLimits? limits,
        CancellationToken cancellationToken,
        out CancellationTokenSource? deadline,
        out CancellationToken prevToken)
    {
        SupportedPlatform.Require();
        limits ??= ResourceLimits.Default;
        if (pngCompressionLevel is < 0 or > 9)
            throw new ArgumentException("PNG compression level must be between 0 and 9.", nameof(pngCompressionLevel));
        if (!Enum.IsDefined(pngFilter))
            throw new ArgumentException("Unknown PNG filter.", nameof(pngFilter));
        if (data.Length > limits.MaxInputBytes)
            throw new ResourceLimitExceededException($"The input is larger than {limits.MaxInputBytes:N0} bytes (ResourceLimits.MaxInputBytes).");

        cancellationToken.ThrowIfCancellationRequested();
        var array = MemoryMarshal.TryGetArray(data, out var seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length
            ? seg.Array
            : data.ToArray();
        var extension = string.IsNullOrEmpty(fileName) ? null : fileName.StartsWith('.') ? fileName : Path.GetExtension(fileName);

        deadline = limits.Timeout is { } lim ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        if (limits.Timeout is { } after) deadline!.CancelAfter(after);
        prevToken = Guard.Cancellation;
        Guard.Cancellation = deadline?.Token ?? cancellationToken;
        using var budget = Guard.EnterBudget();
        try
        {
            var request = DecodeRequest.Full(limits.MaxPixels) with { MaxIccBytes = limits.MaxIccProfileBytes };
            using var picture = Thumbnailer.DecodeToBuffer(array, extension, request, encodeInParallel, dropOpaqueAlpha: false);
            var w = picture.Width;
            var h = picture.Height;

            using var maskBitmap = RenderClipMask(array, w, h, orientation: picture.Orientation);
            var clipped = maskBitmap != null;

            var sideW = square ? Math.Max(w, h) : w;
            var sideH = square ? Math.Max(w, h) : h;
            if ((long)sideW * sideH > limits.MaxPixels)
                throw new ResourceLimitExceededException("The squared picture exceeds the pixel limit (ResourceLimits.MaxPixels).");

            var left = (sideW - w) / 2;
            var top = (sideH - h) / 2;

            // flattened to RGB: the profile of a grey picture no longer describes it
            var flat = PixelBuffer.Allocate(sideW, sideH, 3, picture.Bands >= 3 ? picture.IccProfile : null);
            try
            {
                FuseClipFlattenPad(picture, maskBitmap, flat, left, top, backgroundR, backgroundG, backgroundB, encodeInParallel);
                return (flat, clipped);
            }
            catch
            {
                flat.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested && deadline is { IsCancellationRequested: true })
        {
            Guard.Cancellation = prevToken;
            deadline.Dispose();
            throw new TimeoutException($"The file took longer than {limits.Timeout!.Value.TotalSeconds:0.#} s (ResourceLimits.Timeout).", e);
        }
        catch (Exception e)
        {
            Guard.Cancellation = prevToken;
            deadline?.Dispose();
            if (e is not OperationCanceledException) ThumbnailGenerator.ThrowTranslated(e);
            throw;
        }
    }

    private static void FuseClipFlattenPad(
        PixelBuffer picture, SKBitmap? maskBitmap, PixelBuffer flat,
        int left, int top, byte bgR, byte bgG, byte bgB, bool parallel)
    {
        var w = picture.Width;
        var h = picture.Height;
        var sideW = flat.Width;
        var sideH = flat.Height;
        var bands = picture.Bands;
        var srcBase = picture.Pointer;
        var dstBase = flat.Pointer;
        var maskBase = maskBitmap != null ? (byte*)maskBitmap.GetPixels() : null;
        var maskStride = maskBitmap?.RowBytes ?? 0;
        var dstRowBytes = (nint)sideW * 3;
        var srcRowBytes = (nint)w * bands;
        var token = Guard.Cancellation;

        void DoRow(int y)
        {
            var row = dstBase + y * dstRowBytes;
            if (y < top || y >= top + h)
            {
                FillRgb(row, sideW, bgR, bgG, bgB);
                return;
            }
            var sy = y - top;
            if (left > 0) FillRgb(row, left, bgR, bgG, bgB);
            var rightCount = sideW - left - w;
            if (rightCount > 0) FillRgb(row + (nint)(left + w) * 3, rightCount, bgR, bgG, bgB);

            var dst = row + (nint)left * 3;
            var line = srcBase + sy * srcRowBytes;
            var cover = maskBase != null ? maskBase + (nint)sy * maskStride : null;

            if (bands == 4)
            {
                for (var x = 0; x < w; x++, line += 4, dst += 3)
                {
                    uint a = cover != null ? cover[x] : line[3];
                    if (a == 255) { dst[0] = line[0]; dst[1] = line[1]; dst[2] = line[2]; }
                    else if (a == 0) { dst[0] = bgR; dst[1] = bgG; dst[2] = bgB; }
                    else
                    {
                        var na = 255u - a;
                        dst[0] = (byte)((line[0] * a + bgR * na + 127) / 255);
                        dst[1] = (byte)((line[1] * a + bgG * na + 127) / 255);
                        dst[2] = (byte)((line[2] * a + bgB * na + 127) / 255);
                    }
                }
            }
            else if (bands == 3)
            {
                for (var x = 0; x < w; x++, line += 3, dst += 3)
                {
                    uint a = cover != null ? cover[x] : 255u;
                    if (a == 255) { dst[0] = line[0]; dst[1] = line[1]; dst[2] = line[2]; }
                    else if (a == 0) { dst[0] = bgR; dst[1] = bgG; dst[2] = bgB; }
                    else
                    {
                        var na = 255u - a;
                        dst[0] = (byte)((line[0] * a + bgR * na + 127) / 255);
                        dst[1] = (byte)((line[1] * a + bgG * na + 127) / 255);
                        dst[2] = (byte)((line[2] * a + bgB * na + 127) / 255);
                    }
                }
            }
            else if (bands == 2)
            {
                for (var x = 0; x < w; x++, line += 2, dst += 3)
                {
                    uint a = cover != null ? cover[x] : line[1];
                    var g = line[0];
                    if (a == 255) { dst[0] = g; dst[1] = g; dst[2] = g; }
                    else if (a == 0) { dst[0] = bgR; dst[1] = bgG; dst[2] = bgB; }
                    else
                    {
                        var na = 255u - a;
                        dst[0] = (byte)((g * a + bgR * na + 127) / 255);
                        dst[1] = (byte)((g * a + bgG * na + 127) / 255);
                        dst[2] = (byte)((g * a + bgB * na + 127) / 255);
                    }
                }
            }
            else
            {
                for (var x = 0; x < w; x++, dst += 3)
                {
                    uint a = cover != null ? cover[x] : 255u;
                    var g = line[x];
                    if (a == 255) { dst[0] = g; dst[1] = g; dst[2] = g; }
                    else if (a == 0) { dst[0] = bgR; dst[1] = bgG; dst[2] = bgB; }
                    else
                    {
                        var na = 255u - a;
                        dst[0] = (byte)((g * a + bgR * na + 127) / 255);
                        dst[1] = (byte)((g * a + bgG * na + 127) / 255);
                        dst[2] = (byte)((g * a + bgB * na + 127) / 255);
                    }
                }
            }
        }

        if (parallel && (long)sideW * sideH >= 262_144)
            Parallel.For(0, sideH, new ParallelOptions { CancellationToken = token }, DoRow);
        else
            for (var y = 0; y < sideH; y++) { token.ThrowIfCancellationRequested(); DoRow(y); }
    }

    private static void FillRgb(byte* dst, int pixels, byte r, byte g, byte b)
    {
        var byteCount = (long)pixels * 3;
        if (r == g && g == b && byteCount <= int.MaxValue)
        {
            new Span<byte>(dst, (int)byteCount).Fill(r);
            return;
        }
        var end = dst + (nint)byteCount;
        for (var p = dst; p < end; p += 3)
        {
            p[0] = r; p[1] = g; p[2] = b;
        }
    }

    // Work of the anti-aliasing rasterizer, in units of about a quarter of a nanosecond: the rows each segment crosses,
    // times the spans one row can be cut into. An outline, however detailed, crosses a row a few times; knots that run
    // from the top of the picture to the bottom and back cross every row every time, and Skia then needs minutes.
    private const long MaskWorkInOneCall = 1_000_000_000;      // below this the mask is one call, as it always was
    private const long MaskWorkABand = 200_000_000;            // the first band of a path that is drawn in bands
    private const long MaskWorkLimit = 50_000_000_000;         // 15 times the heaviest outline 65 536 knots can make

    /// <summary>Extracts and rasterizes the Photoshop clipping path as an 8-bit anti-aliased even-odd mask, or null if none.</summary>
    /// <remarks>
    /// One call into Skia cannot be stopped. A path whose worst case is light is drawn in one call; any other is drawn
    /// in bands of rows, with the cancellation and the time limit checked between two bands, and one that could keep
    /// the rasterizer busy for longer than any outline does is refused. Skia approximates a curve anew once it is cut
    /// at a band, so an edge drawn in bands may lie a fraction of a pixel from where one call puts it; a path light
    /// enough for one call, which is every outline met so far, is drawn exactly as before.
    /// <paramref name="bandRows"/> forces bands of that many rows (tests).
    /// <paramref name="width"/> x <paramref name="height"/> is the upright picture; the path is stored for the picture as
    /// the file holds it, and <paramref name="orientation"/> (EXIF, 1 to 8) turns it the way the picture was turned.
    /// </remarks>
    internal static SKBitmap? RenderClipMask(byte[] file, int width, int height, int bandRows = 0, int orientation = 1)
    {
        var pathData = ExtractClippingPathBytes(file);
        if (pathData.IsEmpty) return null;
        using var path = BuildPath(pathData, width, height, orientation, out var segments, out var segmentRows);
        if (path == null) return null;

        var spansARow = Math.Min(segments, Math.Max(width, 64));
        var work = Math.Max(segmentRows * spansARow, (long)segments * Math.Max(1, height));
        if (work > MaskWorkLimit)
            throw new ResourceLimitExceededException("The clipping path crosses the picture too many times to be drawn.");

        var mask = new SKBitmap(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul));
        if (mask.GetPixels() == IntPtr.Zero)
        {
            mask.Dispose();
            throw new ResourceLimitExceededException("Unable to allocate clipping path mask.");
        }
        try
        {
            using var canvas = new SKCanvas(mask);
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
            if (bandRows <= 0 && work <= MaskWorkInOneCall)
            {
                canvas.DrawPath(path, paint);
                return mask;
            }

            var adapt = bandRows <= 0;
            var rows = adapt ? (int)Math.Max(1, Math.Min(height, MaskWorkABand / Math.Max(1, (long)segments * spansARow))) : bandRows;
            for (var y = 0; y < height;)
            {
                Guard.Check();
                var bottom = (int)Math.Min(height, (long)y + rows);
                var started = Stopwatch.GetTimestamp();
                canvas.Save();
                canvas.ClipRect(new SKRect(0, y, width, bottom));      // whole pixels: the clip itself needs no anti-aliasing
                canvas.DrawPath(path, paint);
                canvas.Restore();
                y = bottom;
                if (!adapt) continue;
                // a band that was light is followed by a taller one, so an outline with many knots is a handful of calls
                var milliseconds = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                if (milliseconds < 20) rows = (int)Math.Min(height, rows * 4L);
                else if (milliseconds > 150) rows = Math.Max(1, rows / 2);
            }
            return mask;
        }
        catch
        {
            mask.Dispose();
            throw;
        }
    }

    internal static ReadOnlySpan<byte> ExtractClippingPathBytes(byte[] file)
    {
        var res = ExtractPhotoshopResources(file, out var ownedBuf);
        if (res.IsEmpty) return default;
        var resources = ParseResources(res);
        if (resources.Count == 0) return default;

        var firstIdx = -1;
        var clipNameIdx = -1;
        for (var i = 0; i < resources.Count; i++)
        {
            var r = resources[i];
            if (firstIdx < 0 && r.Id is >= PathFirst and <= PathLast) firstIdx = i;
            if (clipNameIdx < 0 && r.Id == ClippingPathName) clipNameIdx = i;
        }
        if (firstIdx < 0) return default;

        if (clipNameIdx >= 0)
        {
            var clip = resources[clipNameIdx];
            if (clip.DataLength > 0)
            {
                var nameLen = Math.Min(res[clip.DataOffset], clip.DataLength - 1);
                var wanted = res.Slice(clip.DataOffset + 1, nameLen);
                foreach (var r in resources)
                {
                    if (r.Id is >= PathFirst and <= PathLast && res.Slice(r.NameOffset, r.NameLength).SequenceEqual(wanted))
                        return ownedBuf != null ? ownedBuf.AsSpan(r.DataOffset, r.DataLength) : res.Slice(r.DataOffset, r.DataLength);
                }
            }
        }
        var chosen = resources[firstIdx];
        return ownedBuf != null ? ownedBuf.AsSpan(chosen.DataOffset, chosen.DataLength) : res.Slice(chosen.DataOffset, chosen.DataLength);
    }

    private static ReadOnlySpan<byte> ExtractPhotoshopResources(byte[] b, out byte[]? owned)
    {
        owned = null;
        if (b.Length < 8) return default;
        if ((b[0] == 'I' && b[1] == 'I') || (b[0] == 'M' && b[1] == 'M'))
            return ReadTiffTag(b, TiffPhotoshopTag);
        if (b[0] == 0xFF && b[1] == 0xD8)
        {
            owned = ReadJpegApp13(b);
            return owned;
        }
        if (b[0] == '8' && b[1] == 'B' && b[2] == 'P' && b[3] == 'S')
            return ReadPsdResources(b);
        return default;
    }

    private static ReadOnlySpan<byte> ReadTiffTag(byte[] b, ushort tag)
    {
        var le = b[0] == 'I';
        ushort U16(int o) => le ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o)) : BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o));
        uint U32(int o) => le ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o)) : BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o));

        if (U16(2) != 42) return default;
        long ifd = U32(4);
        if (ifd < 8 || ifd + 2 > b.Length) return default;
        int n = Math.Min((int)U16((int)ifd), 4096);
        for (var i = 0; i < n; i++)
        {
            var eLong = ifd + 2 + (long)i * 12;
            if (eLong < 0 || eLong + 12 > b.Length) break;
            var e = (int)eLong;
            if (U16(e) != tag) continue;
            var ty = U16(e + 2);
            var unit = ty switch { 3 => 2L, 4 => 4L, _ => 1L };
            var size = (long)U32(e + 4) * unit;
            long off = size <= 4 ? eLong + 8 : U32(e + 8);
            if (size <= 0 || size > MaxResourceBytes || off < 0 || off + size > b.Length) return default;
            return b.AsSpan((int)off, (int)size);
        }
        return default;
    }

    private static byte[]? ReadJpegApp13(byte[] b)
    {
        ReadOnlySpan<byte> sig = "Photoshop 3.0\0"u8;
        using var ms = new MemoryStream();
        var o = 2;
        while (o + 4 <= b.Length && b[o] == 0xFF)
        {
            while (o + 1 < b.Length && b[o + 1] == 0xFF) o++;
            if (o + 4 > b.Length) break;
            var marker = b[o + 1];
            if (marker is 0xDA or 0xD9) break;
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) { o += 2; continue; }
            var len = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o + 2));
            if (len < 2) break;
            if (marker == 0xED && (long)o + 2 + len <= b.Length)
            {
                var seg = b.AsSpan(o + 4, len - 2);
                if (seg.StartsWith(sig))
                {
                    var rest = seg.Slice(sig.Length);
                    if (ms.Length + rest.Length > MaxResourceBytes) break;
#if NETFRAMEWORK
                    ms.Write(rest.ToArray(), 0, rest.Length);
#else
                    ms.Write(rest);
#endif
                }
            }
            var next = (long)o + 2 + len;
            if (next > b.Length) break;
            o = (int)next;
        }
        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private static ReadOnlySpan<byte> ReadPsdResources(byte[] b)
    {
        if (b.Length < 34) return default;
        long o = 26;
        o += 4L + BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan((int)o));
        if (o < 30 || o + 4 > b.Length) return default;
        long len = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan((int)o));
        if (len <= 0 || len > MaxResourceBytes || o + 4 + len > b.Length) return default;
        return b.AsSpan((int)(o + 4), (int)len);
    }

    private static List<Resource> ParseResources(ReadOnlySpan<byte> res)
    {
        var list = new List<Resource>();
        long o = 0;
        while (list.Count < MaxResources && o + 12 <= res.Length && res[(int)o] == '8' && res[(int)o + 1] == 'B' && res[(int)o + 2] == 'I' && res[(int)o + 3] == 'M')
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(res.Slice((int)o + 4));
            int nameLen = res[(int)o + 6];
            if (o + 7 + nameLen > res.Length) break;
            var nameOff = (int)o + 7;
            o += 6 + ((1 + nameLen + 1) & ~1);
            if (o + 4 > res.Length) break;
            var declared = BinaryPrimitives.ReadUInt32BigEndian(res.Slice((int)o));
            var avail = (long)res.Length - o - 4;
            var size = (int)Math.Min(declared, (uint)Math.Max(0, Math.Min(avail, int.MaxValue)));
            o += 4;
            list.Add(new Resource(id, nameOff, nameLen, (int)o, size));
            o += ((long)size + 1) & ~1L;
        }
        return list;
    }

    /// <summary>
    /// The path, with the number of its segments and the number of rows they cross, summed (a segment within one row
    /// counts as one): what <see cref="RenderClipMask"/> estimates the rasterizer's work from.
    /// </summary>
    private static SKPath? BuildPath(ReadOnlySpan<byte> data, double width, double height, int orientation, out int segments, out long segmentRows)
    {
        segments = 0;
        segmentRows = 0;
        var subpaths = new List<(bool Closed, List<(float Px, float Py, float Ax, float Ay, float Lx, float Ly)> Knots)>();
        var count = Math.Min(data.Length / 26, MaxRecords);
        // Clamp coordinates to a sane bounding box around the canvas so extreme out-of-range coordinates cannot stall Skia.
        var minX = (float)(-4.0 * width);
        var maxX = (float)(5.0 * width);
        var minY = (float)(-4.0 * height);
        var maxY = (float)(5.0 * height);

        // orientations 5 to 8 swap the axes; the axis that then runs the other way is counted from its far end
        var swap = orientation is >= 5 and <= 8;
        var flipX = orientation is 2 or 3 or 6 or 7;
        var flipY = orientation is 3 or 4 or 7 or 8;

        static float ClampCoord(int rawFixed, bool flip, double scale, float lo, float hi)
        {
            var part = rawFixed / Fixed824;
            var v = (float)((flip ? 1 - part : part) * scale);
            return !float.IsNaN(v) && !float.IsInfinity(v) ? Math.Clamp(v, lo, hi) : 0f;
        }

        // a point is stored as (y, x)
        (float X, float Y) Point(ReadOnlySpan<byte> stored)
        {
            var first = BinaryPrimitives.ReadInt32BigEndian(stored);
            var second = BinaryPrimitives.ReadInt32BigEndian(stored[4..]);
            return (ClampCoord(swap ? first : second, flipX, width, minX, maxX), ClampCoord(swap ? second : first, flipY, height, minY, maxY));
        }

        for (var r = 0; r < count; r++)
        {
            if ((r & 1023) == 0) Guard.Check();
            var o = r * 26;
            var selector = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(o));
            switch (selector)
            {
                case 0 or 3:
                    subpaths.Add((selector == 0, []));
                    break;
                case 1 or 2 or 4 or 5:
                    if (subpaths.Count > 0)
                    {
                        var (px, py) = Point(data.Slice(o + 2));
                        var (ax, ay) = Point(data.Slice(o + 10));
                        var (lx, ly) = Point(data.Slice(o + 18));
                        subpaths[^1].Knots.Add((px, py, ax, ay, lx, ly));
                    }
                    break;
            }
        }

        // a curve stays within its four control points: the rows between the lowest and the highest of them, in the picture
        var top = (float)height;
        long Rows(float y0, float y1, float y2, float y3)
        {
            var low = Math.Max(0f, Math.Min(Math.Min(y0, y1), Math.Min(y2, y3)));
            var high = Math.Min(top, Math.Max(Math.Max(y0, y1), Math.Max(y2, y3)));
            return high > low ? (long)(high - low) + 1 : 1;
        }

        using var path = new SKPathBuilder { FillType = SKPathFillType.EvenOdd };
        var any = false;
        foreach (var (closed, knots) in subpaths)
        {
            if (knots.Count < 2) continue;
            any = true;
            path.MoveTo(knots[0].Ax, knots[0].Ay);
            for (var i = 0; i < knots.Count - 1; i++)
            {
                var from = knots[i];
                var to = knots[i + 1];
                path.CubicTo(from.Lx, from.Ly, to.Px, to.Py, to.Ax, to.Ay);
                segmentRows += Rows(from.Ay, from.Ly, to.Py, to.Ay);
            }
            segments += knots.Count - 1;
            if (closed)
            {
                var last = knots[^1];
                var first = knots[0];
                path.CubicTo(last.Lx, last.Ly, first.Px, first.Py, first.Ax, first.Ay);
                path.Close();
                segmentRows += Rows(last.Ay, last.Ly, first.Py, first.Ay);
                segments++;
            }
        }
        return any ? path.Detach() : null;
    }
}
