using System.Buffers.Binary;
using NetVips;

namespace FastThumb.Images;

/// <summary>
/// One picture in each <see cref="ImageFormat"/>. BMP and TGA, which libvips does not write, are written here. The picture has no
/// alpha when the format has none: <see cref="ImageConversion"/> has flattened it.
/// </summary>
internal static class ImageEncoders
{
    private const double MillimetresAnInch = 25.4;

    public static byte[] Encode(PixelBuffer picture, ImageConvertOptions options)
    {
        switch (options.Format)
        {
            case ImageFormat.Bmp: return Bmp(picture, options.Dpi);
            case ImageFormat.Tga: return Tga(picture);
#if NET8_0_OR_GREATER
            case ImageFormat.Png: return ParallelPngEncoder.Encode(picture, options.PngCompressionLevel, PngFilter.Up, options.EncodeInParallel, options.Dpi);
#endif
        }

        VipsInit.Ensure();
        using var raw = picture.WrapNetVips(attachIcc: true);
        using var image = raw.Copy(xres: options.Dpi / MillimetresAnInch, yres: options.Dpi / MillimetresAnInch);
        return options.Format switch
        {
            ImageFormat.Jpeg => WithJfif(VipsInit.RunWithKill(image, () => image.JpegsaveBuffer(q: options.Quality, keep: Enums.ForeignKeep.Icc), raw), options.Dpi),
            ImageFormat.WebP => VipsInit.RunWithKill(image, () => image.WebpsaveBuffer(q: options.Quality, effort: 2, keep: Enums.ForeignKeep.Icc), raw),
            // horizontal differencing: a photo is about a third smaller with it, and every reader of LZW knows it
            ImageFormat.Tiff => VipsInit.RunWithKill(image, () => image.TiffsaveBuffer(compression: Enums.ForeignTiffCompression.Lzw, predictor: Enums.ForeignTiffPredictor.Horizontal,
                resunit: Enums.ForeignTiffResunit.Inch, keep: Enums.ForeignKeep.Icc), raw),
            ImageFormat.Gif => VipsInit.RunWithKill(image, () => image.GifsaveBuffer(keep: Enums.ForeignKeep.None), raw),
            _ => VipsInit.RunWithKill(image, () => image.PngsaveBuffer(compression: options.PngCompressionLevel, filter: Enums.ForeignPngFilter.Up, keep: Enums.ForeignKeep.Icc), raw),
        };
    }

    /// <summary>
    /// The JPEG with a JFIF header, where its resolution is. libvips writes none: it puts the resolution in EXIF, and only
    /// together with a dozen other fields.
    /// </summary>
    private static byte[] WithJfif(byte[] jpeg, double dpi)
    {
        ReadOnlySpan<byte> start = [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 2, 1, 0, 0, 0, 0, 0, 0];
        var file = new byte[start.Length + jpeg.Length - 2];
        start.CopyTo(file);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(14), (ushort)Math.Round(dpi));
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(16), (ushort)Math.Round(dpi));
        jpeg.AsSpan(2).CopyTo(file.AsSpan(start.Length));
        return file;
    }

    /// <summary>24-bit, uncompressed, bottom row first: what every reader takes.</summary>
    private static byte[] Bmp(PixelBuffer picture, double dpi)
    {
        const int headers = 14 + 40;
        var stride = (picture.Width * 3L + 3) & ~3L;
        var file = Allocate(headers + stride * picture.Height);
        var h = file.AsSpan(0, headers);
        h[0] = (byte)'B';
        h[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(h[2..], file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(h[10..], headers);
        BinaryPrimitives.WriteInt32LittleEndian(h[14..], 40);
        BinaryPrimitives.WriteInt32LittleEndian(h[18..], picture.Width);
        BinaryPrimitives.WriteInt32LittleEndian(h[22..], picture.Height);
        BinaryPrimitives.WriteInt16LittleEndian(h[26..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(h[28..], 24);
        BinaryPrimitives.WriteInt32LittleEndian(h[34..], file.Length - headers);
        var pixelsAMetre = (int)Math.Round(dpi / MillimetresAnInch * 1000);
        BinaryPrimitives.WriteInt32LittleEndian(h[38..], pixelsAMetre);
        BinaryPrimitives.WriteInt32LittleEndian(h[42..], pixelsAMetre);
        for (var y = 0; y < picture.Height; y++)
        {
            if ((y & 63) == 0) Guard.Check();
            Bgr(picture, y, file.AsSpan((int)(headers + (picture.Height - 1 - y) * stride), picture.Width * 3), 3);
        }
        return file;
    }

    /// <summary>True colour, uncompressed, top row first; 32 bits with the alpha as it is (not premultiplied).</summary>
    private static byte[] Tga(PixelBuffer picture)
    {
        const int header = 18;
        var bytes = picture.HasAlpha ? 4 : 3;
        var stride = picture.Width * bytes;
        var file = Allocate(header + (long)stride * picture.Height);
        file[2] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(12), (ushort)picture.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(14), (ushort)picture.Height);
        file[16] = (byte)(bytes * 8);
        file[17] = (byte)(0x20 | (bytes == 4 ? 8 : 0));      // top row first, and the number of alpha bits
        for (var y = 0; y < picture.Height; y++)
        {
            if ((y & 63) == 0) Guard.Check();
            Bgr(picture, y, file.AsSpan(header + y * stride, stride), bytes);
        }
        return file;
    }

    private static byte[] Allocate(long length) => length <= Array.MaxLength
        ? new byte[length]                                    // zeroed: the header fields and the row padding left alone below
        : throw new ResourceLimitExceededException("The result would be larger than 2 GiB.");

    /// <summary>One row as B, G, R and, for 4 bytes a pixel, A.</summary>
    private static void Bgr(PixelBuffer picture, int y, Span<byte> to, int bytes)
    {
        var from = picture.RowSpan(y);
        var bands = picture.Bands;
        int g = bands >= 3 ? 1 : 0, b = bands >= 3 ? 2 : 0;
        for (int i = 0, o = 0; o < to.Length; i += bands, o += bytes)
        {
            to[o] = from[i + b];
            to[o + 1] = from[i + g];
            to[o + 2] = from[i];
            if (bytes == 4) to[o + 3] = from[i + bands - 1];
        }
    }
}
