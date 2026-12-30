using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace FastThumb.Images;

/// <summary>
/// Fast direct managed decoder for standard 8-bit chunky strip-based TIFFs (Uncompressed, LZW, Deflate;
/// Predictor 1 or 2; 1..4 bands). Returns <c>null</c> for exotic variants (tiled, 16-bit, CMYK, premultiplied alpha,
/// planar, BigTIFF, or corrupt streams) so libvips handles them as fallback.
/// </summary>
internal static unsafe class FastTiffDecoder
{
#if NET11_0_OR_GREATER
    [ThreadStatic] private static ZLibDecoder? t_zlibDecoder;
#endif

    public static PixelBuffer? TryDecode(byte[] data, DecodeRequest request, bool parallel, bool readIcc = true)
    {
        if (data.Length < 8) return null;
        bool little;
        if (data[0] == 'I' && data[1] == 'I' && data[2] == 42 && data[3] == 0) little = true;
        else if (data[0] == 'M' && data[1] == 'M' && data[2] == 0 && data[3] == 42) little = false;
        else return null;

        fixed (byte* pinnedBase = data)
        {
            var basePtr = pinnedBase;
            var dataLen = data.Length;
            uint U16(int at) => little
                ? BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(basePtr + at, 2))
                : BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(basePtr + at, 2));
            uint U32(int at) => little
                ? BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(basePtr + at, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(basePtr + at, 4));

            bool TryReadInt(uint ty, uint cnt, int valOff, out uint value)
            {
                value = 0;
                if (cnt != 1) return false;
                switch (ty)
                {
                    case 1: value = basePtr[valOff]; return true;
                    case 3: value = U16(valOff); return true;
                    case 4: value = U32(valOff); return true;
                    default: return false;
                }
            }

            var totalTagInts = 0;
            uint[]? ReadInts(uint ty, uint cnt, int valOff)
            {
                if (cnt > 1_048_576 || totalTagInts + (long)cnt > 2_097_152) return null;
                var n = (int)cnt;
                var elem = ty switch { 1 => 1, 3 => 2, 4 => 4, _ => 0 };
                if (elem == 0) return null;
                var total = (long)n * elem;
                long baseOff = total <= 4 ? valOff : U32(valOff);
                if (baseOff < 0 || baseOff + total > dataLen) return null;
                totalTagInts += n;
                var result = new uint[n];
                var b = (int)baseOff;
                for (var i = 0; i < n; i++)
                {
                    if ((i & 0xFFFF) == 0) Guard.Check();
                    var at = b + i * elem;
                    result[i] = ty switch { 1 => basePtr[at], 3 => U16(at), _ => U32(at) };
                }
                return result;
            }

            var ifdLong = (long)U32(4);
            if (ifdLong < 8 || ifdLong + 2 > dataLen) return null;
            var ifd = (int)ifdLong;
            var count = (int)U16(ifd);
            if (count > 4096 || (long)ifd + 2 + (long)count * 12 > dataLen) return null;

            uint? width = null, height = null, photometric = null;
            uint[]? bps = null, stripOffsets = null, stripCounts = null, sampleFormat = null, extraSamples = null;
            uint compression = 1, fillOrder = 1, orientation = 1, spp = 1, rowsPerStrip = uint.MaxValue, planar = 1, predictor = 1;
            int iccOff = -1, iccLen = 0;

            for (var i = 0; i < count; i++)
            {
                if ((i & 255) == 0) Guard.Check();
                var entry = ifd + 2 + i * 12;
                var tag = U16(entry);
                var ty = U16(entry + 2);
                var cnt = U32(entry + 4);
                var valOff = entry + 8;
                switch (tag)
                {
                    case 256: if (TryReadInt(ty, cnt, valOff, out var v256)) width = v256; break;
                    case 257: if (TryReadInt(ty, cnt, valOff, out var v257)) height = v257; break;
                    case 258: bps = ReadInts(ty, cnt, valOff); break;
                    case 259: if (!TryReadInt(ty, cnt, valOff, out compression)) return null; break;
                    case 262: if (TryReadInt(ty, cnt, valOff, out var v262)) photometric = v262; break;
                    case 266: if (!TryReadInt(ty, cnt, valOff, out fillOrder)) return null; break;
                    case 273: stripOffsets = ReadInts(ty, cnt, valOff); break;
                    case 274: if (TryReadInt(ty, cnt, valOff, out var v274)) orientation = v274; break;
                    case 277: if (!TryReadInt(ty, cnt, valOff, out spp)) return null; break;
                    case 278: if (!TryReadInt(ty, cnt, valOff, out rowsPerStrip)) return null; break;
                    case 279: stripCounts = ReadInts(ty, cnt, valOff); break;
                    case 284: if (!TryReadInt(ty, cnt, valOff, out planar)) return null; break;
                    case 317: if (!TryReadInt(ty, cnt, valOff, out predictor)) return null; break;
                    case 322 or 323 or 324 or 325: return null; // tiled TIFF
                    case 338: extraSamples = ReadInts(ty, cnt, valOff); break;
                    case 339: sampleFormat = ReadInts(ty, cnt, valOff); break;
                    case 34675:
                        if (cnt > 0)
                        {
                            long off = cnt <= 4 ? valOff : U32(valOff);
                            if (off >= 0 && off + cnt <= dataLen) { iccOff = (int)off; iccLen = (int)cnt; }
                        }
                        break;
                }
            }

            if (width is not { } wu || height is not { } hu || photometric is not { } photo) return null;
            if (planar != 1 || fillOrder != 1 || predictor is not (1 or 2)) return null;
            if (compression is not (1 or 5 or 8 or 32946)) return null;
            if (sampleFormat != null)
                foreach (var sf in sampleFormat) if (sf != 1) return null;

            bool invertGrey;
            if (photo == 0 && spp == 1) invertGrey = true;
            else if (photo == 1 && spp is 1 or 2) invertGrey = false;
            else if (photo == 2 && spp is 3 or 4) invertGrey = false;
            else return null;

            // Associated (premultiplied) alpha: leave to libvips fallback.
            if (spp is 2 or 4 && extraSamples is { Length: > 0 } && extraSamples[0] == 1) return null;

            if (bps == null || bps.Length != spp) return null;
            foreach (var b in bps) if (b != 8) return null;

            // Check MaxPixels BEFORE any large allocation (throws ResourceLimitExceededException directly).
            request.Check(wu, hu);
            if (wu > int.MaxValue || hu > int.MaxValue) return null;

            if (stripOffsets == null || stripCounts == null || stripOffsets.Length == 0 || stripOffsets.Length != stripCounts.Length)
                return null;

            int w = (int)wu, h = (int)hu, bands = (int)spp;
            var rps = rowsPerStrip == 0 || rowsPerStrip > hu ? h : (int)rowsPerStrip;
            var expectedStrips = (h + rps - 1) / rps;
            if (expectedStrips <= 0 || expectedStrips > 262_144 || stripOffsets.Length < expectedStrips) return null;

            var rowBytesLong = (long)w * bands;
            var totalBytesLong = rowBytesLong * h;
            var stripBytesLong = rowBytesLong * rps;
            if (totalBytesLong > int.MaxValue || stripBytesLong > int.MaxValue) return null;
            int rowBytes = (int)rowBytesLong, totalBytes = (int)totalBytesLong, stripBytes = (int)stripBytesLong;

            long totalCompressedBytes = 0;
            var maxCompressedBytes = Math.Max((long)dataLen * 4, 16L << 20);
            for (var i = 0; i < expectedStrips; i++)
            {
                if ((i & 4095) == 0) Guard.Check();
                long start = stripOffsets[i];
                long len = stripCounts[i];
                if (start < 0 || len < 0 || start + len > dataLen) return null;
                totalCompressedBytes += len;
                if (totalCompressedBytes > maxCompressedBytes)
                    throw new ResourceLimitExceededException("The TIFF strips overlap excessively.");
            }
            // Reject truncated uncompressed TIFF headers BEFORE allocating a huge pixel buffer or falling back to libvips
            // (a 200-byte fake header claiming 14000x14000x4 uncompressed must never zero-fill 784 MB).
            if (compression == 1 && totalCompressedBytes < totalBytesLong)
                throw new InvalidDocumentException("The uncompressed TIFF image data is truncated.");

            byte[]? icc = null;
            if (readIcc && iccOff >= 0 && iccLen > 0)
                icc = IccProfiles.Keep(new ReadOnlySpan<byte>(data, iccOff, iccLen), request.MaxIccBytes, bands);

            Guard.Check();
            var pixels = PixelBuffer.Allocate(w, h, bands, icc, zeroed: false);
            var ok = true;
            try
            {
                var dstBase = pixels.Pointer;
                var srcBase = basePtr;
                var token = Guard.Cancellation;

                if (parallel && expectedStrips >= 4 && totalBytes >= 262_144)
                {
                    var failed = 0;
                    Parallel.For(0, expectedStrips, new ParallelOptions { CancellationToken = token }, (i, state) =>
                    {
                        if (Volatile.Read(ref failed) != 0) { state.Stop(); return; }
                        var y0 = i * rps;
                        var rows = Math.Min(rps, h - y0);
                        var dstLen = rows * rowBytes;
                        var dst = dstBase + (nint)y0 * rowBytes;
                        var src = srcBase + (nint)stripOffsets[i];
                        var srcLen = (int)stripCounts[i];
                        if (!DecodeStrip(src, srcLen, dst, dstLen, rows, rowBytes, bands, compression, predictor, invertGrey, parallelPredict: false, token))
                        {
                            Volatile.Write(ref failed, 1);
                            state.Stop();
                        }
                    });
                    ok = failed == 0;
                }
                else
                {
                    for (var i = 0; i < expectedStrips; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var y0 = i * rps;
                        var rows = Math.Min(rps, h - y0);
                        var dstLen = rows * rowBytes;
                        var dst = dstBase + (nint)y0 * rowBytes;
                        var src = srcBase + (nint)stripOffsets[i];
                        var srcLen = (int)stripCounts[i];
                        if (!DecodeStrip(src, srcLen, dst, dstLen, rows, rowBytes, bands, compression, predictor, invertGrey, parallelPredict: parallel, token))
                        {
                            ok = false;
                            break;
                        }
                    }
                }

                if (!ok)
                {
                    pixels.Dispose();
                    return null;
                }

                return orientation is >= 2 and <= 8 ? pixels.Orient((int)orientation) : pixels;
            }
            catch
            {
                pixels.Dispose();
                throw;
            }
        }
    }

    private static bool DecodeStrip(
        byte* src, int srcLen, byte* dst, int dstLen, int rows, int rowBytes, int bands,
        uint compression, uint predictor, bool invertGrey, bool parallelPredict, CancellationToken token)
    {
        bool ok;
        switch (compression)
        {
            case 1:
                if (srcLen < dstLen) return false;
                Buffer.MemoryCopy(src, dst, dstLen, dstLen);
                ok = true;
                break;
            case 5:
                ok = DecodeLzw(src, srcLen, dst, dstLen, token);
                break;
            case 8 or 32946:
                ok = DecodeDeflate(src, srcLen, dst, dstLen, token);
                break;
            default:
                return false;
        }
        if (!ok) return false;

        if (predictor == 2)
        {
            // Rows are independent: undo predictor in parallel blocks for large single-strip TIFFs (Photoshop / RIVIR).
            if (parallelPredict && dstLen >= 1 << 20 && rows >= 64)
            {
                var rowsPerBlock = Math.Max(1, 262_144 / rowBytes);
                var blocks = (rows + rowsPerBlock - 1) / rowsPerBlock;
                Parallel.For(0, blocks, new ParallelOptions { CancellationToken = token }, b =>
                {
                    token.ThrowIfCancellationRequested();
                    var y0 = b * rowsPerBlock;
                    var count = Math.Min(rowsPerBlock, rows - y0);
                    UnpredictRows(dst + (nint)y0 * rowBytes, count, rowBytes, bands);
                });
            }
            else
            {
                UnpredictRows(dst, rows, rowBytes, bands);
            }
        }

        if (invertGrey)
            InvertBytes(dst, dstLen);

        return true;
    }

    /// <summary>
    /// MSB-first TIFF LZW (early-change) decoder using an L1-resident flat <c>(offset, len)</c> table on the stack
    /// and unaligned 8-byte copies instead of reverse-stack pointer chasing.
    /// </summary>
    private static bool DecodeLzw(byte* src, int srcLen, byte* dst, int dstLen, CancellationToken token)
    {
        const int Clear = 256;
        const int Eoi = 257;

        var offsets = stackalloc uint[4096];
        var lengths = stackalloc ushort[4096];

        ulong bitBuf = 0;
        var bitsIn = 0;
        var pos = 0;

        var codeSize = 9;
        var nextCode = 258;
        var outPos = 0;
        var prevPos = 0;
        var prevLen = 0;
        var iter = 0;

        while (true)
        {
            if ((++iter & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (bitsIn < codeSize)
            {
                if (pos + 4 <= srcLen)
                {
                    ulong word = ((ulong)src[pos] << 24) | ((ulong)src[pos + 1] << 16) | ((ulong)src[pos + 2] << 8) | src[pos + 3];
                    bitBuf |= word << (32 - bitsIn);
                    bitsIn += 32;
                    pos += 4;
                }
                else
                {
                    while (bitsIn <= 56 && pos < srcLen)
                    {
                        bitBuf |= (ulong)src[pos++] << (56 - bitsIn);
                        bitsIn += 8;
                    }
                    if (bitsIn < codeSize) break;
                }
            }
            var code = (int)(bitBuf >> (64 - codeSize));
            bitBuf <<= codeSize;
            bitsIn -= codeSize;

            if (code == Eoi) break;
            if (code == Clear)
            {
                codeSize = 9;
                nextCode = 258;
                int first;
                while (true)
                {
                    if ((++iter & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                    if (bitsIn < codeSize)
                    {
                        if (pos + 4 <= srcLen)
                        {
                            ulong word = ((ulong)src[pos] << 24) | ((ulong)src[pos + 1] << 16) | ((ulong)src[pos + 2] << 8) | src[pos + 3];
                            bitBuf |= word << (32 - bitsIn);
                            bitsIn += 32;
                            pos += 4;
                        }
                        else
                        {
                            while (bitsIn <= 56 && pos < srcLen)
                            {
                                bitBuf |= (ulong)src[pos++] << (56 - bitsIn);
                                bitsIn += 8;
                            }
                            if (bitsIn < codeSize) { first = Eoi; break; }
                        }
                    }
                    first = (int)(bitBuf >> (64 - codeSize));
                    bitBuf <<= codeSize;
                    bitsIn -= codeSize;
                    if (first != Clear) break;
                }
                if (first == Eoi) break;
                if (first >= 256) return false;
                if (outPos >= dstLen) break;
                dst[outPos] = (byte)first;
                prevPos = outPos;
                prevLen = 1;
                outPos++;
                continue;
            }

            if (prevLen == 0)
            {
                if (code >= 256) return false;
                if (outPos >= dstLen) break;
                dst[outPos] = (byte)code;
                prevPos = outPos;
                prevLen = 1;
                outPos++;
                continue;
            }

            if (outPos >= dstLen) break;
            var curStart = outPos;
            int curLen;
            if (code < 256)
            {
                dst[outPos++] = (byte)code;
                curLen = 1;
            }
            else if (code < nextCode)
            {
                var sOff = (int)offsets[code];
                var sLen = (int)lengths[code];
                var avail = dstLen - outPos;
                if (sLen <= 8 && avail >= 8)
                {
                    var tmp = Unsafe.ReadUnaligned<ulong>(dst + sOff);
                    Unsafe.WriteUnaligned(dst + outPos, tmp);
                    outPos += sLen;
                    curLen = sLen;
                }
                else if (sLen <= avail)
                {
                    Buffer.MemoryCopy(dst + sOff, dst + outPos, sLen, sLen);
                    outPos += sLen;
                    curLen = sLen;
                }
                else
                {
                    if (avail > 0) Buffer.MemoryCopy(dst + sOff, dst + outPos, avail, avail);
                    outPos = dstLen;
                    break;
                }
            }
            else if (code == nextCode)
            {
                var sLen = prevLen + 1;
                var firstByte = dst[prevPos];
                var avail = dstLen - outPos;
                if (prevLen <= 7 && avail >= 8)
                {
                    var tmp = Unsafe.ReadUnaligned<ulong>(dst + prevPos);
                    Unsafe.WriteUnaligned(dst + outPos, tmp);
                    dst[outPos + prevLen] = firstByte;
                    outPos += sLen;
                    curLen = sLen;
                }
                else if (sLen <= avail)
                {
                    Buffer.MemoryCopy(dst + prevPos, dst + outPos, prevLen, prevLen);
                    dst[outPos + prevLen] = firstByte;
                    outPos += sLen;
                    curLen = sLen;
                }
                else
                {
                    var copy = Math.Min(avail, prevLen);
                    if (copy > 0) Buffer.MemoryCopy(dst + prevPos, dst + outPos, copy, copy);
                    if (avail > prevLen) dst[outPos + prevLen] = firstByte;
                    outPos = dstLen;
                    break;
                }
            }
            else
            {
                return false;
            }

            if (nextCode < 4096)
            {
                offsets[nextCode] = (uint)prevPos;
                lengths[nextCode] = (ushort)(prevLen + 1);
                nextCode++;
                // TIFF LZW early change: increment code width one step before the power-of-two boundary.
                if (nextCode == 511 || nextCode == 1023 || nextCode == 2047)
                    codeSize++;
            }
            prevPos = curStart;
            prevLen = curLen;
        }

        // Require exact strip length: truncated/corrupt LZW streams fall back to libtiff for proper error reporting.
        return outPos == dstLen;
    }

    private static bool DecodeDeflate(byte* src, int srcLen, byte* dst, int dstLen, CancellationToken token)
    {
        if (srcLen < 2) return false;
#if NET11_0_OR_GREATER
        var dec = t_zlibDecoder ??= new ZLibDecoder();
        dec.Reset();
        var inPos = 0;
        var total = 0;
        Span<byte> tail = stackalloc byte[InflateTail.Scratch];
        while (total < dstLen && inPos < srcLen)
        {
            token.ThrowIfCancellationRequested();
            var into = InflateTail.Target(dst, total, dstLen, tail, out var viaTail);
            var status = dec.Decompress(new ReadOnlySpan<byte>(src + inPos, srcLen - inPos), into, out var consumed, out var written);
            if (viaTail) into.Slice(0, written).CopyTo(new Span<byte>(dst + total, written));
            inPos += consumed;
            total += written;
            if (status == OperationStatus.Done) return total == dstLen;
            if (status == OperationStatus.InvalidData) return false;
            if (consumed == 0 && written == 0) break;
        }
        return total == dstLen;
#elif NET6_0_OR_GREATER
        try
        {
            using var ums = new UnmanagedMemoryStream(src, srcLen);
            using var z = new ZLibStream(ums, CompressionMode.Decompress, leaveOpen: true);
            Span<byte> tail = stackalloc byte[InflateTail.Scratch];
            var total = 0;
            while (total < dstLen)
            {
                token.ThrowIfCancellationRequested();
                var into = InflateTail.Target(dst, total, dstLen, tail, out var viaTail);
                var n = z.Read(into);
                if (n == 0) break;
                if (viaTail) into.Slice(0, n).CopyTo(new Span<byte>(dst + total, n));
                total += n;
            }
            return total == dstLen;
        }
        // the strip is in memory: an IOException here is zlib refusing the stream (a preset dictionary, for one)
        catch (Exception e) when (e is InvalidDataException or IOException) { return false; }
#else
        if ((src[0] & 0x0F) != 8) return false;
        var offset = (src[1] & 0x20) != 0 ? 6 : 2;
        if (offset >= srcLen) return false;
        var tmp = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using var ums = new UnmanagedMemoryStream(src + offset, srcLen - offset);
            using var d = new DeflateStream(ums, CompressionMode.Decompress, leaveOpen: true);
            var total = 0;
            while (total < dstLen)
            {
                token.ThrowIfCancellationRequested();
                var want = Math.Min(tmp.Length, dstLen - total);
                var n = d.Read(tmp, 0, want);
                if (n == 0) break;
                fixed (byte* t = tmp) Buffer.MemoryCopy(t, dst + total, n, n);
                total += n;
            }
            return total == dstLen;
        }
        // the strip is in memory: an IOException here is zlib refusing the stream (a preset dictionary, for one)
        catch (Exception e) when (e is InvalidDataException or IOException) { return false; }
        finally { ArrayPool<byte>.Shared.Return(tmp); }
#endif
    }

    private static void UnpredictRows(byte* rows, int numRows, int rowBytes, int bands)
    {
        switch (bands)
        {
            case 4:
                for (var y = 0; y < numRows; y++)
                    UnpredictRow4(rows + (nint)y * rowBytes, rowBytes);
                break;
            case 3:
                for (var y = 0; y < numRows; y++)
                    UnpredictRow3(rows + (nint)y * rowBytes, rowBytes);
                break;
            case 2:
                for (var y = 0; y < numRows; y++)
                {
                    var p = rows + (nint)y * rowBytes;
                    if (rowBytes < 4) continue;
                    byte c0 = p[0], c1 = p[1];
                    for (var i = 2; i < rowBytes; i += 2)
                    {
                        c0 = (byte)(c0 + p[i]); p[i] = c0;
                        c1 = (byte)(c1 + p[i + 1]); p[i + 1] = c1;
                    }
                }
                break;
            default:
                for (var y = 0; y < numRows; y++)
                {
                    var p = rows + (nint)y * rowBytes;
                    byte acc = p[0];
                    for (var i = 1; i < rowBytes; i++)
                    {
                        acc = (byte)(acc + p[i]);
                        p[i] = acc;
                    }
                }
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnpredictRow4(byte* p, int rowBytes)
    {
        if (rowBytes < 8) return;
        var i = 0;
#if NET8_0_OR_GREATER
        if (Sse2.IsSupported && rowBytes >= 16)
        {
            var carry = Vector128<byte>.Zero;
            var limit = rowBytes - 15;
            for (; i < limit; i += 16)
            {
                var v = Sse2.LoadVector128(p + i);
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 4));
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 8));
                v = Sse2.Add(v, carry);
                Sse2.Store(p + i, v);
                carry = Sse2.Shuffle(v.AsUInt32(), 0xFF).AsByte();
            }
        }
#endif
        if (i == 0) i = 4;
        byte r = p[i - 4], g = p[i - 3], b = p[i - 2], a = p[i - 1];
        for (; i < rowBytes; i += 4)
        {
            r = (byte)(r + p[i]); p[i] = r;
            g = (byte)(g + p[i + 1]); p[i + 1] = g;
            b = (byte)(b + p[i + 2]); p[i + 2] = b;
            a = (byte)(a + p[i + 3]); p[i + 3] = a;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UnpredictRow3(byte* p, int rowBytes)
    {
        if (rowBytes < 6) return;
        var i = 0;
#if NET8_0_OR_GREATER
        if (Ssse3.IsSupported && rowBytes >= 16)
        {
            var broadcastLast3 = Vector128.Create((byte)9, 10, 11, 9, 10, 11, 9, 10, 11, 9, 10, 11, 0x80, 0x80, 0x80, 0x80);
            var carry = Vector128<byte>.Zero;
            // Each step loads 16 bytes (4 RGB pixels = 12 bytes + 4 bytes lookahead) and writes 12 bytes.
            var limit = rowBytes - 15;
            for (; i < limit; i += 12)
            {
                var v = Sse2.LoadVector128(p + i);
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 3));
                v = Sse2.Add(v, Sse2.ShiftLeftLogical128BitLane(v, 6));
                v = Sse2.Add(v, carry);
                Unsafe.WriteUnaligned(p + i, v.AsUInt64().GetElement(0));
                Unsafe.WriteUnaligned(p + i + 8, v.AsUInt32().GetElement(2));
                carry = Ssse3.Shuffle(v, broadcastLast3);
            }
        }
#endif
        if (i == 0) i = 3;
        byte r = p[i - 3], g = p[i - 2], b = p[i - 1];
        for (; i < rowBytes; i += 3)
        {
            r = (byte)(r + p[i]); p[i] = r;
            g = (byte)(g + p[i + 1]); p[i + 1] = g;
            b = (byte)(b + p[i + 2]); p[i + 2] = b;
        }
    }

    private static void InvertBytes(byte* p, int len)
    {
        var i = 0;
#if NET8_0_OR_GREATER
        if (Avx2.IsSupported && len >= 32)
        {
            var ones = Vector256<byte>.AllBitsSet;
            for (; i <= len - 32; i += 32)
                Avx.Store(p + i, Avx2.Xor(Avx.LoadVector256(p + i), ones));
        }
#endif
        for (; i <= len - 8; i += 8)
            Unsafe.WriteUnaligned(p + i, ~Unsafe.ReadUnaligned<ulong>(p + i));
        for (; i < len; i++) p[i] = (byte)~p[i];
    }
}
