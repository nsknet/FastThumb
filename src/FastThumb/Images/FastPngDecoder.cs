using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace FastThumb.Images;

/// <summary>
/// Fast direct pure-C# decoder for standard 8-bit non-interlaced PNGs (Gray, GrayA, RGB, RGBA, Indexed/PLTE + tRNS,
/// iCCP, eXIf orientation). Inflates directly into a single unmanaged <see cref="PixelBuffer"/> with <c>+height</c> slack
/// and unfilters 100% in-place (zero second multi-megabyte buffer, zero LOH, never loads libvips on PNG → PNG).
/// Uses <c>zlib-ng</c> (<c>[ThreadStatic] ZLibDecoder.Reset()</c> on .NET 11, <c>ZLibStream</c> on .NET 6–10).
/// Returns <c>null</c> for 16-bit, low-bit-depth, Adam7 interlaced, or damaged PNGs so libvips handles them as fallback.
/// </summary>
internal static unsafe class FastPngDecoder
{
#if NET11_0_OR_GREATER
    [ThreadStatic] private static ZLibDecoder? t_zlibDecoder;
#endif

    public static PixelBuffer? TryDecode(byte[] data, DecodeRequest request, bool readIcc = true)
    {
#if !NET6_0_OR_GREATER
        _ = data; _ = request; _ = readIcc;
        return null;
#else
        if (data.Length < 33) return null;
        if (data[0] != 137 || data[1] != 80 || data[2] != 78 || data[3] != 71
            || data[4] != 13 || data[5] != 10 || data[6] != 26 || data[7] != 10)
            return null;

        // First chunk must be IHDR (13 bytes).
        if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4)) != 13) return null;
        if (data[12] != 'I' || data[13] != 'H' || data[14] != 'D' || data[15] != 'R') return null;

        var wu = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4));
        var hu = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4));
        var bitDepth = data[24];
        var colorType = data[25];
        var compression = data[26];
        var filterMethod = data[27];
        var interlace = data[28];

        // Enforce MaxPixels BEFORE allocating anything.
        request.Check(wu, hu);

        // Fast path covers 8-bit non-interlaced Gray(0), RGB(2), Indexed(3), GrayA(4), RGBA(6).
        if (bitDepth != 8 || compression != 0 || filterMethod != 0 || interlace != 0) return null;
        if (colorType is not (0 or 2 or 3 or 4 or 6)) return null;
        if (wu > int.MaxValue || hu > int.MaxValue) return null;

        int w = (int)wu, h = (int)hu;
        var rawBpp = colorType switch { 0 or 3 => 1, 2 => 3, 4 => 2, _ => 4 };
        var rawRowBytesLong = (long)w * rawBpp;
        var rawStrideLong = rawRowBytesLong + 1;
        var expectedUncompLong = rawStrideLong * h;
        if (expectedUncompLong <= 0 || expectedUncompLong > int.MaxValue) return null;
        int rawRowBytes = (int)rawRowBytesLong, rawStride = (int)rawStrideLong, expectedUncomp = (int)expectedUncompLong;

        var idatChunks = new List<(int Offset, int Length)>(4);
        int plteOff = -1, plteLen = 0;
        int trnsOff = -1, trnsLen = 0;
        int iccpOff = -1, iccpLen = 0;
        var orientation = 1;

        var pos = 33; // 8-byte sig + 25-byte IHDR chunk (4 len + 4 type + 13 data + 4 crc)
        var chunksSeen = 0;
        while (pos + 12 <= data.Length)
        {
            if (++chunksSeen > 65_536) return null;
            if ((chunksSeen & 1023) == 0) Guard.Check();
            var chunkLenU = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            if (chunkLenU > int.MaxValue) return null;
            var chunkLen = (int)chunkLenU;
            var dataOff = pos + 8;
            var nextPos = (long)dataOff + chunkLen + 4;
            if (nextPos > data.Length) return null;

            uint tag = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 4, 4));
            switch (tag)
            {
                case 0x49444154u: // IDAT
                    if (chunkLen > 0) idatChunks.Add((dataOff, chunkLen));
                    break;
                case 0x49454E44u: // IEND
                    pos = data.Length;
                    continue;
                case 0x504C5445u: // PLTE
                    plteOff = dataOff;
                    plteLen = chunkLen;
                    break;
                case 0x74524E53u: // tRNS
                    if (colorType != 3) return null; // colour-key transparency on Gray/RGB: let libvips handle
                    trnsOff = dataOff;
                    trnsLen = chunkLen;
                    break;
                case 0x69434350u: // iCCP
                    if (readIcc) { iccpOff = dataOff; iccpLen = chunkLen; }
                    break;
                case 0x65584966u: // eXIf
                    if (chunkLen >= 8) orientation = ParseExifOrientation(data.AsSpan(dataOff, chunkLen));
                    break;
            }
            pos = (int)nextPos;
        }

        if (idatChunks.Count == 0) return null;
        if (colorType == 3 && (plteOff < 0 || plteLen < 3 || plteLen > 768 || (plteLen % 3) != 0)) return null;

        byte[]? icc = null;
        if (readIcc && iccpOff >= 0 && iccpLen > 4)
            icc = DecompressIccp(data, iccpOff, iccpLen, request.MaxIccBytes, colorType is 0 or 4 ? 1 : 3);

        Guard.Check();

        if (colorType != 3)
        {
            // Allocate one PixelBuffer with +h slack bytes: inflate straight into it and unfilter 100% in-place!
            var pixels = PixelBuffer.AllocateWithSlack(w, h, rawBpp, extraBytes: h, icc: icc);
            try
            {
                var bufPtr = pixels.Pointer;
                if (!InflateIdat(data, idatChunks, bufPtr, expectedUncomp))
                {
                    pixels.Dispose();
                    return null;
                }
                if (!UnfilterInPlace(bufPtr, h, rawRowBytes, rawStride, rawBpp))
                {
                    pixels.Dispose();
                    return null;
                }
                return orientation is >= 2 and <= 8 ? pixels.Orient(orientation) : pixels;
            }
            catch
            {
                pixels.Dispose();
                throw;
            }
        }
        else
        {
            // Indexed (PLTE): inflate & unfilter into small 1-bpp unmanaged scratch, then expand to RGB or RGBA.
            var scratch = (byte*)NativeBuffers.Alloc((nuint)expectedUncomp);
            try
            {
                if (!InflateIdat(data, idatChunks, scratch, expectedUncomp)) return null;
                if (!UnfilterInPlace(scratch, h, rawRowBytes, rawStride, 1)) return null;

                var hasAlpha = trnsOff >= 0 && trnsLen > 0;
                var paletteEntries = plteLen / 3;
                var outBands = hasAlpha ? 4 : 3;
                var pixels = PixelBuffer.Allocate(w, h, outBands, icc);
                try
                {
                    var dst = pixels.Pointer;
                    var totalPx = w * h;
                    fixed (byte* srcData = data)
                    {
                        var pal = srcData + plteOff;
                        if (!hasAlpha)
                        {
                            for (var i = 0; i < totalPx; i++)
                            {
                                int idx = scratch[i];
                                if (idx >= paletteEntries) { pixels.Dispose(); return null; }
                                var p = pal + idx * 3;
                                var d = dst + (nint)i * 3;
                                d[0] = p[0]; d[1] = p[1]; d[2] = p[2];
                            }
                        }
                        else
                        {
                            var alphaTbl = srcData + trnsOff;
                            for (var i = 0; i < totalPx; i++)
                            {
                                int idx = scratch[i];
                                if (idx >= paletteEntries) { pixels.Dispose(); return null; }
                                var p = pal + idx * 3;
                                var d = dst + (nint)i * 4;
                                d[0] = p[0]; d[1] = p[1]; d[2] = p[2];
                                d[3] = idx < trnsLen ? alphaTbl[idx] : (byte)255;
                            }
                        }
                    }
                    return orientation is >= 2 and <= 8 ? pixels.Orient(orientation) : pixels;
                }
                catch
                {
                    pixels.Dispose();
                    throw;
                }
            }
            finally
            {
                NativeBuffers.Free(scratch);
            }
        }
#endif
    }

#if NET6_0_OR_GREATER
    private static bool InflateIdat(byte[] data, List<(int Offset, int Length)> chunks, byte* dst, int expectedLen)
    {
#if NET11_0_OR_GREATER
        var dec = t_zlibDecoder;
        if (dec != null) dec.Reset();
        else t_zlibDecoder = dec = new ZLibDecoder();

        var totalWritten = 0;
        Span<byte> spare = stackalloc byte[1];
        Span<byte> tail = stackalloc byte[InflateTail.Scratch];
        for (var i = 0; i < chunks.Count; i++)
        {
            if ((i & 63) == 0) Guard.Check();
            var (off, len) = chunks[i];
            var inPos = 0;
            while (inPos < len)
            {
                Guard.Check();
                OperationStatus status;
                int consumed, written;
                if (totalWritten < expectedLen)
                {
                    var into = InflateTail.Target(dst, totalWritten, expectedLen, tail, out var viaTail);
                    status = dec.Decompress(data.AsSpan(off + inPos, len - inPos), into, out consumed, out written);
                    if (viaTail) into.Slice(0, written).CopyTo(new Span<byte>(dst + totalWritten, written));
                    totalWritten += written;
                }
                else
                {
                    // Every row is there. What is left of the stream is its end mark and checksum, which an encoder may
                    // put in a chunk of their own: the decoder takes them in only when it has somewhere to write, so it
                    // gets one spare byte, and a byte written there is more data than the header declares.
                    status = dec.Decompress(data.AsSpan(off + inPos, len - inPos), spare, out consumed, out written);
                    if (written > 0) return false;
                }
                inPos += consumed;
                if (status == OperationStatus.Done)
                    return totalWritten == expectedLen;
                if (status == OperationStatus.InvalidData)
                    return false;
                if (consumed == 0 && written == 0)
                    break;
            }
        }
        return totalWritten == expectedLen;
#else
        try
        {
            using var src = new ChunkListStream(data, chunks);
            using var z = new ZLibStream(src, CompressionMode.Decompress, leaveOpen: true);
            var total = 0;
            Span<byte> tail = stackalloc byte[InflateTail.Scratch];
            while (total < expectedLen)
            {
                Guard.Check();
                var into = InflateTail.Target(dst, total, expectedLen, tail, out var viaTail);
                var n = z.Read(into);
                if (n == 0) break;
                if (viaTail) into.Slice(0, n).CopyTo(new Span<byte>(dst + total, n));
                total += n;
            }
            if (total != expectedLen) return false;
            // Read 1 extra byte to ensure the zlib stream terminates cleanly and its Adler-32 trailer is verified.
            Span<byte> trailing = stackalloc byte[1];
            return z.Read(trailing) == 0;
        }
        // the chunks are in memory: an IOException here is zlib refusing the stream (a preset dictionary, for one)
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return false;
        }
#endif
    }

    private static bool UnfilterInPlace(byte* buf, int height, int rowBytes, int stride, int bpp)
    {
        for (var y = 0; y < height; y++)
        {
            if ((y & 255) == 0) Guard.Check();
            var srcRow = buf + (nint)y * stride;
            var filter = srcRow[0];
            var src = srcRow + 1;
            var dst = buf + (nint)y * rowBytes;
            var prev = y > 0 ? buf + (nint)(y - 1) * rowBytes : null;

            switch (filter)
            {
                case 0: // None
                    Buffer.MemoryCopy(src, dst, rowBytes, rowBytes);
                    break;
                case 1: // Sub
                    UnfilterSub(src, dst, rowBytes, bpp);
                    break;
                case 2: // Up
                    if (prev == null) Buffer.MemoryCopy(src, dst, rowBytes, rowBytes);
                    else UnfilterUp(src, prev, dst, rowBytes);
                    break;
                case 3: // Average
                    UnfilterAverage(src, prev, dst, rowBytes, bpp);
                    break;
                case 4: // Paeth
                    if (prev == null) UnfilterSub(src, dst, rowBytes, bpp);
                    else UnfilterPaeth(src, prev, dst, rowBytes, bpp);
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnfilterUp(byte* src, byte* prev, byte* dst, int len)
    {
        var i = 0;
#if NET8_0_OR_GREATER
        if (Avx512BW.IsSupported && len >= 64)
        {
            for (; i <= len - 64; i += 64)
            {
                var s = Avx512F.LoadVector512(src + i);
                var p = Avx512F.LoadVector512(prev + i);
                Avx512F.Store(dst + i, Avx512BW.Add(s, p));
            }
        }
        if (Avx2.IsSupported && len - i >= 32)
        {
            for (; i <= len - 32; i += 32)
            {
                var s = Avx.LoadVector256(src + i);
                var p = Avx.LoadVector256(prev + i);
                Avx.Store(dst + i, Avx2.Add(s, p));
            }
        }
        if (Sse2.IsSupported && len - i >= 16)
        {
            for (; i <= len - 16; i += 16)
            {
                var s = Sse2.LoadVector128(src + i);
                var p = Sse2.LoadVector128(prev + i);
                Sse2.Store(dst + i, Sse2.Add(s, p));
            }
        }
#endif
        for (; i < len; i++) dst[i] = (byte)(src[i] + prev[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnfilterSub(byte* src, byte* dst, int len, int bpp)
    {
        for (var i = 0; i < bpp; i++) dst[i] = src[i];
        if (bpp == 3)
        {
            byte a0 = dst[0], a1 = dst[1], a2 = dst[2];
            for (var i = 3; i < len; i += 3)
            {
                a0 = (byte)(src[i] + a0);
                a1 = (byte)(src[i + 1] + a1);
                a2 = (byte)(src[i + 2] + a2);
                dst[i] = a0; dst[i + 1] = a1; dst[i + 2] = a2;
            }
        }
        else if (bpp == 4)
        {
            byte a0 = dst[0], a1 = dst[1], a2 = dst[2], a3 = dst[3];
            for (var i = 4; i < len; i += 4)
            {
                a0 = (byte)(src[i] + a0);
                a1 = (byte)(src[i + 1] + a1);
                a2 = (byte)(src[i + 2] + a2);
                a3 = (byte)(src[i + 3] + a3);
                dst[i] = a0; dst[i + 1] = a1; dst[i + 2] = a2; dst[i + 3] = a3;
            }
        }
        else
        {
            for (var i = bpp; i < len; i++)
                dst[i] = (byte)(src[i] + dst[i - bpp]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnfilterAverage(byte* src, byte* prev, byte* dst, int len, int bpp)
    {
        if (prev == null)
        {
            for (var i = 0; i < bpp; i++) dst[i] = src[i];
            for (var i = bpp; i < len; i++) dst[i] = (byte)(src[i] + (dst[i - bpp] >> 1));
            return;
        }
        for (var i = 0; i < bpp; i++) dst[i] = (byte)(src[i] + (prev[i] >> 1));
        if (bpp == 3)
        {
            int a0 = dst[0], a1 = dst[1], a2 = dst[2];
            for (var i = 3; i < len; i += 3)
            {
                a0 = (src[i] + ((a0 + prev[i]) >> 1)) & 0xFF;
                a1 = (src[i + 1] + ((a1 + prev[i + 1]) >> 1)) & 0xFF;
                a2 = (src[i + 2] + ((a2 + prev[i + 2]) >> 1)) & 0xFF;
                dst[i] = (byte)a0; dst[i + 1] = (byte)a1; dst[i + 2] = (byte)a2;
            }
        }
        else if (bpp == 4)
        {
            int a0 = dst[0], a1 = dst[1], a2 = dst[2], a3 = dst[3];
            for (var i = 4; i < len; i += 4)
            {
                a0 = (src[i] + ((a0 + prev[i]) >> 1)) & 0xFF;
                a1 = (src[i + 1] + ((a1 + prev[i + 1]) >> 1)) & 0xFF;
                a2 = (src[i + 2] + ((a2 + prev[i + 2]) >> 1)) & 0xFF;
                a3 = (src[i + 3] + ((a3 + prev[i + 3]) >> 1)) & 0xFF;
                dst[i] = (byte)a0; dst[i + 1] = (byte)a1; dst[i + 2] = (byte)a2; dst[i + 3] = (byte)a3;
            }
        }
        else
        {
            for (var i = bpp; i < len; i++)
                dst[i] = (byte)(src[i] + ((dst[i - bpp] + prev[i]) >> 1));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Paeth(int a, int b, int c)
    {
        var pa = Math.Abs(b - c);
        var pb = Math.Abs(a - c);
        var pc = Math.Abs(a + b - (c << 1));
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnfilterPaeth(byte* src, byte* prev, byte* dst, int len, int bpp)
    {
        for (var i = 0; i < bpp; i++) dst[i] = (byte)(src[i] + prev[i]);
#if NET8_0_OR_GREATER
        if (Sse41.IsSupported && (bpp == 3 || bpp == 4) && len >= bpp * 2)
        {
            var zero = Vector128<byte>.Zero;
            var maskFF = Vector128.Create((short)0xFF);
            var a = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(dst)).AsByte());
            var c = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(prev)).AsByte());
            if (bpp == 4)
            {
                for (var i = 4; i < len; i += 4)
                {
                    var b = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(prev + i)).AsByte());
                    var dB = Sse2.Subtract(b, c);
                    var dA = Sse2.Subtract(a, c);
                    var pa = Ssse3.Abs(dB).AsInt16();
                    var pb = Ssse3.Abs(dA).AsInt16();
                    var pc = Ssse3.Abs(Sse2.Add(dA, dB)).AsInt16();
                    var min = Sse2.Min(pa, Sse2.Min(pb, pc));
                    var maskA = Sse2.CompareEqual(pa, min);
                    var maskB = Sse2.AndNot(maskA, Sse2.CompareEqual(pb, min));
                    var pred = Sse2.Or(Sse2.And(maskA, a), Sse2.AndNot(maskA, Sse2.Or(Sse2.And(maskB, b), Sse2.AndNot(maskB, c))));
                    var raw = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(src + i)).AsByte());
                    a = Sse2.And(Sse2.Add(raw, pred), maskFF);
                    Unsafe.WriteUnaligned(dst + i, Sse2.PackUnsignedSaturate(a, zero.AsInt16()).AsUInt32().ToScalar());
                    c = b;
                }
                return;
            }
            else
            {
                // bpp == 3: safe 4-byte reads/writes until the final 2 pixels (4 bytes <= 6 remaining bytes).
                var safeEnd = len - 6;
                var i = 3;
                for (; i <= safeEnd; i += 3)
                {
                    var b = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(prev + i)).AsByte());
                    var dB = Sse2.Subtract(b, c);
                    var dA = Sse2.Subtract(a, c);
                    var pa = Ssse3.Abs(dB).AsInt16();
                    var pb = Ssse3.Abs(dA).AsInt16();
                    var pc = Ssse3.Abs(Sse2.Add(dA, dB)).AsInt16();
                    var min = Sse2.Min(pa, Sse2.Min(pb, pc));
                    var maskA = Sse2.CompareEqual(pa, min);
                    var maskB = Sse2.AndNot(maskA, Sse2.CompareEqual(pb, min));
                    var pred = Sse2.Or(Sse2.And(maskA, a), Sse2.AndNot(maskA, Sse2.Or(Sse2.And(maskB, b), Sse2.AndNot(maskB, c))));
                    var raw = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(src + i)).AsByte());
                    a = Sse2.And(Sse2.Add(raw, pred), maskFF);
                    Unsafe.WriteUnaligned(dst + i, Sse2.PackUnsignedSaturate(a, zero.AsInt16()).AsUInt32().ToScalar());
                    c = b;
                }
                for (; i < len; i++)
                    dst[i] = (byte)(src[i] + Paeth(dst[i - 3], prev[i], prev[i - 3]));
                return;
            }
        }
#endif
        if (bpp == 3)
        {
            int a0 = dst[0], a1 = dst[1], a2 = dst[2];
            int c0 = prev[0], c1 = prev[1], c2 = prev[2];
            for (var i = 3; i < len; i += 3)
            {
                int b0 = prev[i], b1 = prev[i + 1], b2 = prev[i + 2];
                a0 = (src[i] + Paeth(a0, b0, c0)) & 0xFF;
                a1 = (src[i + 1] + Paeth(a1, b1, c1)) & 0xFF;
                a2 = (src[i + 2] + Paeth(a2, b2, c2)) & 0xFF;
                dst[i] = (byte)a0; dst[i + 1] = (byte)a1; dst[i + 2] = (byte)a2;
                c0 = b0; c1 = b1; c2 = b2;
            }
        }
        else if (bpp == 4)
        {
            int a0 = dst[0], a1 = dst[1], a2 = dst[2], a3 = dst[3];
            int c0 = prev[0], c1 = prev[1], c2 = prev[2], c3 = prev[3];
            for (var i = 4; i < len; i += 4)
            {
                int b0 = prev[i], b1 = prev[i + 1], b2 = prev[i + 2], b3 = prev[i + 3];
                a0 = (src[i] + Paeth(a0, b0, c0)) & 0xFF;
                a1 = (src[i + 1] + Paeth(a1, b1, c1)) & 0xFF;
                a2 = (src[i + 2] + Paeth(a2, b2, c2)) & 0xFF;
                a3 = (src[i + 3] + Paeth(a3, b3, c3)) & 0xFF;
                dst[i] = (byte)a0; dst[i + 1] = (byte)a1; dst[i + 2] = (byte)a2; dst[i + 3] = (byte)a3;
                c0 = b0; c1 = b1; c2 = b2; c3 = b3;
            }
        }
        else
        {
            for (var i = bpp; i < len; i++)
                dst[i] = (byte)(src[i] + Paeth(dst[i - bpp], prev[i], prev[i - bpp]));
        }
    }

    private static byte[]? DecompressIccp(byte[] data, int chunkOff, int chunkLen, int maxIccBytes, int bands)
    {
        if (maxIccBytes <= 0) return null;
        var payload = data.AsSpan(chunkOff, chunkLen);
        var nul = payload.IndexOf((byte)0);
        if (nul <= 0 || nul + 2 >= payload.Length || payload[nul + 1] != 0) return null;
        var compOff = chunkOff + nul + 2;
        var compLen = chunkLen - nul - 2;
        try
        {
            using var ms = new MemoryStream(data, compOff, compLen, writable: false);
            using var z = new ZLibStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream(Math.Min(compLen * 2, 65536));
            var buf = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                int read;
                while ((read = z.Read(buf, 0, buf.Length)) > 0)
                {
                    Guard.Check();
                    if (outMs.Length + read > maxIccBytes) return null;
                    outMs.Write(buf, 0, read);
                }
                return IccProfiles.Keep(new ReadOnlySpan<byte>(outMs.GetBuffer(), 0, (int)outMs.Length), maxIccBytes, bands);
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static int ParseExifOrientation(ReadOnlySpan<byte> exif)
    {
        if (exif.Length >= 6 && exif[0] == 'E' && exif[1] == 'x' && exif[2] == 'i' && exif[3] == 'f' && exif[4] == 0 && exif[5] == 0)
            exif = exif.Slice(6);
        if (exif.Length < 8) return 1;
        bool little;
        if (exif[0] == 'I' && exif[1] == 'I' && exif[2] == 42 && exif[3] == 0) little = true;
        else if (exif[0] == 'M' && exif[1] == 'M' && exif[2] == 0 && exif[3] == 42) little = false;
        else return 1;

        var ifdOff = little ? BinaryPrimitives.ReadUInt32LittleEndian(exif.Slice(4, 4)) : BinaryPrimitives.ReadUInt32BigEndian(exif.Slice(4, 4));
        if (ifdOff < 8 || (ulong)ifdOff + 2 > (ulong)exif.Length) return 1;     // in 64 bits: 0xFFFFFFFE + 2 wraps to 0 in 32
        var ifd = (int)ifdOff;
        var count = little ? BinaryPrimitives.ReadUInt16LittleEndian(exif.Slice(ifd, 2)) : BinaryPrimitives.ReadUInt16BigEndian(exif.Slice(ifd, 2));
        count = (ushort)Math.Min(count, (ushort)512);
        for (var i = 0; i < count; i++)
        {
            var e = ifd + 2 + i * 12;
            if (e + 12 > exif.Length) break;
            var tag = little ? BinaryPrimitives.ReadUInt16LittleEndian(exif.Slice(e, 2)) : BinaryPrimitives.ReadUInt16BigEndian(exif.Slice(e, 2));
            if (tag == 0x0112)
            {
                var val = little ? BinaryPrimitives.ReadUInt16LittleEndian(exif.Slice(e + 8, 2)) : BinaryPrimitives.ReadUInt16BigEndian(exif.Slice(e + 8, 2));
                return val is >= 1 and <= 8 ? val : 1;
            }
        }
        return 1;
    }

#if !NET11_0_OR_GREATER
    /// <summary>Zero-copy read-only stream over scattered PNG IDAT slices for .NET 6–10 <see cref="ZLibStream"/>.</summary>
    private sealed class ChunkListStream(byte[] data, List<(int Offset, int Length)> chunks) : Stream
    {
        private int _chunkIdx;
        private int _inChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var total = 0;
            while (total < buffer.Length && _chunkIdx < chunks.Count)
            {
                var (off, len) = chunks[_chunkIdx];
                var avail = len - _inChunk;
                var take = Math.Min(avail, buffer.Length - total);
                data.AsSpan(off + _inChunk, take).CopyTo(buffer.Slice(total, take));
                total += take;
                _inChunk += take;
                if (_inChunk >= len)
                {
                    _chunkIdx++;
                    _inChunk = 0;
                }
            }
            return total;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
#endif
#endif
}
