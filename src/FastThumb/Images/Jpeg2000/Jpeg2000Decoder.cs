using System.Buffers.Binary;

namespace FastThumb.Images.Jpeg2000;

/// <summary>
/// JPEG 2000 (ITU-T T.800, Part 1): a JP2 file or a raw codestream (J2K), decoded at the smallest resolution that still serves
/// what was asked: each halving skips a wavelet level, and with it most of the tier-1 work. A picture larger than MaxPixels is
/// reduced until it fits rather than refused, as long as the file has the levels for it.
/// </summary>
internal static class Jpeg2000Decoder
{
    private static ReadOnlySpan<byte> Signature => [0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A];

    public static bool Claims(ReadOnlySpan<byte> d) =>
        d.StartsWith(Signature) || (d.Length >= 4 && d[0] == 0xFF && d[1] == 0x4F && d[2] == 0xFF && d[3] == 0x51);

    /// <summary>Where the codestream is, and the JP2 enumerated colour space (16 sRGB, 17 grey, 18 sYCC; 0 unknown).</summary>
    private static (int Start, int End, int ColourSpace) Locate(byte[] data)
    {
        if (!data.AsSpan().StartsWith(Signature)) return (0, data.Length, 0);
        var colourSpace = 0;
        var at = 0;
        var end = data.Length;
        var boxes = 0;
        while (true)
        {
            if (at + 8 > end && end < data.Length) end = data.Length;    // past the header super-box: back to the top level
            if (at + 8 > end || ++boxes > 4096) break;
            ulong length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
            var type = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + 4));
            ulong header = 8;
            if (length == 1)
            {
                if (at + 16 > end) break;
                length = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at + 8));
                header = 16;
            }
            else if (length == 0) length = (ulong)(end - at);
            if (length > (ulong)(end - at) && type == 0x6A703263) length = (ulong)(end - at);   // a cut codestream: decoded as far as it goes
            if (length < header || length > (ulong)(end - at)) throw new InvalidDocumentException("A JP2 box runs past the end of the file.");
            var content = (Start: at + (int)header, End: at + (int)length);
            switch (type)
            {
                case 0x6A703268:                                             // jp2h: a super-box, read its boxes in place
                    end = content.End;
                    at = content.Start;
                    continue;
                case 0x636F6C72:                                             // colr
                    if (content.End - content.Start >= 7 && data[content.Start] == 1)
                        colourSpace = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(content.Start + 3));
                    break;
                case 0x70636C72:                                             // pclr
                    throw new UnsupportedFormatException("Palette JPEG 2000 images are not supported.");
                case 0x6A703263:                                             // jp2c
                    return (content.Start, content.End, colourSpace);
            }
            at = content.End;
        }
        throw new InvalidDocumentException("The JP2 file has no codestream.");
    }

    public static (int Width, int Height) Size(byte[] data)
    {
        var (start, end, _) = Locate(data);
        var stream = Codestream.Header(data, start, end);
        return (stream.Width - stream.X0, stream.Height - stream.Y0);
    }

    public static NetVips.Image Decode(byte[] data, DecodeRequest request)
    {
        var (start, end, colourSpace) = Locate(data);
        var stream = Codestream.Parse(data, start, end);
        if (stream.Tiles.Count == 0) throw new InvalidDocumentException("The JPEG 2000 codestream has no tile data.");
        var levels = stream.Tiles.Values.SelectMany(t => t.Parameters.Styles).Min(s => s.Levels);

        (int Width, int Height) At(int reduce) =>
            (Geometry.CeilShift(stream.Width, reduce) - Geometry.CeilShift(stream.X0, reduce), Geometry.CeilShift(stream.Height, reduce) - Geometry.CeilShift(stream.Y0, reduce));

        // the smallest picture that is still big enough, then as small as MaxPixels needs
        var reduce = 0;
        for (var r = levels; r > 0; r--)
            if (At(r) is var (w, h) && request.BigEnough(w, h)) { reduce = r; break; }
        while (reduce < levels && (long)At(reduce).Width * At(reduce).Height > request.MaxPixels) reduce++;
        var (width, height) = At(reduce);
        request.Check(width, height);

        // each component of the picture at the reduced resolution, as the 8-bit values it ends up as; components past the
        // fourth are not shown, so they are not decoded either
        var count = Math.Min(stream.Components.Length, 4);
        byte[][]? planes = null;                                 // made once the first tile is known to fit in memory
        var bounds = new (int X0, int Y0, int Width, int Height)[count];
        for (var c = 0; c < count; c++)
        {
            Guard.Check();
            var component = stream.Components[c];
            int cx0 = Geometry.CeilShift(Geometry.CeilDiv(stream.X0, component.Dx), reduce), cy0 = Geometry.CeilShift(Geometry.CeilDiv(stream.Y0, component.Dy), reduce);
            int cx1 = Geometry.CeilShift(Geometry.CeilDiv(stream.Width, component.Dx), reduce), cy1 = Geometry.CeilShift(Geometry.CeilDiv(stream.Height, component.Dy), reduce);
            var cw = Math.Max(0, cx1 - cx0);
            var ch = Math.Max(0, cy1 - cy0);
            bounds[c] = (cx0, cy0, cw, ch);
            request.Check(Math.Max(1, cw), Math.Max(1, ch));
        }
        byte[][] Planes() => bounds.Select((b, c) =>
        {
            var plane = new byte[(long)b.Width * b.Height];
            var empty = Level(0, stream.Components[c].Precision);    // where no tile puts a sample
            if (empty != 0) plane.AsSpan().Fill(empty);
            return plane;
        }).ToArray();

        var budget = new TileDecoder.Budget();
        foreach (var (tile, entry) in stream.Tiles.OrderBy(t => t.Key))
        {
            Guard.Check();
            var (parameters, parts) = (entry.Parameters, entry.Parts);
            if (parts.Count == 0) continue;
            byte[] tileData;
            int tileStart, tileEnd;
            if (parts.Count == 1) (tileData, tileStart, tileEnd) = (data, parts[0].Start, parts[0].Start + parts[0].Length);
            else
            {
                tileData = new byte[parts.Sum(p => (long)p.Length)];
                var at = 0;
                foreach (var (partStart, length) in parts) { Buffer.BlockCopy(data, partStart, tileData, at, length); at += length; }
                (tileStart, tileEnd) = (0, tileData.Length);
            }
            var samples = new TileDecoder(stream, tile, parameters, tileData, tileStart, tileEnd, entry.Headers?.ToArray(), reduce, budget).Decode(count);
            planes ??= Planes();
            if (parameters.Transform) InverseTransform(samples, parameters.Styles[0].Reversible);
            for (var c = 0; c < count; c++)
            {
                var (source, sx0, sy0, sw, sh) = samples[c];
                var (px0, py0, pw, ph) = bounds[c];
                var precision = stream.Components[c].Precision;
                for (var y = 0; y < sh; y++)
                {
                    if ((y & 255) == 0) Guard.Check();
                    var ty = sy0 + y - py0;
                    if ((uint)ty >= (uint)ph) continue;
                    for (var x = 0; x < sw; x++)
                    {
                        var tx = sx0 + x - px0;
                        if ((uint)tx < (uint)pw) planes[c][ty * pw + tx] = Level(source[y * sw + x], precision);
                    }
                }
            }
        }
        return Compose(stream, planes ?? Planes(), bounds, width, height, reduce, colourSpace);
    }

    /// <summary>A sample as an 8-bit value: level shift, rounding and scaling (G.1).</summary>
    private static byte Level(float sample, int precision)
    {
        var max = (1L << precision) - 1;
        var v = Math.Clamp((long)MathF.Round(sample) + (1L << (precision - 1)), 0, max);
        return (byte)(precision > 8 ? v >> (precision - 8) : precision == 8 ? v : v * 255 / max);
    }

    private static int[] Samples(int origin, int count, int step, int first, int samples)
    {
        var map = new int[count];
        for (var i = 0; i < count; i++) map[i] = (int)Math.Clamp(((long)origin + i) / step - first, 0, samples - 1);
        return map;
    }

    /// <summary>The inverse component transform of the first three components: RCT (reversible) or ICT (G.2, G.3).</summary>
    private static void InverseTransform((float[] Samples, int X0, int Y0, int Width, int Height)[] samples, bool reversible)
    {
        if (samples.Length < 3 || samples[1].Samples.Length != samples[0].Samples.Length || samples[2].Samples.Length != samples[0].Samples.Length) return;
        float[] y = samples[0].Samples, cb = samples[1].Samples, cr = samples[2].Samples;
        for (var i = 0; i < y.Length; i++)
        {
            if ((i & 0xFFFF) == 0) Guard.Check();
            if (reversible)
            {
                var g = y[i] - MathF.Floor((cb[i] + cr[i]) / 4);
                (y[i], cb[i], cr[i]) = (cr[i] + g, g, cb[i] + g);
            }
            else
                (y[i], cb[i], cr[i]) = (y[i] + 1.402f * cr[i], y[i] - 0.344136f * cb[i] - 0.714136f * cr[i], y[i] + 1.772f * cb[i]);
        }
    }

    /// <summary>
    /// 8-bit pixels: the components side by side, those sampled more coarsely spread over the picture, sYCC turned into RGB. One component is grey, two grey and alpha, three RGB, four or more RGBA.
    /// </summary>
    private static NetVips.Image Compose(Codestream stream, byte[][] planes, (int X0, int Y0, int Width, int Height)[] bounds, int width, int height, int reduce, int colourSpace)
    {
        var count = planes.Length;
        var bands = count switch { 1 => 1, 2 => 2, 3 => 3, _ => 4 };
        var pixels = new byte[(long)width * height * bands];
        for (var c = 0; c < count; c++)
        {
            Guard.Check();
            var component = stream.Components[c];
            var (cx0, cy0, cw, ch) = bounds[c];
            if (cw <= 0 || ch <= 0) continue;
            var plane = planes[c];
            // the sample of a subsampled component that covers each point of the reference grid
            var columns = Samples(Geometry.CeilShift(stream.X0, reduce), width, component.Dx, cx0, cw);
            for (var y = 0; y < height; y++)
            {
                var sy = (int)Math.Clamp((Geometry.CeilShift(stream.Y0, reduce) + (long)y) / component.Dy - cy0, 0, ch - 1);
                for (var x = 0; x < width; x++) pixels[((long)y * width + x) * bands + c] = plane[sy * cw + columns[x]];
            }
        }
        if (colourSpace == 18 && count >= 3)
            for (long i = 0; i < pixels.Length; i += bands)
            {
                float y = pixels[i], cb = pixels[i + 1] - 128f, cr = pixels[i + 2] - 128f;
                pixels[i] = (byte)Math.Clamp(MathF.Round(y + 1.402f * cr), 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(MathF.Round(y - 0.344136f * cb - 0.714136f * cr), 0, 255);
                pixels[i + 2] = (byte)Math.Clamp(MathF.Round(y + 1.772f * cb), 0, 255);
            }
        return ManagedImages.FromPixels(pixels, width, height, bands);
    }
}
