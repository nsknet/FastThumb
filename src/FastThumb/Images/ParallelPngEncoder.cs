using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace FastThumb.Images;

/// <summary>
/// Pure-C# RFC-1950 multi-stripe PNG encoder with SIMD "Up" row filtering, SIMD Adler-32,
/// slicing-by-8 CRC-32, and mathematical Adler-32/CRC-32 combining.
/// <para>
/// Stripe buffers are held in transient unmanaged memory (<c>NativeMemory</c>) and freed immediately after assembly,
/// avoiding both LOH allocations and <c>ArrayPool.Shared</c> working-set retention under high concurrency.
/// On .NET 11, uses thread-local <c>DeflateEncoder</c> with <c>Reset()</c> (zero Stream allocations,
/// reusing the ~260 KB zlib-ng compressor state across stripes and files).
/// On .NET 8/10, uses <c>DeflateStream</c> writing directly into unmanaged memory (zlib-ng on .NET 9+).
/// On .NET Framework / .NET 6, reports <see cref="IsSupported"/> = <c>false</c> so libvips handles PNG saving.
/// </para>
/// </summary>
internal static unsafe class ParallelPngEncoder
{
#if NET8_0_OR_GREATER
    public static bool IsSupported => true;
#else
    public static bool IsSupported => false;
#endif

#if NET11_0_OR_GREATER
    [ThreadStatic] private static (int Level, DeflateEncoder Encoder)? t_deflateEncoder;
    [ThreadStatic] private static ZLibEncoder? t_iccEncoder;
#endif

    public static PngFilter ResolveFilter(PngFilter filter, bool isPicture) =>
        filter switch
        {
            PngFilter.Auto => isPicture ? PngFilter.Up : PngFilter.None,
            _ => filter,
        };

#if NET8_0_OR_GREATER
    private static readonly uint[,] CrcTables = BuildCrcTables();

    /// <summary>Transient growable unmanaged byte buffer (zero LOH, zero ArrayPool retention, freed immediately).</summary>
    private struct NativeByteBuffer : IDisposable
    {
        public byte* Ptr;
        public int Length;
        public int Capacity;

        public NativeByteBuffer(int initialCapacity)
        {
            Capacity = Math.Max(4096, initialCapacity);
            Ptr = (byte*)NativeMemory.Alloc((nuint)Capacity);
            Length = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnsureSpace(int needed)
        {
            if (Capacity - Length >= needed) return;
            Grow(needed);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Grow(int needed)
        {
            var nextLong = Math.Max((long)Capacity + (Capacity >> 1) + 4096L, (long)Length + needed);
            if (nextLong <= 0 || nextLong > int.MaxValue)
                throw new InvalidDataException("Compressed PNG buffer exceeds 2 GiB.");
            var next = (int)nextLong;
            Ptr = (byte*)NativeMemory.Realloc(Ptr, (nuint)next);
            Capacity = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<byte> FreeSpan() => new(Ptr + Length, Capacity - Length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> WrittenSpan() => new(Ptr, Length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty) return;
            EnsureSpace(data.Length);
            data.CopyTo(new Span<byte>(Ptr + Length, data.Length));
            Length += data.Length;
        }

        public void Dispose()
        {
            if (Ptr != null)
            {
                NativeMemory.Free(Ptr);
                Ptr = null;
            }
            Length = 0;
            Capacity = 0;
        }
    }

#if !NET11_0_OR_GREATER
    /// <summary>Zero-LOH write-only stream backed directly by <see cref="NativeByteBuffer"/> for .NET 8/10 DeflateStream.</summary>
    private sealed class NativeWriteStream(int initialCapacity) : Stream
    {
        private NativeByteBuffer _buffer = new(initialCapacity);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _buffer.Length;
        public override long Position { get => _buffer.Length; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => _buffer.Append(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => _buffer.Append(buffer);
        public override void WriteByte(byte value)
        {
            _buffer.EnsureSpace(1);
            _buffer.Ptr[_buffer.Length++] = value;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public NativeByteBuffer Detach()
        {
            var buf = _buffer;
            _buffer = default;
            return buf;
        }

        protected override void Dispose(bool disposing)
        {
            _buffer.Dispose();
            base.Dispose(disposing);
        }
    }
#endif

    /// <summary>The PNG as an array; <paramref name="dpi"/> is written as its resolution (pHYs) when given.</summary>
    public static byte[] Encode(PixelBuffer picture, int level, PngFilter filter, bool parallel, double? dpi = null)
    {
        using var prepared = Prepare(picture, level, filter, parallel, dpi);
        var outBuf = GC.AllocateUninitializedArray<byte>(prepared.TotalLength);
        prepared.WriteToSpan(outBuf);
        return outBuf;
    }

    /// <summary>
    /// Encodes the PNG directly into unmanaged memory (<see cref="UnmanagedMemoryOwner"/>), avoiding any
    /// Large Object Heap allocation for multi-megabyte outputs. Caller owns and must dispose the returned handle.
    /// </summary>
    public static UnmanagedMemoryOwner EncodeOwned(PixelBuffer picture, int level, PngFilter filter, bool parallel)
    {
        using var prepared = Prepare(picture, level, filter, parallel);
        var owner = new UnmanagedMemoryOwner(prepared.TotalLength);
        try
        {
            prepared.WriteToSpan(owner.GetSpan());
            return owner;
        }
        catch
        {
            ((IDisposable)owner).Dispose();
            throw;
        }
    }

    /// <summary>
    /// Streams the encoded PNG directly to <paramref name="destination"/>, freeing each compressed stripe as it is
    /// written (zero LOH allocation and zero full-output buffer). Returns the total number of bytes written.
    /// </summary>
    public static long EncodeToStream(PixelBuffer picture, int level, PngFilter filter, bool parallel, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using var prepared = Prepare(picture, level, filter, parallel);
        return prepared.WriteToStream(destination);
    }

    private struct StripeResult
    {
        public NativeByteBuffer Buffer;
        public uint Adler;
        public int UncompressedLength;
        public uint Crc;
    }

    private struct PreparedPng : IDisposable
    {
        public byte[] Head;
        public StripeResult[] Stripes;
        public int ActualStripes;
        public int IdatLength;
        public uint Adler;
        public uint IdatCrc;
        public (byte B0, byte B1) ZlibHdr;

        public int TotalLength => Head.Length + 12 + IdatLength + 12;

        public void WriteToSpan(Span<byte> dest)
        {
            Head.AsSpan().CopyTo(dest);
            var pos = Head.Length;
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(pos), (uint)IdatLength);
            pos += 4;
            dest[pos++] = (byte)'I'; dest[pos++] = (byte)'D'; dest[pos++] = (byte)'A'; dest[pos++] = (byte)'T';
            dest[pos++] = ZlibHdr.B0; dest[pos++] = ZlibHdr.B1;
            for (var i = 0; i < ActualStripes; i++)
            {
                var span = Stripes[i].Buffer.WrittenSpan();
                span.CopyTo(dest.Slice(pos));
                pos += span.Length;
                Stripes[i].Buffer.Dispose();
            }
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(pos), Adler);
            pos += 4;
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(pos), IdatCrc);
            pos += 4;
            WriteIend(dest.Slice(pos));
        }

        public long WriteToStream(Stream destination)
        {
            destination.Write(Head);
            Span<byte> idatHead = stackalloc byte[10];
            BinaryPrimitives.WriteUInt32BigEndian(idatHead, (uint)IdatLength);
            idatHead[4] = (byte)'I'; idatHead[5] = (byte)'D'; idatHead[6] = (byte)'A'; idatHead[7] = (byte)'T';
            idatHead[8] = ZlibHdr.B0; idatHead[9] = ZlibHdr.B1;
            destination.Write(idatHead);
            for (var i = 0; i < ActualStripes; i++)
            {
                destination.Write(Stripes[i].Buffer.WrittenSpan());
                Stripes[i].Buffer.Dispose();
            }
            Span<byte> tail = stackalloc byte[20];
            BinaryPrimitives.WriteUInt32BigEndian(tail, Adler);
            BinaryPrimitives.WriteUInt32BigEndian(tail.Slice(4), IdatCrc);
            WriteIend(tail.Slice(8));
            destination.Write(tail);
            return TotalLength;
        }

        public void Dispose()
        {
            if (Stripes == null) return;
            for (var i = 0; i < ActualStripes; i++)
                Stripes[i].Buffer.Dispose();
        }
    }

    private static PreparedPng Prepare(PixelBuffer picture, int level, PngFilter filter, bool parallel, double? dpi = null)
    {
        Guard.Check();
        var effectiveFilter = level == 0 ? PngFilter.None : filter;
        byte colorType = picture.Bands switch
        {
            1 => 0,
            2 => 4,
            3 => 2,
            _ => 6,
        };

        var width = picture.Width;
        var height = picture.Height;
        var rowBytes = picture.RowBytes;
        var rawBytes = (long)(rowBytes + 1) * height;
        var head = BuildHeader(width, height, colorType, picture.IccProfile, dpi);

        var maxStripes = Math.Clamp(Environment.ProcessorCount, 2, 16);
        int stripeCount;
        if (parallel && level > 0 && height >= 64)
        {
            if (effectiveFilter == PngFilter.None)
            {
                // Document pages compress ~10x faster per byte than photos; avoid spinning 16 tiny 0.2 ms tasks.
                stripeCount = rawBytes >= 2 * 1024 * 1024
                    ? Math.Min(Math.Clamp((int)(rawBytes / (2 * 1024 * 1024)), 2, Math.Min(maxStripes, 6)), height / 16)
                    : 1;
            }
            else
            {
                stripeCount = rawBytes >= 512 * 1024
                    ? Math.Min(Math.Clamp((int)(rawBytes / (512 * 1024)), 2, maxStripes), height / 16)
                    : 1;
            }
        }
        else
        {
            stripeCount = 1;
        }

        var up = effectiveFilter == PngFilter.Up;
        var srcPtr = picture.Pointer;
        var zlibHdr = ZlibHeader(level);
        Span<byte> prefix = [(byte)'I', (byte)'D', (byte)'A', (byte)'T', zlibHdr.B0, zlibHdr.B1];

        if (stripeCount <= 1)
        {
            var results = new StripeResult[1];
            var (deflated, adler) = CompressStripe(srcPtr, rowBytes, 0, height, level, up, isLast: true, Guard.Cancellation);
            try
            {
                long idatLenLong = 2L + deflated.Length + 4L;
                if (idatLenLong > int.MaxValue || (long)head.Length + 12 + idatLenLong + 12 > int.MaxValue)
                    throw new InvalidDataException("PNG output exceeds 2 GiB.");
                var crc = Crc32(prefix);
                crc = Crc32Combine(crc, Crc32(deflated.WrittenSpan()), deflated.Length);
                Span<byte> adlerBe = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(adlerBe, adler);
                crc = Crc32Combine(crc, Crc32(adlerBe), 4);
                results[0] = new StripeResult { Buffer = deflated, Adler = adler, UncompressedLength = (int)rawBytes, Crc = 0 };
                return new PreparedPng
                {
                    Head = head,
                    Stripes = results,
                    ActualStripes = 1,
                    IdatLength = (int)idatLenLong,
                    Adler = adler,
                    IdatCrc = crc,
                    ZlibHdr = zlibHdr,
                };
            }
            catch
            {
                deflated.Dispose();
                throw;
            }
        }

        var rowsPerStripe = (height + stripeCount - 1) / stripeCount;
        var ranges = new (int Y0, int Y1)[stripeCount];
        var actualStripes = 0;
        for (var y = 0; y < height; y += rowsPerStripe)
            ranges[actualStripes++] = (y, Math.Min(y + rowsPerStripe, height));

        var lastIdx = actualStripes - 1;
        var parallelResults = new StripeResult[actualStripes];
        var token = Guard.Cancellation;
        try
        {
            Parallel.For(0, actualStripes, new ParallelOptions { CancellationToken = token }, idx =>
            {
                token.ThrowIfCancellationRequested();
                var (y0, y1) = ranges[idx];
                var isLast = idx == lastIdx;
                var uncompLen = (y1 - y0) * (rowBytes + 1);
                var (buf, adler) = CompressStripe(srcPtr, rowBytes, y0, y1, level, up, isLast, token);
                var crc = Crc32(buf.WrittenSpan());
                parallelResults[idx] = new StripeResult { Buffer = buf, Adler = adler, UncompressedLength = uncompLen, Crc = crc };
            });

            long deflateBytes = 0;
            for (var i = 0; i < actualStripes; i++) deflateBytes += parallelResults[i].Buffer.Length;
            var idatLen = 2 + deflateBytes + 4;
            if (idatLen > int.MaxValue || (long)head.Length + 12 + idatLen + 12 > int.MaxValue)
                throw new InvalidDataException("PNG IDAT chunk exceeds 2 GiB.");

            var adler = parallelResults[0].Adler;
            for (var i = 1; i < actualStripes; i++)
                adler = Adler32Combine(adler, parallelResults[i].Adler, parallelResults[i].UncompressedLength);

            var idatCrc = Crc32(prefix);
            for (var i = 0; i < actualStripes; i++)
                idatCrc = Crc32Combine(idatCrc, parallelResults[i].Crc, parallelResults[i].Buffer.Length);

            Span<byte> adlerBe = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(adlerBe, adler);
            idatCrc = Crc32Combine(idatCrc, Crc32(adlerBe), 4);

            return new PreparedPng
            {
                Head = head,
                Stripes = parallelResults,
                ActualStripes = actualStripes,
                IdatLength = (int)idatLen,
                Adler = adler,
                IdatCrc = idatCrc,
                ZlibHdr = zlibHdr,
            };
        }
        catch
        {
            for (var i = 0; i < actualStripes; i++)
                parallelResults[i].Buffer.Dispose();
            throw;
        }
    }

    private static (NativeByteBuffer Buffer, uint Adler) CompressStripe(
        byte* srcPtr, int rowBytes, int y0, int y1, int level, bool up, bool isLast, CancellationToken token)
    {
        var stripeRows = y1 - y0;
        var line = rowBytes + 1;
        var uncompLen = stripeRows * line;
        var batchLines = line > 16384 ? 1 : Math.Max(1, 65536 / line);
        var batchCap = batchLines * line;
        var batchPtr = (byte*)NativeMemory.Alloc((nuint)batchCap);

#if NET11_0_OR_GREATER
        // .NET 11 fast path: thread-local span-based DeflateEncoder with Reset() writing directly into
        // transient unmanaged memory — zero Stream allocations, zero LOH, zero ArrayPool hoarding.
        var cached = t_deflateEncoder;
        DeflateEncoder encoder;
        if (cached is { } c && c.Level == level)
        {
            encoder = c.Encoder;
            encoder.Reset();
        }
        else
        {
            cached?.Encoder.Dispose();
            encoder = new DeflateEncoder(new ZLibCompressionOptions { CompressionLevel = level });
            t_deflateEncoder = (level, encoder);
        }

        var initialCap = Math.Max(4096, (up ? uncompLen / 3 : uncompLen / 16) + 4096);
        var outBuf = new NativeByteBuffer(initialCap);
        uint adler = 1;
        try
        {
            var y = y0;
            while (y < y1)
            {
                token.ThrowIfCancellationRequested();
                var take = Math.Min(batchLines, y1 - y);
                var bytes = take * line;
                FillFilteredBatch(srcPtr, rowBytes, y, take, up, batchPtr);
                y += take;
                var input = new ReadOnlySpan<byte>(batchPtr, bytes);
                adler = Adler32Update(adler, input);

                var final = isLast && y == y1;
                var offset = 0;
                while (offset < bytes || final)
                {
                    outBuf.EnsureSpace(16384);
                    var status = encoder.Compress(input.Slice(offset), outBuf.FreeSpan(), out var consumed, out var written, isFinalBlock: final);
                    offset += consumed;
                    outBuf.Length += written;
                    if (status == OperationStatus.Done) break;
                    if (status == OperationStatus.DestinationTooSmall)
                    {
                        outBuf.EnsureSpace(65536);
                        continue;
                    }
                    if (consumed == 0 && written == 0) break;
                }
            }

            if (!isLast)
            {
                while (true)
                {
                    outBuf.EnsureSpace(16384);
                    var status = encoder.Flush(outBuf.FreeSpan(), out var written);
                    outBuf.Length += written;
                    if (status == OperationStatus.Done) break;
                    if (status == OperationStatus.DestinationTooSmall) outBuf.EnsureSpace(65536);
                    else break;
                }
            }

            return (outBuf, adler);
        }
        catch
        {
            outBuf.Dispose();
            throw;
        }
        finally
        {
            NativeMemory.Free(batchPtr);
        }
#else
        // .NET 8 / .NET 10 path: DeflateStream writing straight into unmanaged NativeByteBuffer (zero LOH).
        using var nws = new NativeWriteStream(Math.Max(4096, (up ? uncompLen / 3 : uncompLen / 16) + 4096));
        uint adler = 1;
        var finalLen = -1;
        try
        {
            DeflateStream CreateStream() =>
#if NET9_0_OR_GREATER
                new(nws, new ZLibCompressionOptions { CompressionLevel = level }, leaveOpen: true);
#else
                new(nws, level switch { 0 => CompressionLevel.NoCompression, <= 4 => CompressionLevel.Fastest, <= 7 => CompressionLevel.Optimal, _ => CompressionLevel.SmallestSize }, leaveOpen: true);
#endif

            using (var deflate = CreateStream())
            {
                var y = y0;
                while (y < y1)
                {
                    token.ThrowIfCancellationRequested();
                    var take = Math.Min(batchLines, y1 - y);
                    var bytes = take * line;
                    FillFilteredBatch(srcPtr, rowBytes, y, take, up, batchPtr);
                    var span = new ReadOnlySpan<byte>(batchPtr, bytes);
                    adler = Adler32Update(adler, span);
                    deflate.Write(span);
                    y += take;
                }

                if (!isLast)
                {
                    // Flush emits Z_SYNC_FLUSH (byte-aligned non-final block); capture length BEFORE Dispose appends BFINAL=1.
                    deflate.Flush();
                    finalLen = (int)nws.Length;
                }
            }

            var buf = nws.Detach();
            if (finalLen >= 0) buf.Length = finalLen;
            return (buf, adler);
        }
        finally
        {
            NativeMemory.Free(batchPtr);
        }
#endif
    }

    private static void FillFilteredBatch(byte* srcPtr, int rowBytes, int yStart, int rowCount, bool up, byte* dst)
    {
        var line = rowBytes + 1;
        for (var i = 0; i < rowCount; i++)
        {
            var y = yStart + i;
            var cur = srcPtr + (nint)y * rowBytes;
            var outRow = dst + (nint)i * line;
            if (!up || y == 0)
            {
                outRow[0] = 0;
                Buffer.MemoryCopy(cur, outRow + 1, rowBytes, rowBytes);
            }
            else
            {
                outRow[0] = 2;
                FilterUpRow(cur, cur - rowBytes, outRow + 1, rowBytes);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterUpRow(byte* cur, byte* prev, byte* dst, int len)
    {
        var i = 0;
        if (Avx512BW.IsSupported && len >= 64)
        {
            for (; i <= len - 64; i += 64)
                Avx512F.Store(dst + i, Avx512BW.Subtract(Avx512F.LoadVector512(cur + i), Avx512F.LoadVector512(prev + i)));
        }
        if (Avx2.IsSupported && len - i >= 32)
        {
            for (; i <= len - 32; i += 32)
                Avx.Store(dst + i, Avx2.Subtract(Avx.LoadVector256(cur + i), Avx.LoadVector256(prev + i)));
        }
        else if (Sse2.IsSupported && len - i >= 16)
        {
            for (; i <= len - 16; i += 16)
                Sse2.Store(dst + i, Sse2.Subtract(Sse2.LoadVector128(cur + i), Sse2.LoadVector128(prev + i)));
        }
        else if (AdvSimd.IsSupported && len - i >= 16)
        {
            for (; i <= len - 16; i += 16)
                AdvSimd.Store(dst + i, AdvSimd.Subtract(AdvSimd.LoadVector128(cur + i), AdvSimd.LoadVector128(prev + i)));
        }
        for (; i < len; i++)
            dst[i] = (byte)(cur[i] - prev[i]);
    }

    private static byte[] BuildHeader(int width, int height, byte colorType, byte[]? icc, double? dpi)
    {
        using var ms = new MemoryStream(64 + (icc != null ? icc.Length / 2 + 32 : 0));
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)height);
        ihdr[8] = 8;
        ihdr[9] = colorType;
        ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(ms, "IHDR"u8, ihdr);

        if (icc is { Length: > 0 })
        {
            var payload = CompressIccp(icc);
            WriteChunk(ms, "iCCP"u8, payload);
        }

        if (dpi is { } resolution)
        {
            Span<byte> phys = stackalloc byte[9];
            var pixelsAMetre = (uint)Math.Round(resolution / 0.0254);
            BinaryPrimitives.WriteUInt32BigEndian(phys, pixelsAMetre);
            BinaryPrimitives.WriteUInt32BigEndian(phys[4..], pixelsAMetre);
            phys[8] = 1;
            WriteChunk(ms, "pHYs"u8, phys);
        }

        return ms.ToArray();
    }

    private static byte[] CompressIccp(byte[] icc)
    {
#if NET11_0_OR_GREATER
        var enc = t_iccEncoder ??= new ZLibEncoder(new ZLibCompressionOptions { CompressionLevel = 1 });
        enc.Reset();
        var maxComp = (int)Math.Min(int.MaxValue - 16, ZLibEncoder.GetMaxCompressedLength(icc.Length) + 64);
        var tmp = (byte*)NativeMemory.Alloc((nuint)maxComp);
        try
        {
            if (enc.Compress(icc, new Span<byte>(tmp, maxComp), out _, out var written, isFinalBlock: true) == OperationStatus.Done)
            {
                var res = new byte[5 + written];
                res[0] = (byte)'i'; res[1] = (byte)'c'; res[2] = (byte)'c'; res[3] = 0; res[4] = 0;
                new ReadOnlySpan<byte>(tmp, written).CopyTo(res.AsSpan(5));
                return res;
            }
        }
        finally { NativeMemory.Free(tmp); }
#endif
        using var ms = new MemoryStream(icc.Length / 2 + 16);
        ms.Write("icc\0\0"u8);
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            z.Write(icc, 0, icc.Length);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        output.Write(len);
        output.Write(type);
        output.Write(payload);
        var crc = Crc32Update(Crc32Update(0xFFFFFFFFu, type), payload) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        output.Write(len);
    }

    private static void WriteIend(Span<byte> dst)
    {
        ReadOnlySpan<byte> iend = [0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
        iend.CopyTo(dst);
    }

    private static (byte B0, byte B1) ZlibHeader(int level) => level switch
    {
        <= 1 => (0x78, 0x01),
        <= 5 => (0x78, 0x5E),
        6 => (0x78, 0x9C),
        _ => (0x78, 0xDA),
    };

    /// <summary>SIMD-accelerated Adler-32 (AVX2 32 bytes/iter, scalar fallback).</summary>
    internal static uint Adler32Update(uint adler, ReadOnlySpan<byte> data)
    {
        const uint Mod = 65521;
        const int NMax = 5552;

        uint s1 = adler & 0xFFFF;
        uint s2 = (adler >> 16) & 0xFFFF;
        var len = data.Length;
        fixed (byte* basePtr = data)
        {
            var p = basePtr;
            if (Avx2.IsSupported && len >= 32)
            {
                var zero = Vector256<byte>.Zero;
                var weights = Vector256.Create(
                    (sbyte)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
                    16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
                var ones = Vector256.Create((short)1);

                while (len >= 32)
                {
                    var blocks = Math.Min(len / 32, NMax / 32);
                    var vs1 = Vector256<uint>.Zero;
                    var vs2 = Vector256<uint>.Zero;
                    var vWeighted = Vector256<int>.Zero;

                    for (var b = 0; b < blocks; b++, p += 32)
                    {
                        var bytes = Avx.LoadVector256(p);
                        vs2 = Avx2.Add(vs2, vs1);
                        var sad = Avx2.SumAbsoluteDifferences(bytes, zero).AsUInt32();
                        vs1 = Avx2.Add(vs1, sad);
                        var mad = Avx2.MultiplyAddAdjacent(bytes, weights);
                        vWeighted = Avx2.Add(vWeighted, Avx2.MultiplyAddAdjacent(mad, ones));
                    }

                    var s1Add = SumU32Lanes(vs1);
                    var s2Prev = SumU32Lanes(vs2);
                    var wSum = (uint)SumI32Lanes(vWeighted);

                    s2 = (uint)((s2 + (ulong)s1 * (uint)(blocks * 32) + (ulong)s2Prev * 32 + wSum) % Mod);
                    s1 = (s1 + s1Add) % Mod;
                    len -= blocks * 32;
                }
            }

            while (len > 0)
            {
                var k = Math.Min(len, NMax);
                len -= k;
                while (k >= 16)
                {
                    s1 += p[0]; s2 += s1; s1 += p[1]; s2 += s1; s1 += p[2]; s2 += s1; s1 += p[3]; s2 += s1;
                    s1 += p[4]; s2 += s1; s1 += p[5]; s2 += s1; s1 += p[6]; s2 += s1; s1 += p[7]; s2 += s1;
                    s1 += p[8]; s2 += s1; s1 += p[9]; s2 += s1; s1 += p[10]; s2 += s1; s1 += p[11]; s2 += s1;
                    s1 += p[12]; s2 += s1; s1 += p[13]; s2 += s1; s1 += p[14]; s2 += s1; s1 += p[15]; s2 += s1;
                    p += 16;
                    k -= 16;
                }
                while (k-- > 0) { s1 += *p++; s2 += s1; }
                s1 %= Mod;
                s2 %= Mod;
            }
        }
        return (s2 << 16) | s1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SumU32Lanes(Vector256<uint> v)
    {
        var lo = Sse2.Add(v.GetLower(), v.GetUpper());
        return lo.GetElement(0) + lo.GetElement(1) + lo.GetElement(2) + lo.GetElement(3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SumI32Lanes(Vector256<int> v)
    {
        var lo = Sse2.Add(v.GetLower(), v.GetUpper());
        return lo.GetElement(0) + lo.GetElement(1) + lo.GetElement(2) + lo.GetElement(3);
    }

    internal static uint Adler32Combine(uint adler1, uint adler2, int len2)
    {
        const ulong Base = 65521;
        var rem = (ulong)len2 % Base;
        ulong sum1 = adler1 & 0xFFFF;
        var sum2 = (rem * sum1) % Base;
        sum1 += (adler2 & 0xFFFF) + Base - 1;
        sum2 += ((adler1 >> 16) & 0xFFFF) + ((adler2 >> 16) & 0xFFFF) + Base - rem;
        if (sum1 >= Base) sum1 -= Base;
        if (sum1 >= Base) sum1 -= Base;
        if (sum2 >= (Base << 1)) sum2 -= Base << 1;
        if (sum2 >= Base) sum2 -= Base;
        return (uint)((sum2 << 16) | sum1);
    }

    internal static uint Crc32(ReadOnlySpan<byte> data) => Crc32Update(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

    private static uint Crc32Update(uint crc, ReadOnlySpan<byte> data)
    {
        var t = CrcTables;
        var i = 0;
        var len = data.Length;
        fixed (byte* p = data)
        fixed (uint* tp = t)
        {
            var t0 = tp;
            var t1 = tp + 256;
            var t2 = tp + 512;
            var t3 = tp + 768;
            var t4 = tp + 1024;
            var t5 = tp + 1280;
            var t6 = tp + 1536;
            var t7 = tp + 1792;

            while (i <= len - 8)
            {
                var one = Unsafe.ReadUnaligned<uint>(p + i) ^ crc;
                var two = Unsafe.ReadUnaligned<uint>(p + i + 4);
                crc = t7[one & 0xFF] ^ t6[(one >> 8) & 0xFF] ^ t5[(one >> 16) & 0xFF] ^ t4[one >> 24]
                    ^ t3[two & 0xFF] ^ t2[(two >> 8) & 0xFF] ^ t1[(two >> 16) & 0xFF] ^ t0[two >> 24];
                i += 8;
            }
            for (; i < len; i++)
                crc = t0[(crc ^ p[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    internal static uint Crc32Combine(uint crc1, uint crc2, int len2)
    {
        if (len2 == 0) return crc1;
        var odd = stackalloc uint[32];
        var even = stackalloc uint[32];
        odd[0] = 0xEDB8_8320u;
        uint row = 1;
        for (var n = 1; n < 32; n++) { odd[n] = row; row <<= 1; }
        Gf2MatrixSquare(even, odd);
        Gf2MatrixSquare(odd, even);
        var rem = (uint)len2;
        while (true)
        {
            Gf2MatrixSquare(even, odd);
            if ((rem & 1) != 0) crc1 = Gf2MatrixTimes(even, crc1);
            rem >>= 1;
            if (rem == 0) break;
            Gf2MatrixSquare(odd, even);
            if ((rem & 1) != 0) crc1 = Gf2MatrixTimes(odd, crc1);
            rem >>= 1;
            if (rem == 0) break;
        }
        return crc1 ^ crc2;
    }

    private static uint Gf2MatrixTimes(uint* mat, uint vec)
    {
        uint sum = 0;
        var i = 0;
        while (vec != 0)
        {
            if ((vec & 1) != 0) sum ^= mat[i];
            vec >>= 1;
            i++;
        }
        return sum;
    }

    private static void Gf2MatrixSquare(uint* square, uint* mat)
    {
        for (var n = 0; n < 32; n++) square[n] = Gf2MatrixTimes(mat, mat[n]);
    }

    private static uint[,] BuildCrcTables()
    {
        var tables = new uint[8, 256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB8_8320u ^ (c >> 1) : c >> 1;
            tables[0, n] = c;
        }
        for (var n = 0; n < 256; n++)
        {
            var c = tables[0, n];
            for (var k = 1; k < 8; k++)
            {
                c = tables[0, c & 0xFF] ^ (c >> 8);
                tables[k, n] = c;
            }
        }
        return tables;
    }
#endif
}
