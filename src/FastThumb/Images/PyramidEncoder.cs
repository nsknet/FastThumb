using System.Buffers;
using FastThumb.Scene;

namespace FastThumb.Images;

/// <summary>
/// Pyramid resize-and-encode scheduler: builds a downscale tree so smaller Fit targets resize from an intermediate
/// at least 2x their long side instead of re-scanning the full-size master, encodes each unique target once,
/// and disposes intermediate <see cref="PixelBuffer"/> instances deterministically as each subtree completes.
/// </summary>
internal static class PyramidEncoder
{
    public readonly record struct TargetKey(TargetKind Kind, int Width, int Height)
    {
        public static TargetKey Source => new(TargetKind.Source, 0, 0);
        public static TargetKey Fit(int w, int h) => new(TargetKind.Fit, w, h);
        public static TargetKey Cover(int w, int h) => new(TargetKind.Cover, w, h);
    }

    public enum TargetKind : byte
    {
        Source,
        Fit,
        Cover,
    }

    private sealed class PyramidNode(TargetKey target)
    {
        public TargetKey Target { get; } = target;
        public int KeyIndex { get; set; } = -1;
        public bool MakePlaceholder { get; set; }
        public List<int> Children { get; } = [];
    }

    private readonly record struct Encoded(byte[]? Data, IMemoryOwner<byte>? Owner, int Width, int Height, ThumbnailFormat Format)
    {
        public void DisposeOwner() => Owner?.Dispose();
    }

    private const int PlaceholderSide = 100;

    public static ThumbnailPlaceholder? Encode(
        PixelBuffer source,
        List<(int? Size, TargetKey Key)> wanted,
        SimdResizer.CropMode crop,
        List<Thumbnail> images,
        ThumbnailOptions options,
        bool wantPlaceholder,
        bool isPicture) =>
        EncodeCore(source, wanted, crop, images, ownedEntries: null, owners: null, options, wantPlaceholder, isPicture);

    public readonly record struct OwnedEntry(int? MaxDimension, int Width, int Height, ThumbnailFormat Format, ReadOnlyMemory<byte> Data);

    public static ThumbnailPlaceholder? EncodeOwned(
        PixelBuffer source,
        List<(int? Size, TargetKey Key)> wanted,
        SimdResizer.CropMode crop,
        List<OwnedEntry> ownedEntries,
        List<IMemoryOwner<byte>> owners,
        ThumbnailOptions options,
        bool wantPlaceholder,
        bool isPicture) =>
        EncodeCore(source, wanted, crop, images: null, ownedEntries, owners, options, wantPlaceholder, isPicture);

    private static ThumbnailPlaceholder? EncodeCore(
        PixelBuffer source,
        List<(int? Size, TargetKey Key)> wanted,
        SimdResizer.CropMode crop,
        List<Thumbnail>? images,
        List<OwnedEntry>? ownedEntries,
        List<IMemoryOwner<byte>>? owners,
        ThumbnailOptions options,
        bool wantPlaceholder,
        bool isPicture)
    {
        var useOwned = ownedEntries != null;
        if (wanted.Count == 0)
            return wantPlaceholder ? MakePlaceholder(source, options.EncodeInParallel) : null;

        var keys = new List<TargetKey>(wanted.Count);
        foreach (var (_, key) in wanted)
            if (!keys.Contains(key)) keys.Add(key);

        var nodes = new List<PyramidNode>(keys.Count + 1) { new(TargetKey.Source) };
        var fitNodes = new List<(int Index, int Width, int Height)>();
        var coverNodes = new List<int>();

        for (var keyIdx = 0; keyIdx < keys.Count; keyIdx++)
        {
            var key = keys[keyIdx];
            switch (key.Kind)
            {
                case TargetKind.Source:
                    nodes[0].KeyIndex = keyIdx;
                    break;
                case TargetKind.Fit:
                    var fIdx = nodes.Count;
                    nodes.Add(new PyramidNode(key) { KeyIndex = keyIdx });
                    fitNodes.Add((fIdx, key.Width, key.Height));
                    break;
                case TargetKind.Cover:
                    var cIdx = nodes.Count;
                    nodes.Add(new PyramidNode(key) { KeyIndex = keyIdx });
                    coverNodes.Add(cIdx);
                    break;
            }
        }

        // Largest Fit targets first so smaller Fit targets can select the smallest ancestor >= 2x their long side.
        fitNodes.Sort((a, b) => Math.Max(b.Width, b.Height).CompareTo(Math.Max(a.Width, a.Height)));
        var placed = new List<(int Index, int Width, int Height)>(fitNodes.Count);
        foreach (var (idx, w, h) in fitNodes)
        {
            var longSide = Math.Max(w, h);
            var parent = 0;
            var parentLong = source.LongSide;
            foreach (var (candIdx, cw, ch) in placed)
            {
                var candLong = Math.Max(cw, ch);
                if (candLong >= longSide * 2L && cw >= w && ch >= h && candLong < parentLong)
                {
                    parent = candIdx;
                    parentLong = candLong;
                }
            }
            nodes[parent].Children.Add(idx);
            placed.Add((idx, w, h));
        }
        foreach (var idx in coverNodes)
            nodes[0].Children.Add(idx);

        if (wantPlaceholder)
        {
            // Reuse an exact direct-from-source <=100px Fit node if present; otherwise compute from source so the
            // placeholder bytes are identical whether or not Images are also requested.
            var best = 0;
            foreach (var childIdx in nodes[0].Children)
            {
                var t = nodes[childIdx].Target;
                if (t.Kind == TargetKind.Fit && Math.Max(t.Width, t.Height) == PlaceholderSide)
                {
                    best = childIdx;
                    break;
                }
            }
            nodes[best].MakePlaceholder = true;
        }

        var encodedSlots = new Encoded[keys.Count];
        ThumbnailPlaceholder? placeholder = null;
        var resolvedFilter = ParallelPngEncoder.ResolveFilter(options.PngFilter, isPicture);
        var parallel = options.EncodeInParallel;
        var cancellation = Guard.Cancellation;

        void EvalNode(PixelBuffer pixels, int nodeIdx)
        {
            var prevToken = Guard.Cancellation;
            Guard.Cancellation = cancellation;
            try
            {
                Guard.Check();
                var node = nodes[nodeIdx];
                var hasSelf = node.KeyIndex >= 0 || node.MakePlaceholder;
                var hasChildren = node.Children.Count > 0;

                void RunSelf()
                {
                    var prev = Guard.Cancellation;
                    Guard.Cancellation = cancellation;
                    try
                    {
                        Guard.Check();
                        if (node.KeyIndex >= 0)
                            encodedSlots[node.KeyIndex] = Save(pixels, options, resolvedFilter, parallel, useOwned);
                        if (node.MakePlaceholder)
                            Volatile.Write(ref placeholder, MakePlaceholder(pixels, parallel));
                    }
                    finally { Guard.Cancellation = prev; }
                }

                void RunChild(int childIdx, bool childParallel)
                {
                    var prev = Guard.Cancellation;
                    Guard.Cancellation = cancellation;
                    try
                    {
                        var child = nodes[childIdx];
                        using var resized = child.Target.Kind == TargetKind.Fit
                            ? SimdResizer.Resize(pixels, child.Target.Width, child.Target.Height, childParallel)
                            : SimdResizer.Cover(pixels, child.Target.Width, child.Target.Height, crop, childParallel);
                        EvalNode(resized, childIdx);
                    }
                    finally { Guard.Cancellation = prev; }
                }

                void RunChildren()
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!parallel || node.Children.Count <= 1)
                    {
                        foreach (var c in node.Children) RunChild(c, parallel);
                    }
                    else
                    {
                        // Avoid triple-nested ThreadPool spinning on tiny targets while keeping large resizes parallel.
                        var srcPixels = (long)pixels.Width * pixels.Height;
                        Parallel.For(0, node.Children.Count, new ParallelOptions { CancellationToken = cancellation }, i =>
                        {
                            var childIdx = node.Children[i];
                            var t = nodes[childIdx].Target;
                            var bigWork = srcPixels >= 2_500_000 && (long)t.Width * t.Height >= 400_000;
                            RunChild(childIdx, bigWork);
                        });
                    }
                }

                // When the current node is very large (>= 20 MB raw pixels, e.g. 9-25 MP photos), RunSelf already
                // saturates CPU cores via 16-stripe PNG encoding; running RunSelf and RunChildren sequentially avoids
                // holding two giant buffers + two stripe sets alive simultaneously (~150-300 MB less Peak RAM at x8).
                if (parallel && hasSelf && hasChildren && pixels.ByteLength < 20 * 1024 * 1024)
                {
                    // Without the token: Parallel.Invoke throws an InvalidOperationException when it is cancelled between
                    // making its first task and running it, and does not wait for the other one, which would go on
                    // reading pixels that the caller frees. Both look at the token themselves.
                    Parallel.Invoke(RunSelf, RunChildren);
                }
                else
                {
                    if (hasSelf) RunSelf();
                    if (hasChildren) RunChildren();
                }
            }
            finally { Guard.Cancellation = prevToken; }
        }

        try
        {
            EvalNode(source, 0);
        }
        catch
        {
            for (var i = 0; i < encodedSlots.Length; i++)
                encodedSlots[i].DisposeOwner();
            throw;
        }

        if (useOwned)
        {
            for (var i = 0; i < encodedSlots.Length; i++)
                if (encodedSlots[i].Owner is { } o) owners!.Add(o);
            foreach (var (size, key) in wanted)
            {
                var index = keys.IndexOf(key);
                var encoded = encodedSlots[index];
                var mem = encoded.Owner != null ? (ReadOnlyMemory<byte>)encoded.Owner.Memory : encoded.Data!;
                ownedEntries!.Add(new OwnedEntry(size, encoded.Width, encoded.Height, encoded.Format, mem));
            }
        }
        else
        {
            foreach (var (size, key) in wanted)
            {
                var index = keys.IndexOf(key);
                var encoded = encodedSlots[index];
                images!.Add(new Thumbnail(size, encoded.Width, encoded.Height, encoded.Format, encoded.Data!));
            }
        }

        return placeholder;
    }

    private static Encoded Save(PixelBuffer picture, ThumbnailOptions options, PngFilter resolvedFilter, bool parallel, bool useOwned)
    {
        Guard.Check();
        var side = picture.LongSide;
        if (options.Format == ThumbnailFormat.WebP && side <= 16383)
        {
            VipsInit.Ensure();
            using var vips = picture.WrapNetVips();
            return new Encoded(VipsInit.RunWithKill(vips, () => vips.WebpsaveBuffer(q: options.Quality, effort: 2)), null, picture.Width, picture.Height, ThumbnailFormat.WebP);
        }
        if (options.Format == ThumbnailFormat.Jpeg && side <= 65500)
        {
            VipsInit.Ensure();
            using var vips = picture.WrapNetVips();
            if (!picture.HasAlpha)
                return new Encoded(VipsInit.RunWithKill(vips, () => vips.JpegsaveBuffer(q: options.Quality)), null, picture.Width, picture.Height, ThumbnailFormat.Jpeg);
            using var flat = vips.Flatten(background: [255]);
            return new Encoded(VipsInit.RunWithKill(flat, () => flat.JpegsaveBuffer(q: options.Quality), vips), null, picture.Width, picture.Height, ThumbnailFormat.Jpeg);
        }
#if NET8_0_OR_GREATER
        if (useOwned)
        {
            var owner = ParallelPngEncoder.EncodeOwned(picture, options.PngCompressionLevel, resolvedFilter, parallel);
            return new Encoded(null, owner, picture.Width, picture.Height, ThumbnailFormat.Png);
        }
        var png = ParallelPngEncoder.Encode(picture, options.PngCompressionLevel, resolvedFilter, parallel);
        return new Encoded(png, null, picture.Width, picture.Height, ThumbnailFormat.Png);
#else
        VipsInit.Ensure();
        using var vipsPng = picture.WrapNetVips(attachIcc: true);
        var vipsFilter = resolvedFilter == PngFilter.Up ? NetVips.Enums.ForeignPngFilter.Up : NetVips.Enums.ForeignPngFilter.None;
        return new Encoded(VipsInit.RunWithKill(vipsPng, () => vipsPng.PngsaveBuffer(compression: options.PngCompressionLevel, filter: vipsFilter)), null, picture.Width, picture.Height, ThumbnailFormat.Png);
#endif
    }

    public static ThumbnailPlaceholder MakePlaceholder(PixelBuffer picture, bool parallel)
    {
        Guard.Check();
        if (picture.LongSide <= PlaceholderSide)
            return EncodeThumbHash(picture);
        using var small = SimdResizer.FitDown(picture, PlaceholderSide, parallel);
        return EncodeThumbHash(small);
    }

    private static ThumbnailPlaceholder EncodeThumbHash(PixelBuffer small)
    {
        var byteLen = small.Width * small.Height * 4;
        var buf = ArrayPool<byte>.Shared.Rent(byteLen);
        try
        {
            small.CopyToRgba(buf.AsSpan(0, byteLen));
            return ThumbHash.Encode(small.Width, small.Height, buf.AsSpan(0, byteLen));
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}
