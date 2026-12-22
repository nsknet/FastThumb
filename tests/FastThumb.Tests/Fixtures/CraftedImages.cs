using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace FastThumb.Tests.Fixtures;

/// <summary>
/// PNG, TIFF, LZW and Photoshop image-resource files written byte by byte, so a test controls every field an attacker
/// controls: chunk lengths, filter bytes, strip tables, LZW codes and resource sizes. Nothing here needs libvips.
/// </summary>
internal static class CraftedImages
{
    // ---- zlib ------------------------------------------------------------------------------------

    /// <summary>A zlib stream (RFC 1950) of <paramref name="raw"/>; written by hand so it also builds for .NET Framework.</summary>
    public static byte[] Zlib(byte[] raw, CompressionLevel level = CompressionLevel.Fastest)
    {
        using var output = new MemoryStream();
        output.WriteByte(0x78);
        output.WriteByte(0x9C);
        using (var deflate = new DeflateStream(output, level, leaveOpen: true)) deflate.Write(raw, 0, raw.Length);
        var adler = Adler32(raw);
        output.WriteByte((byte)(adler >> 24));
        output.WriteByte((byte)(adler >> 16));
        output.WriteByte((byte)(adler >> 8));
        output.WriteByte((byte)adler);
        return output.ToArray();
    }

    public static uint Adler32(byte[] data)
    {
        uint a = 1, b = 0;
        var at = 0;
        while (at < data.Length)
        {
            var end = Math.Min(data.Length, at + 5552);
            for (; at < end; at++) { a += data[at]; b += a; }
            a %= 65521;
            b %= 65521;
        }
        return (b << 16) | a;
    }

    // ---- PNG -------------------------------------------------------------------------------------

    public static readonly byte[] PngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>An 8-bit PNG: signature, IHDR, the given chunks in order, IEND. Every CRC is correct.</summary>
    public static byte[] Png(uint width, uint height, byte colourType, params (string Type, byte[] Data)[] chunks) =>
        Png(width, height, colourType, bitDepth: 8, interlace: 0, chunks);

    public static byte[] Png(uint width, uint height, byte colourType, byte bitDepth, byte interlace, params (string Type, byte[] Data)[] chunks)
    {
        using var output = new MemoryStream();
        output.Write(PngSignature, 0, PngSignature.Length);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), height);
        header[8] = bitDepth;
        header[9] = colourType;
        header[12] = interlace;
        WriteChunk(output, "IHDR", header);
        foreach (var (type, data) in chunks) WriteChunk(output, type, data);
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    public static void WriteChunk(Stream output, string type, byte[] data, uint? declaredLength = null)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, declaredLength ?? (uint)data.Length);
        output.Write(length, 0, 4);
        var name = Encoding.ASCII.GetBytes(type);
        output.Write(name, 0, 4);
        output.Write(data, 0, data.Length);
        var crc = Crc32(name, data);
        BinaryPrimitives.WriteUInt32BigEndian(length, crc);
        output.Write(length, 0, 4);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] first, byte[] second)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in first) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in second) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    /// <summary>The chunks of a PNG as (type, data); stops at the first chunk that runs past the end.</summary>
    public static List<(string Type, byte[] Data)> PngChunks(byte[] png)
    {
        var chunks = new List<(string, byte[])>();
        var at = 8;
        while (at + 12 <= png.Length)
        {
            var length = (long)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at));
            if (at + 12 + length > png.Length) break;
            chunks.Add((Encoding.ASCII.GetString(png, at + 4, 4), png.AsSpan(at + 8, (int)length).ToArray()));
            at += 12 + (int)length;
        }
        return chunks;
    }

    /// <summary>
    /// Pixels as PNG scanlines, each row filtered with the type <paramref name="filter"/> returns for it (0 None, 1 Sub, 2 Up,
    /// 3 Average, 4 Paeth), then compressed: the IDAT payload.
    /// </summary>
    public static byte[] PngData(byte[] pixels, int width, int height, int bytesPerPixel, Func<int, int> filter) =>
        Zlib(PngScanlines(pixels, width, height, bytesPerPixel, filter));

    public static byte[] PngScanlines(byte[] pixels, int width, int height, int bytesPerPixel, Func<int, int> filter)
    {
        var rowBytes = width * bytesPerPixel;
        var lines = new byte[(rowBytes + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var type = filter(y);
            var row = y * rowBytes;
            var line = y * (rowBytes + 1);
            lines[line] = (byte)type;
            for (var i = 0; i < rowBytes; i++)
            {
                int a = i >= bytesPerPixel ? pixels[row + i - bytesPerPixel] : 0;
                int b = y > 0 ? pixels[row - rowBytes + i] : 0;
                int c = i >= bytesPerPixel && y > 0 ? pixels[row - rowBytes + i - bytesPerPixel] : 0;
                var predicted = type switch { 1 => a, 2 => b, 3 => (a + b) >> 1, 4 => Paeth(a, b, c), _ => 0 };
                lines[line + 1 + i] = (byte)(pixels[row + i] - predicted);
            }
        }
        return lines;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    /// <summary>An iCCP chunk payload: profile name, compression method 0, the profile compressed.</summary>
    public static byte[] IccpChunk(byte[] profile, string name = "icc")
    {
        var compressed = Zlib(profile);
        var chunk = new byte[name.Length + 2 + compressed.Length];
        Encoding.ASCII.GetBytes(name).CopyTo(chunk, 0);
        compressed.CopyTo(chunk, name.Length + 2);
        return chunk;
    }

    // ---- TIFF ------------------------------------------------------------------------------------

    /// <summary>
    /// A little-endian, 8-bit, chunky, strip TIFF. <paramref name="strips"/> are stored as given (already compressed);
    /// <paramref name="photoshop"/> becomes tag 34377 and <paramref name="icc"/> tag 34675. Patch fields afterwards with
    /// <see cref="PatchTiff"/>.
    /// </summary>
    public static byte[] Tiff(uint width, uint height, int bands, ushort compression, ushort predictor, uint rowsPerStrip,
        IReadOnlyList<byte[]> strips, byte[]? photoshop = null, byte[]? icc = null, ushort photometric = 0xFFFF, ushort? extraSample = null)
    {
        if (photometric == 0xFFFF) photometric = (ushort)(bands >= 3 ? 2 : 1);
        var entries = new List<(ushort Tag, ushort Type, uint Count, byte[] Data)>();
        static byte[] Shorts(params ushort[] values)
        {
            var data = new byte[values.Length * 2];
            for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), values[i]);
            return data;
        }
        static byte[] Longs(params uint[] values)
        {
            var data = new byte[values.Length * 4];
            for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), values[i]);
            return data;
        }

        entries.Add((256, 4, 1, Longs(width)));
        entries.Add((257, 4, 1, Longs(height)));
        entries.Add((258, 3, (uint)bands, Shorts(Enumerable.Repeat((ushort)8, bands).ToArray())));
        entries.Add((259, 3, 1, Shorts(compression)));
        entries.Add((262, 3, 1, Shorts(photometric)));
        entries.Add((273, 4, (uint)strips.Count, new byte[strips.Count * 4]));     // filled in once the layout is known
        entries.Add((277, 3, 1, Shorts((ushort)bands)));
        entries.Add((278, 4, 1, Longs(rowsPerStrip)));
        entries.Add((279, 4, (uint)strips.Count, Longs(strips.Select(s => (uint)s.Length).ToArray())));
        entries.Add((284, 3, 1, Shorts(1)));
        if (predictor != 1) entries.Add((317, 3, 1, Shorts(predictor)));
        if (extraSample is { } extra) entries.Add((338, 3, 1, Shorts(extra)));
        else if (bands is 2 or 4) entries.Add((338, 3, 1, Shorts(2)));           // unassociated alpha
        if (photoshop != null) entries.Add((34377, 1, (uint)photoshop.Length, photoshop));
        if (icc != null) entries.Add((34675, 7, (uint)icc.Length, icc));
        entries.Sort((x, y) => x.Tag.CompareTo(y.Tag));

        const int ifd = 8;
        var extraAt = ifd + 2 + entries.Count * 12 + 4;
        var stripsAt = extraAt + entries.Where(e => e.Data.Length > 4).Sum(e => (e.Data.Length + 1) & ~1);
        var offsets = new uint[strips.Count];
        var at = stripsAt;
        for (var i = 0; i < strips.Count; i++) { offsets[i] = (uint)at; at += strips[i].Length; }
        var file = new byte[at];
        file[0] = (byte)'I';
        file[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), ifd);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(ifd), (ushort)entries.Count);

        var extraOffset = extraAt;
        for (var i = 0; i < entries.Count; i++)
        {
            var (tag, type, count, data) = entries[i];
            if (tag == 273) data = Longs(offsets);
            var entry = ifd + 2 + i * 12;
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(entry), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(entry + 2), type);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(entry + 4), count);
            if (data.Length <= 4) data.CopyTo(file, entry + 8);
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(entry + 8), (uint)extraOffset);
                data.CopyTo(file, extraOffset);
                extraOffset += (data.Length + 1) & ~1;
            }
        }
        for (var i = 0; i < strips.Count; i++) strips[i].CopyTo(file, (int)offsets[i]);
        return file;
    }

    /// <summary>The offset of the directory entry of <paramref name="tag"/> in a TIFF made by <see cref="Tiff"/>.</summary>
    public static int TiffEntry(byte[] tiff, ushort tag)
    {
        var count = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(8));
        for (var i = 0; i < count; i++)
            if (BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(10 + i * 12)) == tag) return 10 + i * 12;
        throw new InvalidOperationException($"The TIFF has no tag {tag}.");
    }

    /// <summary>A copy of the TIFF with the type, count or value field of one directory entry overwritten.</summary>
    public static byte[] PatchTiff(byte[] tiff, ushort tag, ushort? type = null, uint? count = null, uint? value = null)
    {
        var copy = (byte[])tiff.Clone();
        var entry = TiffEntry(copy, tag);
        if (type is { } t) BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(entry + 2), t);
        if (count is { } c) BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(entry + 4), c);
        if (value is { } v) BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(entry + 8), v);
        return copy;
    }

    /// <summary>Horizontal differencing (TIFF predictor 2) of interleaved 8-bit rows.</summary>
    public static byte[] Predict(byte[] pixels, int width, int height, int bands)
    {
        var result = (byte[])pixels.Clone();
        var rowBytes = width * bands;
        for (var y = 0; y < height; y++)
            for (var i = rowBytes - 1; i >= bands; i--)
                result[y * rowBytes + i] = (byte)(pixels[y * rowBytes + i] - pixels[y * rowBytes + i - bands]);
        return result;
    }

    // ---- TIFF LZW --------------------------------------------------------------------------------

    /// <summary>Codes of 9 to 12 bits packed most significant bit first, as TIFF LZW stores them.</summary>
    public sealed class LzwBits
    {
        private readonly List<byte> _bytes = [];
        private ulong _buffer;
        private int _count;

        public void Write(int code, int size)
        {
            _buffer = (_buffer << size) | (uint)code;
            _count += size;
            while (_count >= 8)
            {
                _count -= 8;
                _bytes.Add((byte)(_buffer >> _count));
            }
        }

        public byte[] ToArray()
        {
            var bytes = new List<byte>(_bytes);
            if (_count > 0) bytes.Add((byte)(_buffer << (8 - _count)));
            return bytes.ToArray();
        }
    }

    /// <summary>
    /// TIFF LZW ("early change") of <paramref name="data"/>. With <paramref name="clearWhenFull"/> false the table is left
    /// full and 12-bit codes go on, which a decoder must also accept.
    /// </summary>
    public static byte[] Lzw(byte[] data, bool clearWhenFull = true)
    {
        var bits = new LzwBits();
        var table = new Dictionary<(int Prefix, byte Next), int>();
        int next = 258, size = 9, prefix = -1;
        bits.Write(256, size);
        void Added()
        {
            if (next is 512 or 1024 or 2048) size++;
        }
        foreach (var b in data)
        {
            if (prefix < 0) { prefix = b; continue; }
            if (table.TryGetValue((prefix, b), out var code)) { prefix = code; continue; }
            bits.Write(prefix, size);
            if (next < 4096)
            {
                table[(prefix, b)] = next++;
                Added();
            }
            if (clearWhenFull && next >= 4094)
            {
                bits.Write(256, size);
                table.Clear();
                next = 258;
                size = 9;
            }
            prefix = b;
        }
        if (prefix >= 0)
        {
            bits.Write(prefix, size);
            if (next < 4096) { next++; Added(); }
        }
        bits.Write(257, size);
        return bits.ToArray();
    }

    /// <summary>
    /// What a TIFF LZW stream decodes to, by the book and with every index checked: the bytes, and whether the stream was
    /// well formed up to <paramref name="limit"/> bytes of output (a code that is not in the table makes it malformed).
    /// </summary>
    public static (byte[] Output, bool WellFormed) LzwReference(byte[] stream, int limit)
    {
        var output = new List<byte>(limit);
        var table = new List<byte[]>(4096);
        void Reset()
        {
            table.Clear();
            for (var i = 0; i < 256; i++) table.Add([(byte)i]);
            table.Add([]);
            table.Add([]);
        }
        Reset();
        int size = 9, bitAt = 0;
        byte[]? previous = null;
        int Next()
        {
            if (bitAt + size > stream.Length * 8) return -1;
            var code = 0;
            for (var i = 0; i < size; i++, bitAt++) code = (code << 1) | ((stream[bitAt >> 3] >> (7 - (bitAt & 7))) & 1);
            return code;
        }
        while (output.Count < limit)
        {
            var code = Next();
            if (code < 0 || code == 257) break;
            if (code == 256)
            {
                Reset();
                size = 9;
                do code = Next(); while (code == 256);
                if (code < 0 || code == 257) break;
                if (code > 255) return (output.ToArray(), false);
                output.Add((byte)code);
                previous = table[code];
                continue;
            }
            if (previous == null)
            {
                if (code > 255) return (output.ToArray(), false);
                output.Add((byte)code);
                previous = table[code];
                continue;
            }
            byte[] entry;
            if (code < table.Count && code != 256 && code != 257) entry = table[code];
            else if (code == table.Count && table.Count < 4096) entry = [.. previous, previous[0]];
            else return (output.ToArray(), false);
            output.AddRange(entry);
            if (table.Count < 4096)
            {
                table.Add([.. previous, entry[0]]);
                if (table.Count is 511 or 1023 or 2047) size++;
            }
            previous = entry;
        }
        if (output.Count > limit) output.RemoveRange(limit, output.Count - limit);
        return (output.ToArray(), true);
    }

    // ---- Photoshop image resources ---------------------------------------------------------------

    /// <summary>One image resource block ("8BIM", id, Pascal name, data), padded to even sizes.</summary>
    public static byte[] Resource(ushort id, string name, byte[] data, uint? declaredLength = null)
    {
        using var output = new MemoryStream();
        output.Write("8BIM"u8.ToArray(), 0, 4);
        output.WriteByte((byte)(id >> 8));
        output.WriteByte((byte)id);
        var nameBytes = Encoding.ASCII.GetBytes(name);
        output.WriteByte((byte)nameBytes.Length);
        output.Write(nameBytes, 0, nameBytes.Length);
        if ((1 + nameBytes.Length) % 2 == 1) output.WriteByte(0);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, declaredLength ?? (uint)data.Length);
        output.Write(length, 0, 4);
        output.Write(data, 0, data.Length);
        if (data.Length % 2 == 1) output.WriteByte(0);
        return output.ToArray();
    }

    /// <summary>One 26-byte path record: selector, then three points as (y, x) in 8.24 fixed point of the picture's size.</summary>
    public static byte[] PathRecord(ushort selector, double x, double y)
    {
        var record = new byte[26];
        BinaryPrimitives.WriteUInt16BigEndian(record, selector);
        var fy = (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, y * (1 << 24)));
        var fx = (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, x * (1 << 24)));
        for (var point = 0; point < 3; point++)
        {
            BinaryPrimitives.WriteInt32BigEndian(record.AsSpan(2 + point * 8), fy);
            BinaryPrimitives.WriteInt32BigEndian(record.AsSpan(6 + point * 8), fx);
        }
        return record;
    }

    /// <summary>A closed path through <paramref name="points"/> (fractions of the picture) as the data of a path resource.</summary>
    public static byte[] PathData(IReadOnlyList<(double X, double Y)> points)
    {
        var data = new byte[(points.Count + 1) * 26];
        var first = new byte[26];
        BinaryPrimitives.WriteUInt16BigEndian(first.AsSpan(2), (ushort)Math.Min(points.Count, ushort.MaxValue));
        first.CopyTo(data, 0);
        for (var i = 0; i < points.Count; i++) PathRecord(2, points[i].X, points[i].Y).CopyTo(data, (i + 1) * 26);
        return data;
    }

    /// <summary>A JPEG with the resources in APP13 "Photoshop 3.0" segments, right after the start-of-image marker.</summary>
    public static byte[] JpegWithResources(byte[] jpeg, byte[] resources)
    {
        var signature = Encoding.ASCII.GetBytes("Photoshop 3.0\0");
        using var output = new MemoryStream();
        output.Write(jpeg, 0, 2);
        const int room = 65535 - 2 - 14;
        for (var at = 0; at < resources.Length || at == 0; at += room)
        {
            var take = Math.Min(room, resources.Length - at);
            output.WriteByte(0xFF);
            output.WriteByte(0xED);
            var length = 2 + signature.Length + take;
            output.WriteByte((byte)(length >> 8));
            output.WriteByte((byte)length);
            output.Write(signature, 0, signature.Length);
            output.Write(resources, at, take);
            if (take == 0) break;
        }
        output.Write(jpeg, 2, jpeg.Length - 2);
        return output.ToArray();
    }

    /// <summary>A PSD whose image resources section is replaced by <paramref name="resources"/>.</summary>
    public static byte[] PsdWithResources(byte[] psd, byte[] resources)
    {
        var colourLength = (int)BinaryPrimitives.ReadUInt32BigEndian(psd.AsSpan(26));
        var resourcesAt = 30 + colourLength;
        var oldLength = (int)BinaryPrimitives.ReadUInt32BigEndian(psd.AsSpan(resourcesAt));
        using var output = new MemoryStream();
        output.Write(psd, 0, resourcesAt);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)resources.Length);
        output.Write(length, 0, 4);
        output.Write(resources, 0, resources.Length);
        var rest = resourcesAt + 4 + oldLength;
        output.Write(psd, rest, psd.Length - rest);
        return output.ToArray();
    }
}
