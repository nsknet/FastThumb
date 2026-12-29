namespace FastThumb;

/// <summary>What <see cref="ImageConverter"/> writes.</summary>
public enum ImageFormat
{
    /// <summary>Lossless PNG, with transparency.</summary>
    Png,
    /// <summary>Baseline JPEG. No transparency; at most 65500 px a side.</summary>
    Jpeg,
    /// <summary>Lossy WebP, with transparency; at most 16383 px a side.</summary>
    WebP,
    /// <summary>TIFF, LZW-compressed, with transparency.</summary>
    Tiff,
    /// <summary>GIF: at most 256 colours, and a pixel is either opaque or transparent; at most 65535 px a side.</summary>
    Gif,
    /// <summary>Uncompressed 24-bit BMP. No transparency.</summary>
    Bmp,
    /// <summary>Uncompressed TGA, 24-bit, or 32-bit with transparency; at most 65535 px a side.</summary>
    Tga,
}

/// <summary>An sRGB colour with an opacity.</summary>
/// <param name="R">Red.</param>
/// <param name="G">Green.</param>
/// <param name="B">Blue.</param>
/// <param name="A">Opacity: 0 is transparent, 255 (the default) opaque.</param>
public readonly record struct ImageColor(byte R, byte G, byte B, byte A = 255)
{
    /// <summary>Opaque white.</summary>
    public static ImageColor White { get; } = new(255, 255, 255);

    /// <summary>Opaque black.</summary>
    public static ImageColor Black { get; } = new(0, 0, 0);

    /// <summary>Fully transparent.</summary>
    public static ImageColor Transparent { get; } = new(0, 0, 0, 0);
}

/// <summary>How <see cref="ImageConvertOptions.Trim"/> cuts the empty border of a picture.</summary>
public sealed record TrimOptions
{
    /// <summary>
    /// The colour of the border, or null for <see cref="ImageConvertOptions.Background"/> and, without one, the colour of the
    /// top left pixel. Transparent pixels always count as border.
    /// </summary>
    public ImageColor? Color { get; init; }

    /// <summary>How far a channel may be from <see cref="Color"/> and still be border, 0 (exactly that colour) to 1. Default 0.08.</summary>
    public double Tolerance { get; init; } = 0.08;

    /// <summary>
    /// Border left on every side, in pixels of the source (it is scaled with the picture), 0 to 65500. It is filled with the
    /// border colour, so it may be wider than the border that was there. Default 0.
    /// </summary>
    public int Margin { get; init; }
}

/// <summary>
/// Options for <see cref="ImageConverter"/>. The steps always run in this order: clipping path, background, trim, resize,
/// pad, encode. Immutable: derive variants with <c>with</c>.
/// </summary>
public sealed record ImageConvertOptions
{
    /// <summary>The default options: the picture at its own size, as PNG.</summary>
    public static ImageConvertOptions Default { get; } = new();

    /// <summary>Largest width of the picture, 1 to 65500 px, or null for no limit. The aspect ratio is kept.</summary>
    public int? MaxWidth { get; init; }

    /// <summary>Largest height of the picture, 1 to 65500 px, or null for no limit. The aspect ratio is kept.</summary>
    public int? MaxHeight { get; init; }

    /// <summary>
    /// Enlarge a picture smaller than <see cref="MaxWidth"/> x <see cref="MaxHeight"/> until it touches the box. Default false.
    /// </summary>
    public bool AllowEnlarge { get; init; }

    /// <summary>
    /// Cut the picture out along its Photoshop clipping path (TIFF, JPEG and PSD), which then replaces any transparency it had.
    /// A picture without one is left as it is: <see cref="ConvertedImage.Clipped"/> tells. Default false.
    /// </summary>
    public bool ApplyClippingPath { get; init; }

    /// <summary>
    /// Colour laid under the transparent parts, or null to keep them transparent. A format without transparency
    /// (JPEG, BMP) gets white where this leaves any.
    /// </summary>
    public ImageColor? Background { get; init; }

    /// <summary>Cut the empty border of the picture, or null to keep it. A picture that is all border is kept whole.</summary>
    public TrimOptions? Trim { get; init; }

    /// <summary>Centre the picture on a square whose side is the longer side of the picture. Default false.</summary>
    public bool PadToSquare { get; init; }

    /// <summary>
    /// Colour of what <see cref="PadToSquare"/> adds, or null for <see cref="Background"/> and, without one, transparent
    /// (white in a format without transparency).
    /// </summary>
    public ImageColor? PadColor { get; init; }

    /// <summary>What to write. Default: <see cref="ImageFormat.Png"/>.</summary>
    public ImageFormat Format { get; init; } = ImageFormat.Png;

    /// <summary>JPEG and WebP quality, 1 to 100. Default 80.</summary>
    public int Quality { get; init; } = 80;

    /// <summary>zlib level for PNG, 0 to 9. Default 3.</summary>
    public int PngCompressionLevel { get; init; } = 3;

    /// <summary>
    /// Print resolution written into a PNG, JPEG, TIFF or BMP, 1 to 9600 DPI; the other formats have no field for it. It does
    /// not change the pixels. Default 72.
    /// </summary>
    public double Dpi { get; init; } = 72;

    /// <summary>
    /// Use several threads for one picture. A service that already converts many pictures at once can turn it off. Default true.
    /// </summary>
    public bool EncodeInParallel { get; init; } = true;

    /// <summary>
    /// Limits applied to untrusted input. <see cref="ResourceLimits.MaxPixels"/> also bounds the picture that is written, and
    /// <see cref="ResourceLimits.MaxIccProfileBytes"/> = 0 writes no colour profile.
    /// </summary>
    public ResourceLimits Limits { get; init; } = ResourceLimits.Default;

    /// <summary>Throws <see cref="ArgumentException"/> if a value is out of range.</summary>
    public void Validate()
    {
        if (Limits is null) throw new ArgumentException("Limits must not be null.", nameof(Limits));
        if (MaxWidth is < 1 or > 65500) throw new ArgumentException("MaxWidth must be between 1 and 65500 px.", nameof(MaxWidth));
        if (MaxHeight is < 1 or > 65500) throw new ArgumentException("MaxHeight must be between 1 and 65500 px.", nameof(MaxHeight));
        if (Trim is { } trim)
        {
            if (!(trim.Tolerance is >= 0 and <= 1)) throw new ArgumentException("The trim tolerance must be between 0 and 1.", nameof(Trim));
            if (trim.Margin is < 0 or > 65500) throw new ArgumentException("The trim margin must be between 0 and 65500 px.", nameof(Trim));
        }
        if (!Enum.IsDefined(Format)) throw new ArgumentException("Unknown format.", nameof(Format));
        if (Quality is < 1 or > 100) throw new ArgumentException("Quality must be between 1 and 100.", nameof(Quality));
        if (PngCompressionLevel is < 0 or > 9) throw new ArgumentException("PNG compression level must be between 0 and 9.", nameof(PngCompressionLevel));
        if (!(Dpi is >= 1 and <= 9600)) throw new ArgumentException("Dpi must be between 1 and 9600.", nameof(Dpi));
        Limits.Validate();
    }
}
