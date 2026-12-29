using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace FastThumb.Images;

/// <summary>
/// High-speed 2-pass separable Lanczos-3 downscaler/resizer with strip-tiled L3-cache locality,
/// SIMD AVX2/SSSE3/NEON kernels, and alpha premultiplication for 2-band/4-band images.
/// </summary>
internal static unsafe class SimdResizer
{
    private const int PrecisionBits = 14;
    private const int ScaleOne = 1 << PrecisionBits;
    private const int RoundHalf = 1 << (PrecisionBits - 1);

    private struct WeightTable : IDisposable
    {
        private byte* _mem;
        public int* Lefts;
        public int* Counts;
        public int* Offsets;
        public short* Weights; // padded with trailing zeros for safe 4-short SIMD loads

        public WeightTable(byte* mem, int* lefts, int* counts, int* offsets, short* weights)
        {
            _mem = mem;
            Lefts = lefts;
            Counts = counts;
            Offsets = offsets;
            Weights = weights;
        }

        public void Dispose()
        {
            if (_mem == null) return;
            NativeBuffers.Free(_mem);
            _mem = null;
            Lefts = null;
            Counts = null;
            Offsets = null;
            Weights = null;
        }
    }

    public enum CropMode
    {
        Centre,
        Low,
    }

    /// <summary>Resizes the entire image to <paramref name="dstWidth"/> x <paramref name="dstHeight"/>.</summary>
    public static PixelBuffer Resize(PixelBuffer source, int dstWidth, int dstHeight, bool parallel) =>
        Run(source, Math.Max(1, dstWidth), Math.Max(1, dstHeight), 0, 0, source.Width, source.Height, parallel);

    /// <summary>Resizes a part of the image, given in whole pixels, to <paramref name="dstWidth"/> x <paramref name="dstHeight"/>.</summary>
    public static PixelBuffer ResizePart(PixelBuffer source, int left, int top, int width, int height, int dstWidth, int dstHeight, bool parallel) =>
        Run(source, dstWidth, dstHeight, left, top, width, height, parallel);

    /// <summary>Fits the image inside <paramref name="size"/> x <paramref name="size"/> without enlarging.</summary>
    public static PixelBuffer FitDown(PixelBuffer source, int size, bool parallel)
    {
        var scale = (double)size / source.LongSide;
        if (scale >= 1.0) return source.Clone();
        var w = Math.Max(1, (int)Math.Round(source.Width * scale, MidpointRounding.AwayFromZero));
        var h = Math.Max(1, (int)Math.Round(source.Height * scale, MidpointRounding.AwayFromZero));
        return Resize(source, w, h, parallel);
    }

    /// <summary>Fills <paramref name="dstWidth"/> x <paramref name="dstHeight"/> with a cropped cover view.</summary>
    public static PixelBuffer Cover(PixelBuffer source, int dstWidth, int dstHeight, CropMode crop, bool parallel)
    {
        dstWidth = Math.Max(1, dstWidth);
        dstHeight = Math.Max(1, dstHeight);
        var scale = Math.Max((double)dstWidth / source.Width, (double)dstHeight / source.Height);
        var partW = Math.Min(source.Width, dstWidth / scale);
        var partH = Math.Min(source.Height, dstHeight / scale);
        var left = crop == CropMode.Centre ? (source.Width - partW) * 0.5 : 0.0;
        var top = crop == CropMode.Centre ? (source.Height - partH) * 0.5 : 0.0;
        return Run(source, dstWidth, dstHeight, left, top, partW, partH, parallel);
    }

    private static PixelBuffer Run(
        PixelBuffer source, int dstWidth, int dstHeight,
        double cropLeft, double cropTop, double cropWidth, double cropHeight,
        bool parallel)
    {
        if (cropLeft == 0 && cropTop == 0
            && Math.Abs(cropWidth - source.Width) < 1e-9 && Math.Abs(cropHeight - source.Height) < 1e-9
            && dstWidth == source.Width && dstHeight == source.Height)
        {
            return source.Clone();
        }

        Guard.Check();
        var bands = source.Bands;
        var hasAlpha = source.HasAlpha;

        PixelBuffer? dst = null;
        try
        {
            var src = source;

            using var hWeights = BuildWeights(src.Width, cropLeft, cropWidth, dstWidth);
            using var vWeights = BuildWeights(src.Height, cropTop, cropHeight, dstHeight);
            dst = PixelBuffer.Allocate(dstWidth, dstHeight, bands, source.IccProfile);

            var srcPtr = src.Pointer;
            var dstPtr = dst.Pointer;
            var srcRowBytes = src.RowBytes;
            var dstRowBytes = dst.RowBytes;
            var srcW = src.Width;
            var srcH = src.Height;

            var hLeftsP = hWeights.Lefts; var hCountsP = hWeights.Counts; var hOffsetsP = hWeights.Offsets; var hWP = hWeights.Weights;
            var vLeftsP = vWeights.Lefts; var vCountsP = vWeights.Counts; var vOffsetsP = vWeights.Offsets; var vWP = vWeights.Weights;

            // Strip-tiled execution: keep each strip's unmanaged scratch <= ~440 KB so allocators (ucrt/glibc/mimalloc)
            // serve it from fast recycled small-block arenas instead of hitting OS VirtualAlloc/mmap page-fault paths.
            var yScale = Math.Max(1.0, cropHeight / dstHeight);
            var maxRowsForBudget = Math.Max(1, (int)(440_000.0 / (dstRowBytes * yScale + 1)));
            var stripRows = Math.Clamp(maxRowsForBudget, 1, 128);
            if (dstHeight <= stripRows || (long)srcH * dstRowBytes <= 440 * 1024)
                stripRows = dstHeight;

            // A picture with alpha is filtered premultiplied. Each strip premultiplies the few source rows it is about to
            // read, into a scratch of four rows that stays in the cache, and only the columns the filter reads: a
            // premultiplied copy of the whole source would cost as much memory again as the source itself.
            int alphaFrom = 0, alphaTo = 0;
            if (hasAlpha)
            {
                alphaFrom = srcW;
                for (var dx = 0; dx < dstWidth; dx++)
                {
                    alphaFrom = Math.Min(alphaFrom, hLeftsP[dx]);
                    alphaTo = Math.Max(alphaTo, hLeftsP[dx] + ((hCountsP[dx] + 3) & ~3));
                }
                alphaTo = Math.Min(alphaTo, srcW);
            }

            var numStrips = (dstHeight + stripRows - 1) / stripRows;
            var totalWork = (long)srcW * srcH + (long)dstWidth * dstHeight;
            var token = Guard.Cancellation;

            if (parallel && numStrips >= 2 && totalWork >= 2_000_000)
            {
                var maxWorkers = Math.Min(numStrips, Math.Clamp(Environment.ProcessorCount, 2, 8));
                Parallel.For(0, numStrips, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = maxWorkers }, s =>
                {
                    var dy0 = s * stripRows;
                    var dy1 = Math.Min(dy0 + stripRows, dstHeight);
                    ProcessStrip(
                        srcPtr, srcW, srcRowBytes, dstPtr, dstWidth, dstRowBytes, bands,
                        dy0, dy1, hLeftsP, hCountsP, hOffsetsP, hWP, vLeftsP, vCountsP, vOffsetsP, vWP, token,
                        hasAlpha, alphaFrom, alphaTo);
                });
            }
            else
            {
                for (var s = 0; s < numStrips; s++)
                {
                    token.ThrowIfCancellationRequested();
                    var dy0 = s * stripRows;
                    var dy1 = Math.Min(dy0 + stripRows, dstHeight);
                    ProcessStrip(
                        srcPtr, srcW, srcRowBytes, dstPtr, dstWidth, dstRowBytes, bands,
                        dy0, dy1, hLeftsP, hCountsP, hOffsetsP, hWP, vLeftsP, vCountsP, vOffsetsP, vWP, token,
                        hasAlpha, alphaFrom, alphaTo);
                }
            }

            if (hasAlpha)
                UnpremultiplyInPlace(dst, parallel);

            var result = dst;
            dst = null;
            return result;
        }
        finally
        {
            dst?.Dispose();
        }
    }

    private static void ProcessStrip(
        byte* srcPtr, int srcW, int srcRowBytes,
        byte* dstPtr, int dstW, int dstRowBytes, int bands,
        int dy0, int dy1,
        int* hLefts, int* hCounts, int* hOffsets, short* hWeights,
        int* vLefts, int* vCounts, int* vOffsets, short* vWeights,
        CancellationToken token,
        bool premultiply, int alphaFrom, int alphaTo)
    {
        var syMin = vLefts[dy0];
        var syMax = vLefts[dy1 - 1] + vCounts[dy1 - 1];
        for (var dy = dy0; dy < dy1; dy++)
        {
            if (vLefts[dy] < syMin) syMin = vLefts[dy];
            var end = vLefts[dy] + vCounts[dy];
            if (end > syMax) syMax = end;
        }

        var tmpRows = syMax - syMin;
        var tmpBytesLong = (long)tmpRows * dstRowBytes;
        if (tmpBytesLong <= 0 || tmpBytesLong > 512L * 1024 * 1024)
            throw new ResourceLimitExceededException("Resizer intermediate strip exceeds memory limits.");
        var tmpBytes = (nuint)tmpBytesLong;
        byte* alphaRows = null;
        var tmpBuf = (byte*)NativeBuffers.Alloc(tmpBytes);
        try
        {
            if (premultiply) alphaRows = (byte*)NativeBuffers.Alloc((nuint)srcRowBytes * 4);

            // Horizontal pass for needed source rows [syMin..syMax), batched 4 rows at a time on AVX2
            // to amortize weight loads/broadcasts and break the vpmaddwd accumulator latency chain.
            var sy = syMin;
#if NET8_0_OR_GREATER
            if (Avx2.IsSupported && bands is 3 or 4)
            {
                var syEnd4 = syMax - 3;
                if (bands == 3)
                {
                    for (; sy < syEnd4; sy += 4)
                    {
                        if (((sy - syMin) & 63) == 0) token.ThrowIfCancellationRequested();
                        Horizontal4Rows3Avx2(
                            srcPtr + (nint)sy * srcRowBytes, srcRowBytes, srcW,
                            tmpBuf + (nint)(sy - syMin) * dstRowBytes, dstRowBytes, dstW,
                            hLefts, hCounts, hOffsets, hWeights);
                    }
                }
                else
                {
                    for (; sy < syEnd4; sy += 4)
                    {
                        if (((sy - syMin) & 63) == 0) token.ThrowIfCancellationRequested();
                        var rows4 = srcPtr + (nint)sy * srcRowBytes;
                        if (premultiply)
                        {
                            PremultiplyRows(rows4, alphaRows, srcRowBytes, 4, 4, alphaFrom, alphaTo);
                            rows4 = alphaRows;
                        }
                        Horizontal4Rows4Avx2(
                            rows4, srcRowBytes, srcW,
                            tmpBuf + (nint)(sy - syMin) * dstRowBytes, dstRowBytes, dstW,
                            hLefts, hCounts, hOffsets, hWeights);
                    }
                }
            }
#endif
            for (; sy < syMax; sy++)
            {
                if (((sy - syMin) & 63) == 0) token.ThrowIfCancellationRequested();
                var sRow = srcPtr + (nint)sy * srcRowBytes;
                if (premultiply)
                {
                    PremultiplyRows(sRow, alphaRows, srcRowBytes, 1, bands, alphaFrom, alphaTo);
                    sRow = alphaRows;
                }
                var tRow = tmpBuf + (nint)(sy - syMin) * dstRowBytes;
                HorizontalRow(sRow, srcW, tRow, dstW, bands, hLefts, hCounts, hOffsets, hWeights);
            }

            // Vertical pass for output rows [dy0..dy1)
            for (var dy = dy0; dy < dy1; dy++)
            {
                if (((dy - dy0) & 63) == 0) token.ThrowIfCancellationRequested();
                var top = vLefts[dy] - syMin;
                var count = vCounts[dy];
                var wPtr = vWeights + vOffsets[dy];
                var dRow = dstPtr + (nint)dy * dstRowBytes;
                VerticalRow(tmpBuf + (nint)top * dstRowBytes, dstRowBytes, count, wPtr, dRow);
            }
        }
        finally
        {
            NativeBuffers.Free(tmpBuf);
            NativeBuffers.Free(alphaRows);
        }
    }

    private static void HorizontalRow(
        byte* src, int srcW, byte* dst, int dstW, int bands,
        int* lefts, int* counts, int* offsets, short* weights)
    {
        switch (bands)
        {
            case 3:
                HorizontalRow3(src, srcW, dst, dstW, lefts, counts, offsets, weights);
                break;
            case 4:
                HorizontalRow4(src, srcW, dst, dstW, lefts, counts, offsets, weights);
                break;
            case 1:
                HorizontalRow1(src, dst, dstW, lefts, counts, offsets, weights);
                break;
            default:
                HorizontalRow2(src, dst, dstW, lefts, counts, offsets, weights);
                break;
        }
    }

#if NET8_0_OR_GREATER
    private static void Horizontal4Rows3Avx2(
        byte* src0, int srcRowBytes, int srcW,
        byte* dst0, int dstRowBytes, int dstW,
        int* lefts, int* counts, int* offsets, short* weights)
    {
        var src1 = src0 + srcRowBytes;
        var src2 = src1 + srcRowBytes;
        var src3 = src2 + srcRowBytes;
        var dst1 = dst0 + dstRowBytes;
        var dst2 = dst1 + dstRowBytes;
        var dst3 = dst2 + dstRowBytes;
        var srcSafeEnd = srcW - 6; // 6 RGB pixels = 18 bytes >= 16 bytes for safe 16-byte SIMD load
        var shufRgbPairs = Vector128.Create(
            (byte)0, 3, 1, 4, 2, 5, 0x80, 0x80,
            6, 9, 7, 10, 8, 11, 0x80, 0x80);
        var permWeights = Vector256.Create(0, 0, 0, 0, 1, 1, 1, 1);
        var roundVec = Vector128.Create(RoundHalf);
        var lastSafeWriteDx = dstW - 2; // 4-byte unaligned store at dx*3 stays inside dstRowBytes when dx <= dstW - 2

        for (var dx = 0; dx < dstW; dx++)
        {
            var left = lefts[dx];
            var count = counts[dx];
            var padded = (count + 3) & ~3;
            var w = weights + offsets[dx];
            var k = 0;

            if (left + padded - 4 <= srcSafeEnd)
            {
                // Full zero-tail AVX2 loop: weights are padded to a multiple of 4 with trailing zeros.
                var acc0 = Vector256<int>.Zero;
                var acc1 = Vector256<int>.Zero;
                var acc2 = Vector256<int>.Zero;
                var acc3 = Vector256<int>.Zero;
                var off = (nint)left * 3;
                for (; k < padded; k += 4, off += 12)
                {
                    var w64 = Vector256.Create(Unsafe.ReadUnaligned<ulong>(w + k)).AsInt32();
                    var wVec = Avx2.PermuteVar8x32(w64, permWeights).AsInt16();

                    var s0 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(Sse2.LoadVector128(src0 + off), shufRgbPairs));
                    var s1 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(Sse2.LoadVector128(src1 + off), shufRgbPairs));
                    var s2 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(Sse2.LoadVector128(src2 + off), shufRgbPairs));
                    var s3 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(Sse2.LoadVector128(src3 + off), shufRgbPairs));

                    acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(s0, wVec));
                    acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(s1, wVec));
                    acc2 = Avx2.Add(acc2, Avx2.MultiplyAddAdjacent(s2, wVec));
                    acc3 = Avx2.Add(acc3, Avx2.MultiplyAddAdjacent(s3, wVec));
                }

                var dOff = dx * 3;
                var sum0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(acc0.GetLower(), acc0.GetUpper()), roundVec), PrecisionBits);
                var sum1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(acc1.GetLower(), acc1.GetUpper()), roundVec), PrecisionBits);
                var sum2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(acc2.GetLower(), acc2.GetUpper()), roundVec), PrecisionBits);
                var sum3 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(acc3.GetLower(), acc3.GetUpper()), roundVec), PrecisionBits);

                var bytes = Sse2.PackUnsignedSaturate(Sse2.PackSignedSaturate(sum0, sum1), Sse2.PackSignedSaturate(sum2, sum3)).AsUInt32();
                var u0 = bytes.GetElement(0);
                var u1 = bytes.GetElement(1);
                var u2 = bytes.GetElement(2);
                var u3 = bytes.GetElement(3);

                if (dx <= lastSafeWriteDx)
                {
                    Unsafe.WriteUnaligned(dst0 + dOff, u0);
                    Unsafe.WriteUnaligned(dst1 + dOff, u1);
                    Unsafe.WriteUnaligned(dst2 + dOff, u2);
                    Unsafe.WriteUnaligned(dst3 + dOff, u3);
                }
                else
                {
                    dst0[dOff] = (byte)u0; dst0[dOff + 1] = (byte)(u0 >> 8); dst0[dOff + 2] = (byte)(u0 >> 16);
                    dst1[dOff] = (byte)u1; dst1[dOff + 1] = (byte)(u1 >> 8); dst1[dOff + 2] = (byte)(u1 >> 16);
                    dst2[dOff] = (byte)u2; dst2[dOff + 1] = (byte)(u2 >> 8); dst2[dOff + 2] = (byte)(u2 >> 16);
                    dst3[dOff] = (byte)u3; dst3[dOff + 1] = (byte)(u3 >> 8); dst3[dOff + 2] = (byte)(u3 >> 16);
                }
                continue;
            }

            // Right-edge fallback (last few pixels where a 16-byte load would pass row end).
            int r0 = RoundHalf, g0 = RoundHalf, b0 = RoundHalf;
            int r1 = RoundHalf, g1 = RoundHalf, b1 = RoundHalf;
            int r2 = RoundHalf, g2 = RoundHalf, b2 = RoundHalf;
            int r3 = RoundHalf, g3 = RoundHalf, b3 = RoundHalf;
            var spOff = (nint)left * 3;
            for (; k < count; k++, spOff += 3)
            {
                int wk = w[k];
                r0 += src0[spOff] * wk; g0 += src0[spOff + 1] * wk; b0 += src0[spOff + 2] * wk;
                r1 += src1[spOff] * wk; g1 += src1[spOff + 1] * wk; b1 += src1[spOff + 2] * wk;
                r2 += src2[spOff] * wk; g2 += src2[spOff + 1] * wk; b2 += src2[spOff + 2] * wk;
                r3 += src3[spOff] * wk; g3 += src3[spOff + 1] * wk; b3 += src3[spOff + 2] * wk;
            }
            var dpOff = dx * 3;
            dst0[dpOff] = ClampByte(r0 >> PrecisionBits); dst0[dpOff + 1] = ClampByte(g0 >> PrecisionBits); dst0[dpOff + 2] = ClampByte(b0 >> PrecisionBits);
            dst1[dpOff] = ClampByte(r1 >> PrecisionBits); dst1[dpOff + 1] = ClampByte(g1 >> PrecisionBits); dst1[dpOff + 2] = ClampByte(b1 >> PrecisionBits);
            dst2[dpOff] = ClampByte(r2 >> PrecisionBits); dst2[dpOff + 1] = ClampByte(g2 >> PrecisionBits); dst2[dpOff + 2] = ClampByte(b2 >> PrecisionBits);
            dst3[dpOff] = ClampByte(r3 >> PrecisionBits); dst3[dpOff + 1] = ClampByte(g3 >> PrecisionBits); dst3[dpOff + 2] = ClampByte(b3 >> PrecisionBits);
        }
    }

    private static void Horizontal4Rows4Avx2(
        byte* src0, int srcRowBytes, int srcW,
        byte* dst0, int dstRowBytes, int dstW,
        int* lefts, int* counts, int* offsets, short* weights)
    {
        var src1 = src0 + srcRowBytes;
        var src2 = src1 + srcRowBytes;
        var src3 = src2 + srcRowBytes;
        var dst1 = dst0 + dstRowBytes;
        var dst2 = dst1 + dstRowBytes;
        var dst3 = dst2 + dstRowBytes;
        var srcSafeEnd = srcW - 4;
        var shufRgbaPairs = Vector128.Create(
            (byte)0, 4, 1, 5, 2, 6, 3, 7,
            8, 12, 9, 13, 10, 14, 11, 15);
        var permWeights = Vector256.Create(0, 0, 0, 0, 1, 1, 1, 1);
        var roundVec = Vector128.Create(RoundHalf);

        for (var dx = 0; dx < dstW; dx++)
        {
            var left = lefts[dx];
            var count = counts[dx];
            var padded = (count + 3) & ~3;
            var w = weights + offsets[dx];
            var k = 0;

            if (left + padded - 4 <= srcSafeEnd)
            {
                var acc0 = Vector256<int>.Zero;
                var acc1 = Vector256<int>.Zero;
                var acc2 = Vector256<int>.Zero;
                var acc3 = Vector256<int>.Zero;
                var off = (nint)left * 4;
                for (; k < padded; k += 4, off += 16)
                {
                    var w64 = Vector256.Create(Unsafe.ReadUnaligned<ulong>(w + k)).AsInt32();
                    var wVec = Avx2.PermuteVar8x32(w64, permWeights).AsInt16();

                    var s0 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(Sse2.LoadVector128(src0 + off), shufRgbaPairs));
                    var s1 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(Sse2.LoadVector128(src1 + off), shufRgbaPairs));
                    var s2 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(Sse2.LoadVector128(src2 + off), shufRgbaPairs));
                    var s3 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(Sse2.LoadVector128(src3 + off), shufRgbaPairs));

                    acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(s0, wVec));
                    acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(s1, wVec));
                    acc2 = Avx2.Add(acc2, Avx2.MultiplyAddAdjacent(s2, wVec));
                    acc3 = Avx2.Add(acc3, Avx2.MultiplyAddAdjacent(s3, wVec));
                }

                var dOff = dx * 4;
                var sum0 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(acc0.GetLower(), acc0.GetUpper()), roundVec), PrecisionBits);
                var sum1 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(acc1.GetLower(), acc1.GetUpper()), roundVec), PrecisionBits);
                var sum2 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(acc2.GetLower(), acc2.GetUpper()), roundVec), PrecisionBits);
                var sum3 = Sse2.ShiftRightArithmetic(Sse2.Add(Sse2.Add(acc3.GetLower(), acc3.GetUpper()), roundVec), PrecisionBits);

                var bytes = Sse2.PackUnsignedSaturate(Sse2.PackSignedSaturate(sum0, sum1), Sse2.PackSignedSaturate(sum2, sum3)).AsUInt32();
                Unsafe.WriteUnaligned(dst0 + dOff, bytes.GetElement(0));
                Unsafe.WriteUnaligned(dst1 + dOff, bytes.GetElement(1));
                Unsafe.WriteUnaligned(dst2 + dOff, bytes.GetElement(2));
                Unsafe.WriteUnaligned(dst3 + dOff, bytes.GetElement(3));
                continue;
            }

            int r0 = RoundHalf, g0 = RoundHalf, b0 = RoundHalf, a0 = RoundHalf;
            int r1 = RoundHalf, g1 = RoundHalf, b1 = RoundHalf, a1 = RoundHalf;
            int r2 = RoundHalf, g2 = RoundHalf, b2 = RoundHalf, a2 = RoundHalf;
            int r3 = RoundHalf, g3 = RoundHalf, b3 = RoundHalf, a3 = RoundHalf;
            var spOff = (nint)left * 4;
            for (; k < count; k++, spOff += 4)
            {
                int wk = w[k];
                r0 += src0[spOff] * wk; g0 += src0[spOff + 1] * wk; b0 += src0[spOff + 2] * wk; a0 += src0[spOff + 3] * wk;
                r1 += src1[spOff] * wk; g1 += src1[spOff + 1] * wk; b1 += src1[spOff + 2] * wk; a1 += src1[spOff + 3] * wk;
                r2 += src2[spOff] * wk; g2 += src2[spOff + 1] * wk; b2 += src2[spOff + 2] * wk; a2 += src2[spOff + 3] * wk;
                r3 += src3[spOff] * wk; g3 += src3[spOff + 1] * wk; b3 += src3[spOff + 2] * wk; a3 += src3[spOff + 3] * wk;
            }
            var dpOff = dx * 4;
            dst0[dpOff] = ClampByte(r0 >> PrecisionBits); dst0[dpOff + 1] = ClampByte(g0 >> PrecisionBits); dst0[dpOff + 2] = ClampByte(b0 >> PrecisionBits); dst0[dpOff + 3] = ClampByte(a0 >> PrecisionBits);
            dst1[dpOff] = ClampByte(r1 >> PrecisionBits); dst1[dpOff + 1] = ClampByte(g1 >> PrecisionBits); dst1[dpOff + 2] = ClampByte(b1 >> PrecisionBits); dst1[dpOff + 3] = ClampByte(a1 >> PrecisionBits);
            dst2[dpOff] = ClampByte(r2 >> PrecisionBits); dst2[dpOff + 1] = ClampByte(g2 >> PrecisionBits); dst2[dpOff + 2] = ClampByte(b2 >> PrecisionBits); dst2[dpOff + 3] = ClampByte(a2 >> PrecisionBits);
            dst3[dpOff] = ClampByte(r3 >> PrecisionBits); dst3[dpOff + 1] = ClampByte(g3 >> PrecisionBits); dst3[dpOff + 2] = ClampByte(b3 >> PrecisionBits); dst3[dpOff + 3] = ClampByte(a3 >> PrecisionBits);
        }
    }
#endif

    private static void HorizontalRow3(
        byte* src, int srcW, byte* dst, int dstW,
        int* lefts, int* counts, int* offsets, short* weights)
    {
        var srcSafeEnd = srcW - 6; // 6 RGB pixels = 18 bytes >= 16 bytes for safe 16-byte SIMD load
#if NET8_0_OR_GREATER
        var useAvx2 = Avx2.IsSupported;
        var shufRgbPairs = Vector128.Create(
            (byte)0, 3, 1, 4, 2, 5, 0x80, 0x80,
            6, 9, 7, 10, 8, 11, 0x80, 0x80);
#endif
        for (var dx = 0; dx < dstW; dx++)
        {
            var left = lefts[dx];
            var count = counts[dx];
            var w = weights + offsets[dx];
            var k = 0;
            int r = RoundHalf, g = RoundHalf, b = RoundHalf;

#if NET8_0_OR_GREATER
            if (useAvx2 && count >= 4)
            {
                var acc = Vector256<int>.Zero;
                var simdEnd = count - 3;
                while (k < simdEnd && left + k <= srcSafeEnd)
                {
                    var raw = Sse2.LoadVector128(src + (nint)(left + k) * 3);
                    var pairs = Ssse3.Shuffle(raw, shufRgbPairs);
                    var shorts = Avx2.ConvertToVector256Int16(pairs);
                    var w01 = Unsafe.ReadUnaligned<int>(w + k);
                    var w23 = Unsafe.ReadUnaligned<int>(w + k + 2);
                    var wVec = Vector256.Create(Vector128.Create(w01), Vector128.Create(w23)).AsInt16();
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(shorts, wVec));
                    k += 4;
                }
                if (k > 0)
                {
                    var sum = Sse2.Add(acc.GetLower(), acc.GetUpper());
                    r += sum.GetElement(0);
                    g += sum.GetElement(1);
                    b += sum.GetElement(2);
                }
            }
#endif
            var sp = src + (nint)(left + k) * 3;
            for (; k < count; k++, sp += 3)
            {
                int wk = w[k];
                r += sp[0] * wk;
                g += sp[1] * wk;
                b += sp[2] * wk;
            }

            var dp = dst + dx * 3;
            dp[0] = ClampByte(r >> PrecisionBits);
            dp[1] = ClampByte(g >> PrecisionBits);
            dp[2] = ClampByte(b >> PrecisionBits);
        }
    }

    private static void HorizontalRow4(
        byte* src, int srcW, byte* dst, int dstW,
        int* lefts, int* counts, int* offsets, short* weights)
    {
        var srcSafeEnd = srcW - 4;
#if NET8_0_OR_GREATER
        var useAvx2 = Avx2.IsSupported;
        var shufRgbaPairs = Vector128.Create(
            (byte)0, 4, 1, 5, 2, 6, 3, 7,
            8, 12, 9, 13, 10, 14, 11, 15);
#endif
        for (var dx = 0; dx < dstW; dx++)
        {
            var left = lefts[dx];
            var count = counts[dx];
            var w = weights + offsets[dx];
            var k = 0;
            int r = RoundHalf, g = RoundHalf, b = RoundHalf, a = RoundHalf;

#if NET8_0_OR_GREATER
            if (useAvx2 && count >= 4)
            {
                var acc = Vector256<int>.Zero;
                var simdEnd = count - 3;
                while (k < simdEnd && left + k <= srcSafeEnd)
                {
                    var raw = Sse2.LoadVector128(src + (nint)(left + k) * 4);
                    var pairs = Ssse3.Shuffle(raw, shufRgbaPairs);
                    var shorts = Avx2.ConvertToVector256Int16(pairs);
                    var w01 = Unsafe.ReadUnaligned<int>(w + k);
                    var w23 = Unsafe.ReadUnaligned<int>(w + k + 2);
                    var wVec = Vector256.Create(Vector128.Create(w01), Vector128.Create(w23)).AsInt16();
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(shorts, wVec));
                    k += 4;
                }
                if (k > 0)
                {
                    var sum = Sse2.Add(acc.GetLower(), acc.GetUpper());
                    r += sum.GetElement(0);
                    g += sum.GetElement(1);
                    b += sum.GetElement(2);
                    a += sum.GetElement(3);
                }
            }
#endif
            var sp = src + (nint)(left + k) * 4;
            for (; k < count; k++, sp += 4)
            {
                int wk = w[k];
                r += sp[0] * wk;
                g += sp[1] * wk;
                b += sp[2] * wk;
                a += sp[3] * wk;
            }

            var dp = dst + dx * 4;
            dp[0] = ClampByte(r >> PrecisionBits);
            dp[1] = ClampByte(g >> PrecisionBits);
            dp[2] = ClampByte(b >> PrecisionBits);
            dp[3] = ClampByte(a >> PrecisionBits);
        }
    }

    private static void HorizontalRow1(
        byte* src, byte* dst, int dstW,
        int* lefts, int* counts, int* offsets, short* weights)
    {
        for (var dx = 0; dx < dstW; dx++)
        {
            var left = lefts[dx];
            var count = counts[dx];
            var w = weights + offsets[dx];
            var acc = RoundHalf;
            var sp = src + left;
            var k = 0;
#if NET8_0_OR_GREATER
            if (Avx2.IsSupported && count >= 16)
            {
                var vAcc = Vector256<int>.Zero;
                for (; k <= count - 16; k += 16)
                {
                    var px = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(sp + k));
                    var wv = Avx.LoadVector256(w + k);
                    vAcc = Avx2.Add(vAcc, Avx2.MultiplyAddAdjacent(px, wv));
                }
                var sum128 = Sse2.Add(vAcc.GetLower(), vAcc.GetUpper());
                sum128 = Sse2.Add(sum128, Sse2.Shuffle(sum128, 0b01_00_11_10));
                sum128 = Sse2.Add(sum128, Sse2.Shuffle(sum128, 0b00_00_00_01));
                acc += sum128.ToScalar();
            }
#endif
            for (; k < count; k++)
                acc += sp[k] * w[k];
            dst[dx] = ClampByte(acc >> PrecisionBits);
        }
    }

    private static void HorizontalRow2(
        byte* src, byte* dst, int dstW,
        int* lefts, int* counts, int* offsets, short* weights)
    {
        for (var dx = 0; dx < dstW; dx++)
        {
            var left = lefts[dx];
            var count = counts[dx];
            var w = weights + offsets[dx];
            int c0 = RoundHalf, c1 = RoundHalf;
            var sp = src + (nint)left * 2;
            for (var k = 0; k < count; k++, sp += 2)
            {
                int wk = w[k];
                c0 += sp[0] * wk;
                c1 += sp[1] * wk;
            }
            var dp = dst + dx * 2;
            dp[0] = ClampByte(c0 >> PrecisionBits);
            dp[1] = ClampByte(c1 >> PrecisionBits);
        }
    }

    private static void VerticalRow(byte* rowsBase, int rowBytes, int count, short* weights, byte* dst)
    {
        var x = 0;
#if NET8_0_OR_GREATER
        if (Avx512BW.IsSupported && rowBytes >= 64)
        {
            var round512 = Vector512.Create(RoundHalf);
            var permDeinterleave = Vector512.Create(0UL, 2UL, 4UL, 6UL, 1UL, 3UL, 5UL, 7UL);
            var limit64 = rowBytes - 63;
            for (; x < limit64; x += 64)
            {
                var acc0 = round512;
                var acc1 = round512;
                var acc2 = round512;
                var acc3 = round512;
                var k = 0;
                for (; k <= count - 2; k += 2)
                {
                    var wPair = Vector512.Create(Unsafe.ReadUnaligned<int>(weights + k)).AsInt16();
                    var r0 = rowsBase + (nint)k * rowBytes + x;
                    var r1 = r0 + rowBytes;
                    var a0 = Avx512BW.ConvertToVector512Int16(Avx.LoadVector256(r0));
                    var a1 = Avx512BW.ConvertToVector512Int16(Avx.LoadVector256(r1));
                    var b0 = Avx512BW.ConvertToVector512Int16(Avx.LoadVector256(r0 + 32));
                    var b1 = Avx512BW.ConvertToVector512Int16(Avx.LoadVector256(r1 + 32));
                    acc0 = Avx512F.Add(acc0, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(a0, a1), wPair));
                    acc1 = Avx512F.Add(acc1, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(a0, a1), wPair));
                    acc2 = Avx512F.Add(acc2, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(b0, b1), wPair));
                    acc3 = Avx512F.Add(acc3, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(b0, b1), wPair));
                }
                if (k < count)
                {
                    var wLast = Vector512.Create((int)(ushort)weights[k]).AsInt16();
                    var r0 = rowsBase + (nint)k * rowBytes + x;
                    var a0 = Avx512BW.ConvertToVector512Int16(Avx.LoadVector256(r0));
                    var b0 = Avx512BW.ConvertToVector512Int16(Avx.LoadVector256(r0 + 32));
                    acc0 = Avx512F.Add(acc0, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(a0, Vector512<short>.Zero), wLast));
                    acc1 = Avx512F.Add(acc1, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(a0, Vector512<short>.Zero), wLast));
                    acc2 = Avx512F.Add(acc2, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(b0, Vector512<short>.Zero), wLast));
                    acc3 = Avx512F.Add(acc3, Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(b0, Vector512<short>.Zero), wLast));
                }

                var p0 = Avx512BW.PackSignedSaturate(Avx512F.ShiftRightArithmetic(acc0, PrecisionBits), Avx512F.ShiftRightArithmetic(acc1, PrecisionBits));
                var p1 = Avx512BW.PackSignedSaturate(Avx512F.ShiftRightArithmetic(acc2, PrecisionBits), Avx512F.ShiftRightArithmetic(acc3, PrecisionBits));
                var u0 = Avx512BW.PackUnsignedSaturate(p0, p1);
                var ordered = Avx512F.PermuteVar8x64(u0.AsUInt64(), permDeinterleave).AsByte();
                Avx512F.Store(dst + x, ordered);
            }
        }
        if (Avx2.IsSupported && rowBytes - x >= 16)
        {
            var round = Vector256.Create(RoundHalf);
            var limit32 = rowBytes - 31;
            for (; x < limit32; x += 32)
            {
                var acc0 = round;
                var acc1 = round;
                var acc2 = round;
                var acc3 = round;
                var k = 0;
                for (; k <= count - 2; k += 2)
                {
                    var wPair = Vector256.Create(Unsafe.ReadUnaligned<int>(weights + k)).AsInt16();
                    var r0 = rowsBase + (nint)k * rowBytes + x;
                    var r1 = r0 + rowBytes;
                    var a0 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(r0));
                    var a1 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(r1));
                    var b0 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(r0 + 16));
                    var b1 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(r1 + 16));
                    acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a0, a1), wPair));
                    acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a0, a1), wPair));
                    acc2 = Avx2.Add(acc2, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(b0, b1), wPair));
                    acc3 = Avx2.Add(acc3, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(b0, b1), wPair));
                }
                if (k < count)
                {
                    var wLast = Vector256.Create((int)(ushort)weights[k]).AsInt16();
                    var r0 = rowsBase + (nint)k * rowBytes + x;
                    var a0 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(r0));
                    var b0 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(r0 + 16));
                    acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a0, Vector256<short>.Zero), wLast));
                    acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a0, Vector256<short>.Zero), wLast));
                    acc2 = Avx2.Add(acc2, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(b0, Vector256<short>.Zero), wLast));
                    acc3 = Avx2.Add(acc3, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(b0, Vector256<short>.Zero), wLast));
                }

                var p0 = Avx2.PackSignedSaturate(Avx2.ShiftRightArithmetic(acc0, PrecisionBits), Avx2.ShiftRightArithmetic(acc1, PrecisionBits));
                var p1 = Avx2.PackSignedSaturate(Avx2.ShiftRightArithmetic(acc2, PrecisionBits), Avx2.ShiftRightArithmetic(acc3, PrecisionBits));
                var u0 = Avx2.PackUnsignedSaturate(p0, p1);
                // PackSignedSaturate/PackUnsignedSaturate are in-lane: lane0=[0..7,16..23], lane1=[8..15,24..31].
                // De-interleave with Permute4x64(0xD8 = 0,2,1,3) -> [0..7, 8..15, 16..23, 24..31].
                var ordered = Avx2.Permute4x64(u0.AsUInt64(), 0b11_01_10_00).AsByte();
                Avx.Store(dst + x, ordered);
            }

            var limit = rowBytes - 15;
            for (; x < limit; x += 16)
            {
                var accLo = round;
                var accHi = round;
                var k = 0;
                for (; k <= count - 2; k += 2)
                {
                    var wPair = Vector256.Create(Unsafe.ReadUnaligned<int>(weights + k)).AsInt16();
                    var v0 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(rowsBase + (nint)k * rowBytes + x));
                    var v1 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(rowsBase + (nint)(k + 1) * rowBytes + x));
                    var lo = Avx2.UnpackLow(v0, v1);
                    var hi = Avx2.UnpackHigh(v0, v1);
                    accLo = Avx2.Add(accLo, Avx2.MultiplyAddAdjacent(lo, wPair));
                    accHi = Avx2.Add(accHi, Avx2.MultiplyAddAdjacent(hi, wPair));
                }
                if (k < count)
                {
                    var wLast = Vector256.Create((int)(ushort)weights[k]).AsInt16();
                    var v0 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(rowsBase + (nint)k * rowBytes + x));
                    var lo = Avx2.UnpackLow(v0, Vector256<short>.Zero);
                    var hi = Avx2.UnpackHigh(v0, Vector256<short>.Zero);
                    accLo = Avx2.Add(accLo, Avx2.MultiplyAddAdjacent(lo, wLast));
                    accHi = Avx2.Add(accHi, Avx2.MultiplyAddAdjacent(hi, wLast));
                }
                var sLo = Avx2.ShiftRightArithmetic(accLo, PrecisionBits);
                var sHi = Avx2.ShiftRightArithmetic(accHi, PrecisionBits);
                var packed16 = Avx2.PackSignedSaturate(sLo, sHi);
                var packed8 = Avx2.PackUnsignedSaturate(packed16, packed16);
                var ordered = Avx2.Permute4x64(packed8.AsUInt64(), 0b_11_01_10_00).AsByte();
                Sse2.Store(dst + x, ordered.GetLower());
            }
        }
        else if (AdvSimd.IsSupported && rowBytes >= 8)
        {
            var round = Vector128.Create(RoundHalf);
            var limit = rowBytes - 7;
            for (; x < limit; x += 8)
            {
                var accLo = round;
                var accHi = round;
                for (var k = 0; k < count; k++)
                {
                    var wk = Vector128.Create((int)weights[k]);
                    var v8 = AdvSimd.LoadVector64(rowsBase + (nint)k * rowBytes + x);
                    var v16 = AdvSimd.ZeroExtendWideningLower(v8);
                    var v32Lo = AdvSimd.ZeroExtendWideningLower(v16.GetLower()).AsInt32();
                    var v32Hi = AdvSimd.ZeroExtendWideningUpper(v16).AsInt32();
                    accLo = AdvSimd.Add(accLo, AdvSimd.Multiply(v32Lo, wk));
                    accHi = AdvSimd.Add(accHi, AdvSimd.Multiply(v32Hi, wk));
                }
                var sLo = AdvSimd.ShiftRightArithmetic(accLo, PrecisionBits);
                var sHi = AdvSimd.ShiftRightArithmetic(accHi, PrecisionBits);
                var p16 = AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(sLo), sHi);
                var p8 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(p16);
                AdvSimd.Store(dst + x, p8);
            }
        }
#endif
        for (; x < rowBytes; x++)
        {
            var acc = RoundHalf;
            for (var k = 0; k < count; k++)
                acc += rowsBase[(nint)k * rowBytes + x] * weights[k];
            dst[x] = ClampByte(acc >> PrecisionBits);
        }
    }

    private static WeightTable BuildWeights(int srcLen, double cropStart, double cropLen, int dstLen)
    {
        var scale = cropLen / dstLen;
        var filterScale = Math.Max(1.0, scale);
        var invFilterScale = 1.0 / filterScale;
        var support = 3.0 * filterScale;

        var maxTapsLong = (Math.Min((long)srcLen, (long)Math.Ceiling(2.0 * support) + 4L) + 3L) & ~3L;
        var totalWeightSlots = (long)dstLen * maxTapsLong + 4L;
        var totalBytes = (long)dstLen * 3 * sizeof(int) + totalWeightSlots * sizeof(short);
        if (maxTapsLong <= 0 || maxTapsLong > int.MaxValue || totalWeightSlots > int.MaxValue || totalBytes > 256L * 1024 * 1024)
            throw new ResourceLimitExceededException("Resizer weight table exceeds memory limits.");
        var maxTaps = (int)maxTapsLong;
        var mem = (byte*)NativeBuffers.Alloc((nuint)totalBytes);
        var lefts = (int*)mem;
        var counts = lefts + dstLen;
        var offsets = counts + dstLen;
        var weights = (short*)(offsets + dstLen);

        double* heapBuf = null;
        Span<double> stackBuf = maxTaps <= 256 ? stackalloc double[maxTaps] : default;
        if (maxTaps > 256) heapBuf = (double*)NativeBuffers.Alloc((nuint)((long)maxTaps * sizeof(double)));

        try
        {
            var buf = heapBuf != null ? new Span<double>(heapBuf, maxTaps) : stackBuf;
            var wPos = 0;

            for (var d = 0; d < dstLen; d++)
            {
                var center = cropStart + (d + 0.5) * scale;
                var left = (int)Math.Clamp(Math.Ceiling(center - support - 0.5), 0.0, srcLen - 1.0);
                var right = (int)Math.Clamp(Math.Floor(center + support - 0.5), (double)left, srcLen - 1.0);
                var count = Math.Min(maxTaps, right - left + 1);

                double sum = 0;
                for (var k = 0; k < count; k++)
                {
                    var w = Lanczos3((left + k + 0.5 - center) * invFilterScale);
                    buf[k] = w;
                    sum += w;
                }

                lefts[d] = left;
                counts[d] = count;
                offsets[d] = wPos;

                if (sum == 0)
                {
                    for (var k = 0; k < count; k++) weights[wPos + k] = 0;
                    weights[wPos + count / 2] = ScaleOne;
                }
                else
                {
                    var invSum = ScaleOne / sum;
                    var intSum = 0;
                    var maxIdx = 0;
                    var maxAbs = -1.0;
                    for (var k = 0; k < count; k++)
                    {
                        var scaled = buf[k] * invSum;
                        var q = (short)Math.Clamp((int)Math.Round(scaled), short.MinValue, short.MaxValue);
                        weights[wPos + k] = q;
                        intSum += q;
                        var a = Math.Abs(scaled);
                        if (a > maxAbs) { maxAbs = a; maxIdx = k; }
                    }
                    // Fix rounding error on the dominant tap so flat colours stay exact.
                    weights[wPos + maxIdx] = (short)(weights[wPos + maxIdx] + (ScaleOne - intSum));
                }
                var padded = (count + 3) & ~3;
                for (var k = count; k < padded; k++) weights[wPos + k] = 0;
                wPos += padded;
            }

            // Trailing zero padding so 4-short SIMD loads never read out of bounds.
            for (var i = 0; i < 4; i++) weights[wPos + i] = 0;
            return new WeightTable(mem, lefts, counts, offsets, weights);
        }
        catch
        {
            NativeBuffers.Free(mem);
            throw;
        }
        finally
        {
            NativeBuffers.Free(heapBuf);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Lanczos3(double x)
    {
        var ax = Math.Abs(x);
        if (ax < 1e-9) return 1.0;
        if (ax >= 3.0) return 0.0;
        var px = Math.PI * ax;
        var px3 = px / 3.0;
        return (Math.Sin(px) * Math.Sin(px3)) / (px * px3);
    }

    /// <summary>
    /// Writes columns <paramref name="from"/> to <paramref name="to"/> of <paramref name="rows"/> rows to
    /// <paramref name="dst"/>, each colour multiplied by its alpha and rounded to nearest: <c>(c * a + 127) / 255</c>.
    /// The rows keep their place: <paramref name="dst"/> has the layout of <paramref name="src"/>, and what lies outside
    /// the columns is left as it was.
    /// </summary>
    internal static void PremultiplyRows(byte* src, byte* dst, int rowBytes, int rows, int bands, int from, int to)
    {
        for (var y = 0; y < rows; y++, src += rowBytes, dst += rowBytes)
        {
            var x = from;
            if (bands == 4)
            {
                var s = src + (nint)x * 4;
                var d = dst + (nint)x * 4;
#if NET8_0_OR_GREATER
                if (Avx2.IsSupported)
                {
                    // round(v / 255) for v up to 255 * 255 is (v + 128 + ((v + 128) >> 8)) >> 8, which never leaves 16 bits;
                    // the alpha itself is multiplied by 255 and so comes out unchanged
                    var zero = Vector256<byte>.Zero;
                    var opaque = Vector256.Create((ushort)255);
                    var half = Vector256.Create((ushort)128);
                    for (; x <= to - 8; x += 8, s += 32, d += 32)
                    {
                        var pixels = Avx.LoadVector256(s);
                        var low = Avx2.UnpackLow(pixels, zero).AsUInt16();
                        var high = Avx2.UnpackHigh(pixels, zero).AsUInt16();
                        var alphaLow = Avx2.Blend(Avx2.ShuffleHigh(Avx2.ShuffleLow(low, 0xFF), 0xFF), opaque, 0x88);
                        var alphaHigh = Avx2.Blend(Avx2.ShuffleHigh(Avx2.ShuffleLow(high, 0xFF), 0xFF), opaque, 0x88);
                        low = Avx2.Add(Avx2.MultiplyLow(low, alphaLow), half);
                        high = Avx2.Add(Avx2.MultiplyLow(high, alphaHigh), half);
                        low = Avx2.ShiftRightLogical(Avx2.Add(low, Avx2.ShiftRightLogical(low, 8)), 8);
                        high = Avx2.ShiftRightLogical(Avx2.Add(high, Avx2.ShiftRightLogical(high, 8)), 8);
                        Avx.Store(d, Avx2.PackUnsignedSaturate(low.AsInt16(), high.AsInt16()));
                    }
                }
#endif
                for (; x < to; x++, s += 4, d += 4)
                {
                    int a = s[3];
                    if (a == 255) { *(uint*)d = *(uint*)s; }
                    else if (a == 0) { *(uint*)d = 0; }
                    else
                    {
                        d[0] = (byte)((s[0] * a + 127) / 255);
                        d[1] = (byte)((s[1] * a + 127) / 255);
                        d[2] = (byte)((s[2] * a + 127) / 255);
                        d[3] = (byte)a;
                    }
                }
            }
            else
            {
                var s = src + (nint)x * 2;
                var d = dst + (nint)x * 2;
                for (; x < to; x++, s += 2, d += 2)
                {
                    int a = s[1];
                    d[0] = a == 255 ? s[0] : a == 0 ? (byte)0 : (byte)((s[0] * a + 127) / 255);
                    d[1] = (byte)a;
                }
            }
        }
    }

    private static void UnpremultiplyInPlace(PixelBuffer buf, bool parallel)
    {
        var pBase = buf.Pointer;
        var rowBytes = buf.RowBytes;
        var bands = buf.Bands;
        var w = buf.Width;
        var h = buf.Height;

        void DoRow(int y)
        {
            var p = pBase + (nint)y * rowBytes;
            if (bands == 4)
            {
                for (var x = 0; x < w; x++, p += 4)
                {
                    int a = p[3];
                    if (a == 255) continue;
                    if (a == 0) { *(uint*)p = 0; continue; }
                    var half = a >> 1;
                    p[0] = (byte)Math.Min(255, (p[0] * 255 + half) / a);
                    p[1] = (byte)Math.Min(255, (p[1] * 255 + half) / a);
                    p[2] = (byte)Math.Min(255, (p[2] * 255 + half) / a);
                }
            }
            else
            {
                for (var x = 0; x < w; x++, p += 2)
                {
                    int a = p[1];
                    if (a == 255) continue;
                    p[0] = a == 0 ? (byte)0 : (byte)Math.Min(255, (p[0] * 255 + (a >> 1)) / a);
                }
            }
        }

        var token = Guard.Cancellation;
        if (parallel && (long)w * h >= 262_144)
            Parallel.For(0, h, new ParallelOptions { CancellationToken = token }, DoRow);
        else
        {
            for (var y = 0; y < h; y++)
            {
                if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                DoRow(y);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int value) => (uint)value <= 255u ? (byte)value : value < 0 ? (byte)0 : (byte)255;
}
