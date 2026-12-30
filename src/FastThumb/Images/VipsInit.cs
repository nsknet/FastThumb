namespace FastThumb.Images;

/// <summary>
/// Lazy process-wide libvips configuration and shared safety helpers (band/byte limits and cancellation kill wiring).
/// Kept separate from <see cref="Thumbnailer"/> so pure-C# paths (such as <see cref="FastTiffDecoder"/> +
/// <see cref="ParallelPngEncoder"/>) never pay the cold-start cost of loading <c>libvips</c> when libvips is not needed.
/// </summary>
internal static class VipsInit
{
    /// <summary>Maximum number of bands accepted from untrusted images (RGBA/CMYK+alpha fit easily; rejects 1000-band TIFF bombs).</summary>
    public const int MaxBands = 16;

    static VipsInit()
    {
        // libvips keeps the last 100 operations and their pixels for reuse. Every file here is different, so the cache
        // never hits and only holds old images in memory: it is turned off (process-wide, for this libvips).
        NetVips.Cache.Max = 0;
        // libvips splits every operation over a pool of one thread per core. The sizes of one input already run side by side
        // and so do the inputs of a service: the pool only adds hand-over and idle spinning. VIPS_CONCURRENCY still decides.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VIPS_CONCURRENCY"))) NetVips.NetVips.Concurrency = 1;
        // Loaders libvips itself marks as unfit for untrusted input are refused; SVG stays (reads a buffer with no base URI).
        NetVips.NetVips.BlockUntrusted = true;
        NetVips.Operation.Block("VipsForeignLoadSvg", false);
    }

    public static void Ensure() { }

    public static int BytesPerSample(NetVips.Enums.BandFormat format) => format switch
    {
        NetVips.Enums.BandFormat.Uchar or NetVips.Enums.BandFormat.Char => 1,
        NetVips.Enums.BandFormat.Ushort or NetVips.Enums.BandFormat.Short => 2,
        NetVips.Enums.BandFormat.Double or NetVips.Enums.BandFormat.Complex => 8,
        NetVips.Enums.BandFormat.Dpcomplex => 16,
        _ => 4,
    };

    /// <summary>Rejects images with excessive bands or decoded byte footprint before libvips materialises or spills them.</summary>
    public static void CheckBandsAndBytes(NetVips.Image image, long maxPixels)
    {
        if (image.Bands <= 0 || image.Bands > MaxBands)
            throw new ResourceLimitExceededException($"The image has {image.Bands} bands, more than {MaxBands} supported.");
        var bps = BytesPerSample(image.Format);
        var maxBytes = Math.Min(2L << 30, Math.Max(maxPixels * 8L, 256L << 20));
        var perPixel = (long)image.Bands * bps;
        if (image.Width > 0 && image.Height > 0 && (long)image.Width * image.Height > maxBytes / perPixel)
            throw new ResourceLimitExceededException($"The image requires too much decoded memory ({image.Width} x {image.Height} px, {image.Bands} bands).");
    }

    /// <summary>Runs a libvips read or save operation with <c>SetKill(true)</c> wired to cancellation.</summary>
    public static T RunWithKill<T>(NetVips.Image primary, Func<T> work, NetVips.Image? secondary = null, CancellationToken cancellation = default)
    {
        var token = cancellation.CanBeCanceled ? cancellation : Guard.Cancellation;
        token.ThrowIfCancellationRequested();
        if (!token.CanBeCanceled) return work();
        try { primary.SetProgress(true); } catch (NetVips.VipsException) { }
        if (secondary != null && !ReferenceEquals(secondary, primary))
        {
            try { secondary.SetProgress(true); } catch (NetVips.VipsException) { }
        }
        using var reg = token.Register(() =>
        {
            try { primary.SetKill(true); }
            catch (Exception e) when (e is NetVips.VipsException or ObjectDisposedException) { }
            if (secondary != null && !ReferenceEquals(secondary, primary))
            {
                try { secondary.SetKill(true); }
                catch (Exception e) when (e is NetVips.VipsException or ObjectDisposedException) { }
            }
        });
        try { return work(); }
        catch (NetVips.VipsException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }
}
