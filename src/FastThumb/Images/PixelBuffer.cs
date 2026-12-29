using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace FastThumb.Images;

/// <summary>
/// Unmanaged 8-bit interleaved pixel buffer (1 grey, 2 grey + alpha, 3 RGB, 4 RGBA, upright).
/// Kept off the .NET Large Object Heap so 9–25 MP images (36–100 MB) never trigger Gen2 GC and are returned
/// to the OS/allocator deterministically on <see cref="Dispose"/>.
/// </summary>
internal sealed unsafe class PixelBuffer : IDisposable
{
    private enum AllocKind : byte
    {
        Native,
        Vips,
    }

    private IntPtr _ptr;
    private readonly AllocKind _alloc;

    public int Width { get; }
    public int Height { get; }
    public int Bands { get; private set; }
    public int ByteLength { get; private set; }
    public byte[]? IccProfile { get; set; }

    /// <summary>
    /// The EXIF orientation (1 to 8) that was applied to make the picture upright; 1 when it was stored that way. What a file
    /// says in coordinates of its stored pixels, such as a clipping path, has to be turned the same way.
    /// </summary>
    public int Orientation { get; set; } = 1;

    public int RowBytes => Width * Bands;
    public int LongSide => Math.Max(Width, Height);
    public bool HasAlpha => Bands is 2 or 4;

    public byte* Pointer
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var ptr = _ptr;
            if (ptr == IntPtr.Zero) throw new ObjectDisposedException(nameof(PixelBuffer));
            return (byte*)ptr;
        }
    }

    private PixelBuffer(nint ptr, int byteLength, int width, int height, int bands, AllocKind alloc, byte[]? icc)
    {
        _ptr = ptr;
        ByteLength = byteLength;
        Width = width;
        Height = height;
        Bands = bands;
        _alloc = alloc;
        IccProfile = icc;
    }

    ~PixelBuffer() => Free();

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        var ptr = Interlocked.Exchange(ref _ptr, IntPtr.Zero);
        if (ptr == IntPtr.Zero) return;
        switch (_alloc)
        {
            case AllocKind.Native:
                NativeBuffers.Free((void*)ptr);
                break;
            case AllocKind.Vips:
                NetVips.NetVips.Free(ptr);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> AsSpan() => new(Pointer, ByteLength);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> RowSpan(int y) => new(Pointer + (nint)y * RowBytes, RowBytes);

    /// <summary>Allocates an unmanaged buffer for <paramref name="width"/> x <paramref name="height"/> x <paramref name="bands"/>.</summary>
    public static PixelBuffer Allocate(int width, int height, int bands, byte[]? icc = null, bool zeroed = false) =>
        AllocateWithSlack(width, height, bands, extraBytes: 0, icc, zeroed);

    /// <summary>
    /// Allocates an unmanaged pixel buffer with <paramref name="extraBytes"/> trailing slack (e.g. <c>+ height</c> bytes
    /// for in-place PNG inflate + unfilter without a second multi-megabyte allocation).
    /// </summary>
    public static PixelBuffer AllocateWithSlack(int width, int height, int bands, int extraBytes, byte[]? icc = null, bool zeroed = false)
    {
        if (width <= 0 || height <= 0 || bands is < 1 or > 4 || extraBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(width), $"Invalid pixel dimensions {width}x{height}x{bands}.");
        var total = (long)width * height * bands;
        var allocBytes = total + extraBytes;
        if (total > int.MaxValue || allocBytes > int.MaxValue)
            throw new ResourceLimitExceededException($"The image is {width} x {height} px ({bands} bands), more than this buffer can hold.");
        var len = (int)total;
        var mem = NativeBuffers.Alloc((nuint)allocBytes, zeroed);
        return new PixelBuffer((nint)mem, len, width, height, bands, AllocKind.Native, icc);
    }

    /// <summary>Creates an exact copy of this pixel buffer.</summary>
    public PixelBuffer Clone()
    {
        var copy = Allocate(Width, Height, Bands, IccProfile);
        Buffer.MemoryCopy(Pointer, copy.Pointer, copy.ByteLength, ByteLength);
        return copy;
    }

    /// <summary>
    /// Materializes a libvips image into an 8-bit 1..4 band unmanaged buffer, taking direct ownership of the pointer
    /// returned by <c>WriteToMemory</c> (zero extra copy, zero LOH allocation).
    /// </summary>
    public static PixelBuffer FromNetVips(NetVips.Image image, CancellationToken cancellation, bool readIcc = true, int maxIccBytes = IccProfiles.DefaultMaxBytes)
    {
        NetVips.Image? owned1 = null;
        NetVips.Image? owned2 = null;
        NetVips.Image? owned3 = null;
        try
        {
            var cur = image;
            var interp = cur.Interpretation;
            if (interp == NetVips.Enums.Interpretation.Grey16)
            {
                cur = owned1 = cur.Colourspace(NetVips.Enums.Interpretation.Bw);
            }
            else if (interp != NetVips.Enums.Interpretation.Srgb && interp != NetVips.Enums.Interpretation.Bw)
            {
                cur = owned1 = cur.Colourspace(NetVips.Enums.Interpretation.Srgb);
            }
            if (cur.Format != NetVips.Enums.BandFormat.Uchar)
                cur = owned2 = cur.Cast(NetVips.Enums.BandFormat.Uchar);
            if (cur.Bands > 4)
                cur = owned3 = cur.ExtractBand(0, n: 4);

            var w = cur.Width;
            var h = cur.Height;
            var bands = cur.Bands;
            // the profile of the file, if it still describes the pixels: a CMYK or Lab picture is RGB by now
            byte[]? icc = null;
            if (readIcc && maxIccBytes > 0 && image.GetTypeOf("icc-profile-data") != 0 && image.Get("icc-profile-data") is byte[] blob)
                icc = IccProfiles.Keep(blob, maxIccBytes, bands);
            var expected = (long)w * h * bands;
            if (expected <= 0 || expected > int.MaxValue)
                throw new ResourceLimitExceededException($"The image is {w} x {h} px ({bands} bands), more than this buffer can hold.");

            using var kill = cancellation.Register(() =>
            {
                try { cur.SetKill(true); image.SetKill(true); }
                catch (Exception e) when (e is NetVips.VipsException or ObjectDisposedException) { }
            });
            nint mem;
            ulong size;
            try { mem = cur.WriteToMemory(out size); }
            catch (NetVips.VipsException) when (cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellation);
            }
            if (mem == 0 || size < (ulong)expected)
            {
                if (mem != 0) NetVips.NetVips.Free(mem);
                throw new InvalidDataException("libvips returned an empty pixel buffer.");
            }
            return new PixelBuffer(mem, (int)expected, w, h, bands, AllocKind.Vips, icc);
        }
        finally
        {
            owned3?.Dispose();
            owned2?.Dispose();
            owned1?.Dispose();
        }
    }

    /// <summary>
    /// Converts a premultiplied or opaque BGRA8888 bitmap (rendered page / PDF) into a 3-band RGB <see cref="PixelBuffer"/>.
    /// </summary>
    public static PixelBuffer FromBgraOpaque(nint bgraPtr, int width, int height, bool parallel)
    {
        if (bgraPtr == 0) throw new InvalidDocumentException("Bitmap pixel buffer could not be allocated.");
        var dst = Allocate(width, height, 3);
        var srcBase = (byte*)bgraPtr;
        var dstBase = dst.Pointer;
        var totalPixels = width * height;
        if (parallel && totalPixels >= 262_144)
        {
            Parallel.For(0, height, y => ConvertBgraToRgb(srcBase + (nint)y * width * 4, dstBase + (nint)y * width * 3, width));
        }
        else
        {
            ConvertBgraToRgb(srcBase, dstBase, totalPixels);
        }
        return dst;
    }

    /// <summary>Copies interleaved 8-bit pixels from a managed array into a new unmanaged <see cref="PixelBuffer"/>.</summary>
    public static PixelBuffer FromManaged(byte[] pixels, int width, int height, int bands, byte[]? icc = null)
    {
        var buf = Allocate(width, height, bands, icc);
        fixed (byte* src = pixels)
            Buffer.MemoryCopy(src, buf.Pointer, buf.ByteLength, Math.Min(pixels.Length, buf.ByteLength));
        return buf;
    }

    /// <summary>
    /// Wraps this buffer in a zero-copy <see cref="NetVips.Image"/> (caller must keep this <see cref="PixelBuffer"/>
    /// alive for the lifetime of the returned image).
    /// </summary>
    public NetVips.Image WrapNetVips(bool attachIcc = false)
    {
        var raw = NetVips.Image.NewFromMemory((nint)Pointer, (ulong)ByteLength, Width, Height, Bands, NetVips.Enums.BandFormat.Uchar);
        // NewFromMemory already assigns Bw for 1-band and Srgb for 3-band images; skip redundant Copy() when ICC isn't attached.
        if (!attachIcc && Bands is 1 or 3)
            return raw;

        var interp = Bands >= 3 ? NetVips.Enums.Interpretation.Srgb : NetVips.Enums.Interpretation.Bw;
        var img = raw.Copy(interpretation: interp);
        raw.Dispose();
        if (attachIcc && IccProfile is { Length: > 0 } icc)
        {
            using var prev = img;
            img = prev.Mutate(m => m.Set(NetVips.GValue.BlobType, "icc-profile-data", icc));
        }
        return img;
    }

    /// <summary>
    /// Drops the alpha channel in-place when every alpha byte is 255 (opaque RGBA or grey + alpha, common in Photoshop
    /// TIFFs and PNGs). Avoids a second multi-megabyte allocation and page-fault storm under high concurrency.
    /// </summary>
    public PixelBuffer DropOpaqueAlpha(bool parallel)
    {
        if (Bands is not (2 or 4)) return this;
        var totalPixels = Width * Height;
        if (totalPixels == 0) return this;

        var src = Pointer;
        if (!IsAllOpaque(src, totalPixels, Bands, parallel))
            return this;

        var colourBands = Bands - 1;
        // Both StripRgbaToRgb (3*i + 16 <= 4*(i+4)) and StripGaToGrey (i + 16 <= 2*(i+16)) are strictly
        // left-to-right non-overlapping for dst == src, so compacting in-place requires zero extra memory.
        if (colourBands == 3) StripRgbaToRgb(src, src, totalPixels);
        else StripGaToGrey(src, src, totalPixels);

        Bands = colourBands;
        ByteLength = totalPixels * colourBands;
        return this;
    }

    /// <summary>
    /// Applies EXIF orientation (1..8). Disposes <c>this</c> and returns the oriented buffer when rotated/flipped.
    /// </summary>
    public PixelBuffer Orient(int orientation)
    {
        if (orientation is < 2 or > 8) return this;
        var w = Width;
        var h = Height;
        var b = Bands;
        var swap = orientation >= 5;
        var dw = swap ? h : w;
        var dh = swap ? w : h;
        var dst = Allocate(dw, dh, b, IccProfile);
        dst.Orientation = orientation;
        var srcPtr = Pointer;
        var dstPtr = dst.Pointer;

        if (orientation == 4)
        {
            var rowBytes = w * b;
            for (var y = 0; y < h; y++)
                Buffer.MemoryCopy(srcPtr + (nint)(h - 1 - y) * rowBytes, dstPtr + (nint)y * rowBytes, rowBytes, rowBytes);
        }
        else if (orientation is 2 or 3)
        {
            var rowBytes = w * b;
            for (var y = 0; y < h; y++)
            {
                var sy = orientation == 3 ? h - 1 - y : y;
                var sRow = srcPtr + (nint)sy * rowBytes;
                var dRow = dstPtr + (nint)y * rowBytes;
                for (var x = 0; x < w; x++)
                {
                    var sp = sRow + (w - 1 - x) * b;
                    var dp = dRow + x * b;
                    for (var c = 0; c < b; c++) dp[c] = sp[c];
                }
            }
        }
        else
        {
            // Cache-blocked 32x32 transpose for 90 / 270 degree rotations.
            const int tile = 32;
            for (var ty = 0; ty < dh; ty += tile)
            {
                var yEnd = Math.Min(ty + tile, dh);
                for (var tx = 0; tx < dw; tx += tile)
                {
                    var xEnd = Math.Min(tx + tile, dw);
                    for (var y = ty; y < yEnd; y++)
                    {
                        var sx = orientation <= 6 ? y : w - 1 - y;
                        var dstRow = (nint)y * dw;
                        if (b == 3)
                        {
                            for (var x = tx; x < xEnd; x++)
                            {
                                var sy = orientation is 5 or 8 ? x : h - 1 - x;
                                var sp = srcPtr + ((nint)sy * w + sx) * 3;
                                var dp = dstPtr + (dstRow + x) * 3;
                                dp[0] = sp[0];
                                dp[1] = sp[1];
                                dp[2] = sp[2];
                            }
                        }
                        else if (b == 4)
                        {
                            for (var x = tx; x < xEnd; x++)
                            {
                                var sy = orientation is 5 or 8 ? x : h - 1 - x;
                                *(uint*)(dstPtr + (dstRow + x) * 4) = *(uint*)(srcPtr + ((nint)sy * w + sx) * 4);
                            }
                        }
                        else if (b == 1)
                        {
                            for (var x = tx; x < xEnd; x++)
                            {
                                var sy = orientation is 5 or 8 ? x : h - 1 - x;
                                dstPtr[dstRow + x] = srcPtr[(nint)sy * w + sx];
                            }
                        }
                        else
                        {
                            for (var x = tx; x < xEnd; x++)
                            {
                                var sy = orientation is 5 or 8 ? x : h - 1 - x;
                                *(ushort*)(dstPtr + (dstRow + x) * 2) = *(ushort*)(srcPtr + ((nint)sy * w + sx) * 2);
                            }
                        }
                    }
                }
            }
        }

        Dispose();
        return dst;
    }

    /// <summary>Writes unpremultiplied RGBA into <paramref name="rgbaDst"/> (used for at most 100x100 ThumbHash).</summary>
    public void CopyToRgba(Span<byte> rgbaDst)
    {
        var n = Width * Height;
        var src = Pointer;
        fixed (byte* dst = rgbaDst)
        {
            switch (Bands)
            {
                case 4:
                    Buffer.MemoryCopy(src, dst, (long)n * 4, (long)n * 4);
                    break;
                case 3:
                    for (int i = 0, s = 0, d = 0; i < n; i++, s += 3, d += 4)
                    {
                        dst[d] = src[s];
                        dst[d + 1] = src[s + 1];
                        dst[d + 2] = src[s + 2];
                        dst[d + 3] = 255;
                    }
                    break;
                case 2:
                    for (int i = 0, s = 0, d = 0; i < n; i++, s += 2, d += 4)
                    {
                        var g = src[s];
                        dst[d] = g;
                        dst[d + 1] = g;
                        dst[d + 2] = g;
                        dst[d + 3] = src[s + 1];
                    }
                    break;
                default:
                    for (int i = 0, d = 0; i < n; i++, d += 4)
                    {
                        var g = src[i];
                        dst[d] = g;
                        dst[d + 1] = g;
                        dst[d + 2] = g;
                        dst[d + 3] = 255;
                    }
                    break;
            }
        }
    }

    private static bool IsAllOpaque(byte* src, int totalPixels, int bands, bool parallel)
    {
        const int blockPixels = 65536;
        var blocks = (totalPixels + blockPixels - 1) / blockPixels;
        if (!parallel || blocks < 2)
            return IsBlockOpaque(src, totalPixels, bands);

        var transparent = 0;
        Parallel.For(0, blocks, (b, state) =>
        {
            if (Volatile.Read(ref transparent) != 0)
            {
                state.Stop();
                return;
            }
            var start = b * blockPixels;
            var count = Math.Min(blockPixels, totalPixels - start);
            if (!IsBlockOpaque(src + (nint)start * bands, count, bands))
            {
                Volatile.Write(ref transparent, 1);
                state.Stop();
            }
        });
        return transparent == 0;
    }

    private static bool IsBlockOpaque(byte* p, int count, int bands)
    {
        var i = 0;
        if (bands == 4)
        {
#if NET8_0_OR_GREATER
            if (Avx512F.IsSupported && count >= 16)
            {
                var acc = Vector512<uint>.AllBitsSet;
                var mask = Vector512.Create(0xFF000000u);
                var end = count - 15;
                while (i < end)
                {
                    var chunkEnd = Math.Min(end, i + 4096);
                    for (; i < chunkEnd; i += 16)
                        acc &= Avx512F.LoadVector512((uint*)(p + (nint)i * 4));
                    if ((acc & mask) != mask) return false;
                }
            }
            if (Avx2.IsSupported && count - i >= 8)
            {
                var acc = Vector256<uint>.AllBitsSet;
                var mask = Vector256.Create(0xFF000000u);
                var end = count - 7;
                while (i < end)
                {
                    var chunkEnd = Math.Min(end, i + 4096);
                    for (; i < chunkEnd; i += 8)
                        acc &= Avx.LoadVector256((uint*)(p + (nint)i * 4));
                    if ((acc & mask) != mask) return false;
                }
            }
            else if (Vector128.IsHardwareAccelerated && count - i >= 4)
            {
                var acc = Vector128<uint>.AllBitsSet;
                var mask = Vector128.Create(0xFF000000u);
                var end = count - 3;
                while (i < end)
                {
                    var chunkEnd = Math.Min(end, i + 4096);
                    for (; i < chunkEnd; i += 4)
                        acc &= Vector128.Load((uint*)(p + (nint)i * 4));
                    if ((acc & mask) != mask) return false;
                }
            }
#endif
            ulong acc64 = ~0UL;
            const ulong mask64 = 0xFF000000FF000000UL;
            for (; i <= count - 2; i += 2)
                acc64 &= Unsafe.ReadUnaligned<ulong>(p + (nint)i * 4);
            if ((acc64 & mask64) != mask64) return false;
            for (; i < count; i++)
                if (p[(nint)i * 4 + 3] != 255) return false;
            return true;
        }
        else
        {
#if NET8_0_OR_GREATER
            if (Avx512BW.IsSupported && count >= 32)
            {
                var acc = Vector512<ushort>.AllBitsSet;
                var mask = Vector512.Create((ushort)0xFF00);
                var end = count - 31;
                while (i < end)
                {
                    var chunkEnd = Math.Min(end, i + 4096);
                    for (; i < chunkEnd; i += 32)
                        acc &= Avx512F.LoadVector512((ushort*)(p + (nint)i * 2));
                    if ((acc & mask) != mask) return false;
                }
            }
            if (Avx2.IsSupported && count - i >= 16)
            {
                var acc = Vector256<ushort>.AllBitsSet;
                var mask = Vector256.Create((ushort)0xFF00);
                var end = count - 15;
                while (i < end)
                {
                    var chunkEnd = Math.Min(end, i + 4096);
                    for (; i < chunkEnd; i += 16)
                        acc &= Avx.LoadVector256((ushort*)(p + (nint)i * 2));
                    if ((acc & mask) != mask) return false;
                }
            }
#endif
            ulong acc64 = ~0UL;
            const ulong mask64 = 0xFF00FF00FF00FF00UL;
            for (; i <= count - 4; i += 4)
                acc64 &= Unsafe.ReadUnaligned<ulong>(p + (nint)i * 2);
            if ((acc64 & mask64) != mask64) return false;
            for (; i < count; i++)
                if (p[(nint)i * 2 + 1] != 255) return false;
            return true;
        }
    }

    private static void StripRgbaToRgb(byte* src, byte* dst, int count)
    {
        var i = 0;
#if NET8_0_OR_GREATER
        if (Ssse3.IsSupported && count >= 6)
        {
            var shuf = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);
            // Writing 16 bytes at dst requires at least 16 bytes remaining in dst (6 pixels = 18 bytes).
            var limit = count - 5;
            for (; i < limit; i += 4)
            {
                var v = Sse2.LoadVector128(src + (nint)i * 4);
                var packed = Ssse3.Shuffle(v, shuf);
                Sse2.Store(dst + (nint)i * 3, packed);
            }
        }
#endif
        var sp = src + (nint)i * 4;
        var dp = dst + (nint)i * 3;
        for (; i < count; i++, sp += 4, dp += 3)
        {
            dp[0] = sp[0];
            dp[1] = sp[1];
            dp[2] = sp[2];
        }
    }

    private static void StripGaToGrey(byte* src, byte* dst, int count)
    {
        var i = 0;
#if NET8_0_OR_GREATER
        if (Ssse3.IsSupported && count >= 16)
        {
            var shuf = Vector128.Create((byte)0, 2, 4, 6, 8, 10, 12, 14, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            var limit = count - 15;
            for (; i < limit; i += 16)
            {
                var v0 = Ssse3.Shuffle(Sse2.LoadVector128(src + (nint)i * 2), shuf).AsUInt64();
                var v1 = Ssse3.Shuffle(Sse2.LoadVector128(src + (nint)i * 2 + 16), shuf).AsUInt64();
                Sse2.Store(dst + i, Sse2.UnpackLow(v0, v1).AsByte());
            }
        }
#endif
        for (; i < count; i++) dst[i] = src[(nint)i * 2];
    }

    private static void ConvertBgraToRgb(byte* src, byte* dst, int count)
    {
        var i = 0;
#if NET8_0_OR_GREATER
        if (Ssse3.IsSupported && count >= 6)
        {
            var shuf = Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);
            var limit = count - 5;
            for (; i < limit; i += 4)
            {
                var v = Sse2.LoadVector128(src + (nint)i * 4);
                Sse2.Store(dst + (nint)i * 3, Ssse3.Shuffle(v, shuf));
            }
        }
#endif
        var sp = src + (nint)i * 4;
        var dp = dst + (nint)i * 3;
        for (; i < count; i++, sp += 4, dp += 3)
        {
            dp[0] = sp[2];
            dp[1] = sp[1];
            dp[2] = sp[0];
        }
    }
}
