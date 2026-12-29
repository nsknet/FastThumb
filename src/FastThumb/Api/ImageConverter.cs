using FastThumb.Images;

namespace FastThumb;

/// <summary>The picture <see cref="ImageConverter"/> wrote.</summary>
/// <param name="Data">The encoded picture.</param>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Format">The encoding: always the one asked for.</param>
/// <param name="Clipped">True when a Photoshop clipping path was found and applied.</param>
public sealed record ConvertedImage(byte[] Data, int Width, int Height, ImageFormat Format, bool Clipped);

/// <summary>
/// Converts one image file into another: cut out along its clipping path, laid on a background, trimmed, resized, padded and
/// encoded, decoding and resampling the picture once. Reads every image format <see cref="ThumbnailGenerator"/> reads
/// (<see cref="DocumentFormat.Image"/>), turns the picture upright by its EXIF orientation, and writes no metadata other than
/// the resolution and the colour profile. Thread-safe.
/// <code>
/// var print = ImageConverter.Convert(data, "photo.psd", new ImageConvertOptions
/// {
///     ApplyClippingPath = true, MaxWidth = 2000, MaxHeight = 2000, PadToSquare = true, Format = ImageFormat.Tiff, Dpi = 300,
/// });
/// </code>
/// </summary>
public static class ImageConverter
{
    /// <summary>Converts an image file held in memory.</summary>
    /// <param name="data">The whole file.</param>
    /// <param name="fileName">The file name or extension, if known. Only used for the formats without a signature (TGA).</param>
    /// <param name="options">What to do; null for <see cref="ImageConvertOptions.Default"/>.</param>
    /// <param name="cancellationToken">Stops the work between two steps, and within the longer ones.</param>
    /// <exception cref="ArgumentException">An option is out of range.</exception>
    /// <exception cref="UnsupportedFormatException">The input is not an image, or not one that can be read.</exception>
    /// <exception cref="InvalidDocumentException">The image is damaged.</exception>
    /// <exception cref="ResourceLimitExceededException">
    /// The input or the result exceeds a limit, or the result is larger than the format can hold.
    /// </exception>
    /// <exception cref="TimeoutException">The call took longer than <see cref="ResourceLimits.Timeout"/>.</exception>
    /// <exception cref="PlatformNotSupportedException">The system is neither Windows nor Linux.</exception>
    public static ConvertedImage Convert(
        ReadOnlyMemory<byte> data, string? fileName = null, ImageConvertOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= ImageConvertOptions.Default;
        options.Validate();
        if (data.Length > options.Limits.MaxInputBytes)
            throw new ResourceLimitExceededException($"The input is larger than {options.Limits.MaxInputBytes:N0} bytes (ResourceLimits.MaxInputBytes).");
        var array = ThumbnailGenerator.AsArray(data);
        var extension = ThumbnailGenerator.Extension(fileName);
        return ThumbnailGenerator.Run("convert", array.Length, () => ImageConversion.Run(array, extension, options), cancellationToken, options.Limits.Timeout);
    }
}
