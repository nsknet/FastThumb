namespace FastThumb.Images;

/// <summary>
/// Lazy process-wide libvips configuration. Kept separate from <see cref="Thumbnailer"/> so pure-C# paths
/// (such as <see cref="FastTiffDecoder"/> + <see cref="ParallelPngEncoder"/>) never pay the cold-start cost
/// of loading <c>libvips</c> when libvips is not needed.
/// </summary>
internal static class VipsInit
{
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
}
