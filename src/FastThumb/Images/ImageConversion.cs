using SkiaSharp;

namespace FastThumb.Images;

/// <summary>The steps behind <see cref="ImageConverter"/>: one decoded picture, and one resampling of it.</summary>
internal static unsafe class ImageConversion
{
    /// <summary>The border of a larger picture is first looked for on a copy of this size, see <see cref="FindContent"/>.</summary>
    private const int TrimPreviewSide = 1000;

    /// <summary>Below this many pixels a parallel loop costs more than it saves.</summary>
    private const long ParallelPixels = 262_144;

    internal readonly record struct Box(int X, int Y, int Width, int Height);

    public static ConvertedImage Run(byte[] data, string? extension, ImageConvertOptions options)
    {
        RequireImage(data, extension);
        data = ManagedImages.Inflated(data, options.Limits.MaxInputBytes);
        var parallel = options.EncodeInParallel;

        var picture = Decode(data, extension, options);
        try
        {
            using var mask = options.ApplyClippingPath
                ? ClippingPath.RenderClipMask(data, picture.Width, picture.Height, orientation: picture.Orientation)
                : null;
            var background = options.Background ?? ImageColor.Transparent;
            Replace(ref picture, Compose(picture, mask, Storable(background, options.Format), parallel));

            var part = new Box(0, 0, picture.Width, picture.Height);
            var margin = 0;
            var marginColor = ImageColor.Transparent;
            if (options.Trim is { } trim)
            {
                var threshold = (int)Math.Round(trim.Tolerance * 255);
                marginColor = Storable(trim.Color ?? (background.A > 0 ? background : TopLeft(picture, threshold)), options.Format);
                margin = trim.Margin;
                part = FindContent(picture, marginColor, threshold, parallel) ?? part;
            }

            // where everything goes, before any of it is drawn: the frame is the picture with its margin, the canvas adds the padding
            double width = part.Width + 2.0 * margin, height = part.Height + 2.0 * margin;
            var scale = Scale(width, height, options);
            int frameWidth = Scaled(width, scale), frameHeight = Scaled(height, scale);
            var canvasWidth = options.PadToSquare ? Math.Max(frameWidth, frameHeight) : frameWidth;
            var canvasHeight = options.PadToSquare ? canvasWidth : frameHeight;
            CheckSize(canvasWidth, canvasHeight, options);

            Replace(ref picture, Resample(picture, part,
                margin == 0 ? frameWidth : Math.Min(frameWidth, Scaled(part.Width, scale)),
                margin == 0 ? frameHeight : Math.Min(frameHeight, Scaled(part.Height, scale)), parallel));
            Replace(ref picture, Place(picture, frameWidth, frameHeight, marginColor, canvasWidth, canvasHeight,
                Storable(options.PadColor ?? background, options.Format)));

            Guard.Check();
            return new ConvertedImage(ImageEncoders.Encode(picture, options), picture.Width, picture.Height, options.Format, mask != null);
        }
        finally { picture.Dispose(); }
    }

    private static void RequireImage(byte[] data, string? extension)
    {
        DocumentFormat format;
        // a container (ZIP, OLE) is opened to tell what is in it: a damaged one is not an image either
        try { format = FormatDetector.Detect(data, extension); }
        catch (Exception e) when (e is IOException or InvalidDataException) { throw new UnsupportedFormatException("The input is not an image.", e); }
        if (format != DocumentFormat.Image)
            throw new UnsupportedFormatException($"The input is not an image ({format}). Use ThumbnailGenerator for documents and videos.");
    }

    private static PixelBuffer Decode(byte[] data, string? extension, ImageConvertOptions options)
    {
        var limits = options.Limits;
        // a decoder may hand out a smaller picture as long as nothing is enlarged from it; the margin is in pixels of the
        // full picture, and how much of it is left after the trim is not known yet
        Func<int, int, bool> bigEnough = options.Trim == null
            ? (width, height) => width >= options.MaxWidth || height >= options.MaxHeight
            : static (_, _) => false;
        var request = new DecodeRequest(limits.MaxPixels, bigEnough) { MaxIccBytes = limits.MaxIccProfileBytes };
        return Thumbnailer.DecodeToBuffer(data, extension, request, options.EncodeInParallel, dropOpaqueAlpha: true);
    }

    private static void Replace(ref PixelBuffer picture, PixelBuffer next)
    {
        if (ReferenceEquals(picture, next)) return;
        picture.Dispose();
        picture = next;
    }

    /// <summary><paramref name="part"/> of the picture at another size; the same buffer when that is all of it at its own size.</summary>
    private static PixelBuffer Resample(PixelBuffer picture, Box part, int width, int height, bool parallel)
    {
        if (part.Width != width || part.Height != height)
            return SimdResizer.ResizePart(picture, part.X, part.Y, part.Width, part.Height, width, height, parallel);
        if (width == picture.Width && height == picture.Height) return picture;
        // copied: the resizer would round the colours of transparent pixels on the way through
        var copy = PixelBuffer.Allocate(width, height, picture.Bands, picture.IccProfile);
        for (var y = 0; y < height; y++) picture.RowSpan(part.Y + y).Slice(part.X * picture.Bands, copy.RowBytes).CopyTo(copy.RowSpan(y));
        return copy;
    }

    /// <summary>The colour as the format can hold it: on white when it has no transparency.</summary>
    private static ImageColor Storable(ImageColor color, ImageFormat format)
    {
        if (color.A == 255 || format is not (ImageFormat.Jpeg or ImageFormat.Bmp)) return color;
        byte OnWhite(byte channel) => (byte)((channel * color.A + 255 * (255 - color.A) + 127) / 255);
        return new ImageColor(OnWhite(color.R), OnWhite(color.G), OnWhite(color.B));
    }

    private static double Scale(double width, double height, ImageConvertOptions options)
    {
        var scale = Math.Min((options.MaxWidth ?? double.PositiveInfinity) / width, (options.MaxHeight ?? double.PositiveInfinity) / height);
        return double.IsPositiveInfinity(scale) || (scale > 1 && !options.AllowEnlarge) ? 1 : scale;
    }

    private static int Scaled(double length, double scale) => (int)Math.Clamp(Math.Round(length * scale, MidpointRounding.AwayFromZero), 1, int.MaxValue);

    private static void CheckSize(int width, int height, ImageConvertOptions options)
    {
        if ((long)width * height > options.Limits.MaxPixels)
            throw new ResourceLimitExceededException(
                $"The result would be {width} x {height} px, more than {options.Limits.MaxPixels:N0} pixels (ResourceLimits.MaxPixels).");
        var side = options.Format switch
        {
            ImageFormat.Jpeg => 65500,
            ImageFormat.WebP => 16383,
            ImageFormat.Gif or ImageFormat.Tga => 65535,
            _ => int.MaxValue,
        };
        if (Math.Max(width, height) > side)
            throw new ResourceLimitExceededException($"The result would be {width} x {height} px, and {options.Format} holds at most {side} px a side.");
    }

    /// <summary>
    /// The picture with <paramref name="mask"/>, when there is one, as its transparency, on <paramref name="background"/>. The
    /// same buffer when there is nothing to do.
    /// </summary>
    internal static PixelBuffer Compose(PixelBuffer picture, SKBitmap? mask, ImageColor background, bool parallel)
    {
        if (mask == null && (!picture.HasAlpha || background.A == 0)) return picture;
        int width = picture.Width, height = picture.Height, sourceBands = picture.Bands;
        var grey = sourceBands < 3 && (background.A == 0 || IsGrey(background));
        var colours = grey ? 1 : 3;
        var alpha = background.A < 255;
        var bands = colours + (alpha ? 1 : 0);

        // the profile of a grey picture does not describe an RGB one
        var result = PixelBuffer.Allocate(width, height, bands, sourceBands >= 3 || grey ? picture.IccProfile : null);
        try
        {
            var source = picture.Pointer;
            var target = result.Pointer;
            var cover = mask != null ? (byte*)mask.GetPixels() : null;
            var coverStride = mask?.RowBytes ?? 0;
            var ownAlpha = picture.HasAlpha ? sourceBands - 1 : -1;
            // 1 band repeats its only channel
            int g = sourceBands >= 3 ? 1 : 0, b = sourceBands >= 3 ? 2 : 0;

            void Row(int y)
            {
                var from = source + (nint)y * width * sourceBands;
                var to = target + (nint)y * width * bands;
                var coverRow = cover != null ? cover + (nint)y * coverStride : null;
                for (var x = 0; x < width; x++, from += sourceBands, to += bands)
                {
                    uint a = coverRow != null ? coverRow[x] : from[ownAlpha];
                    if (a == 255)
                    {
                        to[0] = from[0];
                        if (colours == 3) { to[1] = from[g]; to[2] = from[b]; }
                        if (alpha) to[colours] = 255;
                    }
                    else if (a == 0)
                    {
                        to[0] = background.R;
                        if (colours == 3) { to[1] = background.G; to[2] = background.B; }
                        if (alpha) to[colours] = background.A;
                    }
                    else
                    {
                        // "over": the weights of the two colours, in units of 1/255 of a level, add up to the opacity of the result
                        uint front = a * 255, back = background.A * (255 - a), both = front + back;
                        to[0] = (byte)((from[0] * front + background.R * back + both / 2) / both);
                        if (colours == 3)
                        {
                            to[1] = (byte)((from[g] * front + background.G * back + both / 2) / both);
                            to[2] = (byte)((from[b] * front + background.B * back + both / 2) / both);
                        }
                        if (alpha) to[colours] = (byte)((both + 127) / 255);
                    }
                }
            }

            ForRows(height, parallel && (long)width * height >= ParallelPixels, Row);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static void ForRows(int height, bool parallel, Action<int> row)
    {
        var token = Guard.Cancellation;
        if (parallel) Parallel.For(0, height, new ParallelOptions { CancellationToken = token }, row);
        else
            for (var y = 0; y < height; y++) { token.ThrowIfCancellationRequested(); row(y); }
    }

    private static bool IsGrey(ImageColor color) => color.R == color.G && color.G == color.B;

    /// <summary>The colour of the top left pixel; transparent when it is no more opaque than <paramref name="threshold"/>.</summary>
    private static ImageColor TopLeft(PixelBuffer picture, int threshold)
    {
        var p = picture.Pointer;
        var opacity = picture.HasAlpha ? p[picture.Bands - 1] : (byte)255;
        if (opacity < 255 && opacity <= threshold) return ImageColor.Transparent;
        return picture.Bands >= 3 ? new ImageColor(p[0], p[1], p[2], opacity) : new ImageColor(p[0], p[0], p[0], opacity);
    }

    /// <summary>
    /// The smallest box with every pixel that is not <paramref name="border"/>, or null when there is none. A large picture is
    /// first searched on a small copy, where dust and noise of a few pixels average out, and the box found there is then
    /// tightened on the picture itself: a speck in the border does not keep all of it.
    /// </summary>
    internal static Box? FindContent(PixelBuffer picture, ImageColor border, int threshold, bool parallel)
    {
        var whole = new Box(0, 0, picture.Width, picture.Height);
        if (picture.LongSide <= TrimPreviewSide) return Scan(picture, whole, border, threshold);

        Box rough;
        using (var preview = SimdResizer.FitDown(picture, TrimPreviewSide, parallel))
        {
            if (Scan(preview, new Box(0, 0, preview.Width, preview.Height), border, threshold) is not { } found) return null;
            // outwards by a pixel of the copy
            double scaleX = (double)picture.Width / preview.Width, scaleY = (double)picture.Height / preview.Height;
            var left = Math.Max(0, (int)Math.Floor((found.X - 1) * scaleX));
            var top = Math.Max(0, (int)Math.Floor((found.Y - 1) * scaleY));
            var right = Math.Min(picture.Width, (int)Math.Ceiling((found.X + found.Width + 1) * scaleX));
            var bottom = Math.Min(picture.Height, (int)Math.Ceiling((found.Y + found.Height + 1) * scaleY));
            rough = new Box(left, top, right - left, bottom - top);
        }
        return Scan(picture, rough, border, threshold) ?? rough;
    }

    /// <summary>The box of the content inside <paramref name="area"/>; a pixel with only border around it is noise.</summary>
    private static Box? Scan(PixelBuffer picture, Box area, ImageColor border, int threshold)
    {
        var bands = picture.Bands;
        var colours = bands >= 3 ? 3 : 1;
        var alpha = picture.HasAlpha;
        var pixels = picture.Pointer;
        var rowBytes = (nint)picture.RowBytes;
        int width = picture.Width, height = picture.Height;

        bool Differs(int x, int y)
        {
            var p = pixels + y * rowBytes + (nint)x * bands;
            var opacity = alpha ? p[bands - 1] : 255;
            if (border.A == 0) return opacity > threshold;
            var distance = Math.Abs(p[0] - border.R);
            if (colours == 3) distance = Math.Max(distance, Math.Max(Math.Abs(p[1] - border.G), Math.Abs(p[2] - border.B)));
            else distance = Math.Max(distance, Math.Max(Math.Abs(p[0] - border.G), Math.Abs(p[0] - border.B)));
            // as if the picture lay on the border colour
            return distance * opacity > threshold * 255;
        }

        bool Content(int x, int y)
        {
            if (!Differs(x, y)) return false;
            for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
                for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
                    if ((nx != x || ny != y) && Differs(nx, ny)) return true;
            return false;
        }

        // each row is only searched where it could still widen the box; a row that does not is searched between the sides
        // found so far, because it may still make the box taller
        int endX = area.X + area.Width, left = endX, right = area.X - 1, top = -1, bottom = -1;
        for (var y = area.Y; y < area.Y + area.Height; y++)
        {
            if ((y & 63) == 0) Guard.Check();
            int x = area.X, last = endX - 1;
            while (x < left && !Content(x, y)) x++;
            while (last > right && !Content(last, y)) last--;
            var inside = left;
            if (x == left && last == right)
                while (inside <= right && !Content(inside, y)) inside++;
            if (x == left && last == right && inside > right) continue;
            left = x;
            right = last;
            if (top < 0) top = y;
            bottom = y;
        }
        return top < 0 ? null : new Box(left, top, right - left + 1, bottom - top + 1);
    }

    /// <summary>
    /// The picture centred in a frame of <paramref name="frameColor"/> (the margin), itself centred in a canvas of
    /// <paramref name="canvasColor"/> (the padding). The same buffer when both are its own size.
    /// </summary>
    internal static PixelBuffer Place(
        PixelBuffer picture, int frameWidth, int frameHeight, ImageColor frameColor, int canvasWidth, int canvasHeight, ImageColor canvasColor)
    {
        var framed = frameWidth > picture.Width || frameHeight > picture.Height;
        var padded = canvasWidth > frameWidth || canvasHeight > frameHeight;
        if (!framed && !padded) return picture;

        var grey = picture.Bands < 3 && (!framed || IsGrey(frameColor)) && (!padded || IsGrey(canvasColor));
        var alpha = picture.HasAlpha || (framed && frameColor.A < 255) || (padded && canvasColor.A < 255);
        var colours = grey ? 1 : 3;
        var bands = colours + (alpha ? 1 : 0);
        int frameX = (canvasWidth - frameWidth) / 2, frameY = (canvasHeight - frameHeight) / 2;
        int left = frameX + (frameWidth - picture.Width) / 2, top = frameY + (frameHeight - picture.Height) / 2;

        var canvas = PixelBuffer.Allocate(canvasWidth, canvasHeight, bands, picture.Bands >= 3 || grey ? picture.IccProfile : null);
        try
        {
            // one row of padding and one through the frame, copied to every row like them
            var paddingRow = new byte[canvas.RowBytes];
            Fill(paddingRow, 0, canvasWidth, canvasColor);
            var frameRow = (byte[])paddingRow.Clone();
            Fill(frameRow, frameX, frameWidth, frameColor);
            for (var y = 0; y < canvasHeight; y++)
            {
                if ((y & 63) == 0) Guard.Check();
                var row = canvas.RowSpan(y);
                (y >= frameY && y < frameY + frameHeight ? frameRow : paddingRow).AsSpan().CopyTo(row);
                if (y >= top && y < top + picture.Height) CopyRow(picture.RowSpan(y - top), row.Slice(left * bands, picture.Width * bands));
            }
            return canvas;
        }
        catch
        {
            canvas.Dispose();
            throw;
        }

        void Fill(byte[] row, int from, int count, ImageColor color)
        {
            for (int x = from, at = from * bands; x < from + count; x++, at += bands)
            {
                row[at] = color.R;
                if (colours == 3) { row[at + 1] = color.G; row[at + 2] = color.B; }
                if (alpha) row[at + colours] = color.A;
            }
        }

        void CopyRow(ReadOnlySpan<byte> from, Span<byte> to)
        {
            var sourceBands = picture.Bands;
            if (sourceBands == bands) { from.CopyTo(to); return; }
            var spread = sourceBands < 3 ? 0 : 1;
            for (int i = 0, o = 0; o < to.Length; i += sourceBands, o += bands)
            {
                to[o] = from[i];
                if (colours == 3) { to[o + 1] = from[i + spread]; to[o + 2] = from[i + 2 * spread]; }
                if (alpha) to[o + colours] = picture.HasAlpha ? from[i + sourceBands - 1] : (byte)255;
            }
        }
    }
}
