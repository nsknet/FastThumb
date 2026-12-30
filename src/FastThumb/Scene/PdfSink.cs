using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using FastThumb.Layout;
using SkiaSharp;

namespace FastThumb.Scene;

/// <summary>
/// Minimal PDF writer: Catalog / Pages / Page / content stream, one Type0 (Identity-H) font per typeface with a
/// glyf-subset TrueType program (truncated at the highest used glyph id), ToUnicode, deduplicated image XObjects.
/// Text is written with the glyph ids and positions the paginator already computed — nothing is shaped or measured here.
/// Throws NotSupportedException for fonts without TrueType outlines so the caller can fall back.
/// </summary>
internal static class PdfSink
{
    private sealed class FontUse
    {
        public readonly int Index;
        public readonly FontProgram Program;
        // indexed by glyph id: -2 = unused, -1 = used without unicode mapping, >= 0 = unicode scalar
        public readonly int[] Unicode;
        public readonly List<ushort> Used = [];

        public FontUse(int index, FontProgram program)
        {
            Index = index;
            Program = program;
            Unicode = new int[program.NumGlyphs];
            Array.Fill(Unicode, -2);
        }

        public void Record(ushort glyph, int unicode)
        {
            if (glyph >= Unicode.Length) return;
            if (Unicode[glyph] == -2)
            {
                Unicode[glyph] = unicode;
                Used.Add(glyph);
            }
        }
    }

    /// <summary>Lightweight growable ASCII byte buffer, avoiding UTF-16 StringBuilder + ToString + GetBytes copies.</summary>
    private sealed class ByteBuffer(int capacity = 4096)
    {
        private static readonly byte[] Hex = "0123456789ABCDEF"u8.ToArray();
        private byte[] _data = new byte[capacity];
        public int Length { get; private set; }

        private const int MaxStreamBytes = 128 << 20;

        private void Ensure(int extra)
        {
            var need = (long)Length + extra;
            if (need <= _data.Length) return;
            if (need > MaxStreamBytes) throw new ResourceLimitExceededException("The preview PDF page content stream is too large.");
            var next = (long)_data.Length * 2;
            while (next < need) next *= 2;
            Array.Resize(ref _data, (int)Math.Min(next, MaxStreamBytes));
        }

        public ByteBuffer Byte(byte b) { Ensure(1); _data[Length++] = b; return this; }

        public ByteBuffer Ascii(string s)
        {
            Ensure(s.Length);
            for (var i = 0; i < s.Length; i++) _data[Length++] = (byte)s[i];
            return this;
        }

        public ByteBuffer Bytes(ReadOnlySpan<byte> span)
        {
            Ensure(span.Length);
            span.CopyTo(_data.AsSpan(Length));
            Length += span.Length;
            return this;
        }

        public ByteBuffer Hex4(int value)
        {
            Ensure(4);
            _data[Length++] = Hex[(value >> 12) & 0xF];
            _data[Length++] = Hex[(value >> 8) & 0xF];
            _data[Length++] = Hex[(value >> 4) & 0xF];
            _data[Length++] = Hex[value & 0xF];
            return this;
        }

        public ByteBuffer Int(long value)
        {
            Ensure(21);
            if (value == 0) { _data[Length++] = (byte)'0'; return this; }
            if (value < 0)
            {
                _data[Length++] = (byte)'-';
                if (value == long.MinValue) return Ascii("9223372036854775808");
                value = -value;
            }
            var start = Length;
            while (value > 0)
            {
                _data[Length++] = (byte)('0' + (value % 10));
                value /= 10;
            }
            _data.AsSpan(start, Length - start).Reverse();
            return this;
        }

        /// <summary>Matches Math.Round(value, 3).ToString("0.###", InvariantCulture), without allocating a string.</summary>
        public ByteBuffer Num(double value)
        {
            if (!double.IsFinite(value)) return Byte((byte)'0');
            var scaled = Math.Round(value * 1000.0);
            if (scaled is >= -9_000_000_000_000_000.0 and <= 9_000_000_000_000_000.0)
            {
                var n = (long)scaled;
                if (n == 0) return Byte((byte)'0');
                if (n < 0) { Byte((byte)'-'); n = -n; }
                long whole = n / 1000, frac = n % 1000;
                Int(whole);
                if (frac != 0)
                {
                    Byte((byte)'.');
                    int d1 = (int)(frac / 100), d2 = (int)((frac / 10) % 10), d3 = (int)(frac % 10);
                    Byte((byte)('0' + d1));
                    if (d2 != 0 || d3 != 0) Byte((byte)('0' + d2));
                    if (d3 != 0) Byte((byte)('0' + d3));
                }
                return this;
            }
            return Ascii(Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture));
        }

        public ByteBuffer Rgb(SKColor c) => Num(c.Red / 255.0).Byte((byte)' ').Num(c.Green / 255.0).Byte((byte)' ').Num(c.Blue / 255.0);

        public ReadOnlySpan<byte> Span => _data.AsSpan(0, Length);
    }

    public static byte[] Write(IReadOnlyList<PageScene> scenes)
    {
        var fonts = new Dictionary<SKTypeface, FontUse>(ReferenceEqualityComparer.Instance);
        var images = new List<SKImage>();
        var imageIndex = new Dictionary<SKImage, int>(ReferenceEqualityComparer.Instance);
        var streams = new List<ByteBuffer>(scenes.Count);
        foreach (var scene in scenes)
        {
            Guard.Check();
            streams.Add(PageContent(scene, fonts, images, imageIndex));
        }

        var pdf = new ObjectWriter();
        int catalog = pdf.Reserve(), pages = pdf.Reserve(), resources = pdf.Reserve();

        var fontRefs = new StringBuilder();
        var widths = new ByteBuffer(512);
        foreach (var use in fonts.Values)
        {
            int type0 = pdf.Reserve(), cid = pdf.Reserve(), descriptor = pdf.Reserve(), file = pdf.Reserve(), toUnicode = pdf.Reserve();
            var p = use.Program;
            var name = "AAAAAA+" + p.PostScriptName;
            double k = 1000.0 / p.UnitsPerEm;

            use.Used.Sort();
            widths = new ByteBuffer(use.Used.Count * 12 + 2);
            widths.Byte((byte)'[');
            foreach (var glyph in use.Used) widths.Int(glyph).Ascii(" [").Num(p.Advance(glyph) * k).Ascii("] ");
            widths.Byte((byte)']');

            pdf.Set(type0, $"<< /Type /Font /Subtype /Type0 /BaseFont /{name} /Encoding /Identity-H /DescendantFonts [{cid} 0 R] /ToUnicode {toUnicode} 0 R >>");
            var cidBuf = new ByteBuffer(widths.Length + 200);
            cidBuf.Ascii($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{name} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor {descriptor} 0 R /DW 1000 /W ")
                .Bytes(widths.Span).Ascii(" /CIDToGIDMap /Identity >>");
            pdf.SetBytes(cid, cidBuf.Span);
            pdf.Set(descriptor, $"<< /Type /FontDescriptor /FontName /{name} /Flags 4 /FontBBox [{N(p.XMin * k)} {N(p.YMin * k)} {N(p.XMax * k)} {N(p.YMax * k)}] " +
                                $"/ItalicAngle 0 /Ascent {N(p.Ascent * k)} /Descent {N(p.Descent * k)} /CapHeight {N(p.Ascent * k)} /StemV 80 /FontFile2 {file} 0 R >>");
            var subset = p.Subset(use.Used);
            pdf.SetStream(file, $"/Length1 {subset.Length}", subset);
            var cmap = ToUnicode(use);
            pdf.SetStream(toUnicode, "", cmap.Span);
            fontRefs.Append("/F").Append(use.Index).Append(' ').Append(type0).Append(" 0 R ");
        }

        var imageRefs = new StringBuilder();
        for (var i = 0; i < images.Count; i++)
        {
            Guard.Check();
            var id = pdf.Reserve();
            WriteImage(pdf, id, images[i]);
            imageRefs.Append("/Im").Append(i + 1).Append(' ').Append(id).Append(" 0 R ");
        }
        pdf.Set(resources, $"<< /Font << {fontRefs}>> /XObject << {imageRefs}>> >>"); // one dictionary shared by every page

        var kids = new StringBuilder();
        for (var i = 0; i < scenes.Count; i++)
        {
            Guard.Check();
            int page = pdf.Reserve(), stream = pdf.Reserve();
            pdf.Set(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {N(scenes[i].Width)} {N(scenes[i].Height)}] /Contents {stream} 0 R /Resources {resources} 0 R >>");
            pdf.SetStream(stream, "", streams[i].Span);
            kids.Append(page).Append(" 0 R ");
        }
        pdf.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        pdf.Set(pages, $"<< /Type /Pages /Kids [{kids}] /Count {scenes.Count} >>");
        return pdf.Finish(catalog);
    }

    /// <summary>Content stream of one page; registers the fonts, glyphs and deduplicated images it uses.</summary>
    private static ByteBuffer PageContent(PageScene scene, Dictionary<SKTypeface, FontUse> fonts, List<SKImage> images, Dictionary<SKImage, int> imageIndex)
    {
        var content = new ByteBuffer(Math.Max(1024, scene.Ops.Count * 48));
        content.Ascii("1 0 0 -1 0 ").Num(scene.Height).Ascii(" cm\n"); // y grows downwards, like the scene
        SKTypeface? lastFace = null;
        FontUse? lastUse = null;

        for (var opIndex = 0; opIndex < scene.Ops.Count; opIndex++)
        {
            if ((opIndex & 255) == 0) Guard.Check();
            var op = scene.Ops[opIndex];
            switch (op)
            {
                case PageScene.TextOp text when text.Glyphs.Length > 0:
                    var typeface = text.Font.Typeface;
                    FontUse use;
                    if (ReferenceEquals(typeface, lastFace)) use = lastUse!;
                    else
                    {
                        if (!fonts.TryGetValue(typeface, out use!))
                        {
                            var program = FontProgram.Get(typeface) ?? throw new NotSupportedException($"No TrueType outlines: {typeface.FamilyName}");
                            fonts[typeface] = use = new FontUse(fonts.Count + 1, program);
                        }
                        lastFace = typeface;
                        lastUse = use;
                    }
                    var mapped = text.Source != null && text.Source.Length == text.Glyphs.Length;
                    var glyphs = text.Glyphs;
                    var source = text.Source;
                    if (text.NaturalWidths is not { } natural || glyphs.Length == 1)
                    {
                        content.Ascii("BT /F").Int(use.Index).Byte((byte)' ').Num(text.Font.Size).Ascii(" Tf ")
                            .Rgb(text.Color).Ascii(" rg 1 0 0 -1 ").Num(text.Positions[0].X).Byte((byte)' ').Num(text.Positions[0].Y).Ascii(" Tm <");
                        for (var i = 0; i < glyphs.Length; i++)
                        {
                            var glyph = glyphs[i];
                            content.Hex4(glyph);
                            use.Record(glyph, mapped ? source![i] : -1);
                        }
                        content.Ascii("> Tj ET\n");
                    }
                    else
                    {
                        var positions = text.Positions;
                        content.Ascii("BT /F").Int(use.Index).Byte((byte)' ').Num(text.Font.Size).Ascii(" Tf ").Rgb(text.Color).Ascii(" rg");
                        var first = 0;
                        for (var i = 1; i <= glyphs.Length; i++)
                        {
                            if ((i & 511) == 0) Guard.Check();
                            if (i < glyphs.Length && Math.Abs(positions[i].X - (positions[i - 1].X + natural[i - 1])) < 0.1f && Math.Abs(positions[i].Y - positions[i - 1].Y) < 0.05f) continue;
                            content.Ascii(" 1 0 0 -1 ").Num(positions[first].X).Byte((byte)' ').Num(positions[first].Y).Ascii(" Tm <");
                            for (var k = first; k < i; k++)
                            {
                                var glyph = glyphs[k];
                                content.Hex4(glyph);
                                use.Record(glyph, mapped ? source![k] : -1);
                            }
                            content.Ascii("> Tj");
                            first = i;
                        }
                        content.Ascii(" ET\n");
                    }
                    break;

                case PageScene.LineOp line:
                    content.Rgb(line.Color).Ascii(" RG ").Num(line.Width).Ascii(" w ")
                        .Num(line.X1).Byte((byte)' ').Num(line.Y1).Ascii(" m ")
                        .Num(line.X2).Byte((byte)' ').Num(line.Y2).Ascii(" l S\n");
                    break;

                case PageScene.ShapeOp shape:
                    if (shape.Fill is { } fill) content.Rgb(fill).Ascii(" rg ");
                    if (shape.Stroke is { } stroke) content.Rgb(stroke).Ascii(" RG ").Num(shape.StrokeWidth).Ascii(" w ");
                    AppendPath(content, shape.Kind, shape.Bounds);
                    content.Ascii(shape.Fill != null && shape.Stroke != null ? "B\n" : shape.Fill != null ? "f\n" : "S\n");
                    break;

                case PageScene.PathOp path:
                    if (path.Fill is { } pathFill) content.Rgb(pathFill).Ascii(" rg ");
                    if (path.Stroke is { } pathStroke) content.Rgb(pathStroke).Ascii(" RG ").Num(path.StrokeWidth).Ascii(" w ");
                    AppendOutline(content, path.Path);
                    var evenOdd = path.Path.FillType == SKPathFillType.EvenOdd ? "*" : "";
                    content.Ascii(path.Fill != null && path.Stroke != null ? "B" + evenOdd : path.Fill != null ? "f" + evenOdd : "S").Byte((byte)'\n');
                    break;

                case PageScene.ImageOp image:
                    if (!imageIndex.TryGetValue(image.Image, out var imNum))
                    {
                        images.Add(image.Image);
                        imageIndex[image.Image] = imNum = images.Count;
                    }
                    var r = image.Target;
                    content.Ascii("q ").Num(r.Width).Ascii(" 0 0 ").Num(-r.Height).Byte((byte)' ')
                        .Num(r.Left).Byte((byte)' ').Num(r.Bottom).Ascii(" cm /Im").Int(imNum).Ascii(" Do Q\n");
                    break;
            }
        }
        return content;
    }

    /// <summary>Any Skia path as PDF path operators; quadratic and conic pieces become cubic Béziers.</summary>
    private static void AppendOutline(ByteBuffer content, SKPath path)
    {
        void Point(SKPoint p) => content.Num(p.X).Byte((byte)' ').Num(p.Y).Byte((byte)' ');
        void Quad(SKPoint a, SKPoint control, SKPoint b)
        {
            Point(new SKPoint(a.X + (control.X - a.X) * 2 / 3, a.Y + (control.Y - a.Y) * 2 / 3));
            Point(new SKPoint(b.X + (control.X - b.X) * 2 / 3, b.Y + (control.Y - b.Y) * 2 / 3));
            Point(b);
            content.Ascii("c ");
        }
        using var iterator = path.CreateRawIterator();
        var points = new SKPoint[4];
        SKPathVerb verb;
        while ((verb = iterator.Next(points)) != SKPathVerb.Done)
        {
            switch (verb)
            {
                case SKPathVerb.Move: Point(points[0]); content.Ascii("m "); break;
                case SKPathVerb.Line: Point(points[1]); content.Ascii("l "); break;
                case SKPathVerb.Quad: Quad(points[0], points[1], points[2]); break;
                case SKPathVerb.Conic:
                    var quads = SKPath.ConvertConicToQuads(points[0], points[1], points[2], iterator.ConicWeight(), 2);
                    for (var i = 0; i + 2 < quads.Length; i += 2) Quad(quads[i], quads[i + 1], quads[i + 2]);
                    break;
                case SKPathVerb.Cubic: Point(points[1]); Point(points[2]); Point(points[3]); content.Ascii("c "); break;
                case SKPathVerb.Close: content.Ascii("h "); break;
            }
        }
    }

    /// <summary>Path of a rectangle, rounded rectangle (kind 1) or ellipse (kind 2); curves are cubic Béziers.</summary>
    private static void AppendPath(ByteBuffer content, int kind, SKRect r)
    {
        if (kind == 0) { content.Num(r.Left).Byte((byte)' ').Num(r.Top).Byte((byte)' ').Num(r.Width).Byte((byte)' ').Num(r.Height).Ascii(" re "); return; }
        float rx = kind == 2 ? r.Width / 2 : Math.Min(r.Width, r.Height) * 0.1667f, ry = kind == 2 ? r.Height / 2 : rx;
        float kx = rx * 0.5523f, ky = ry * 0.5523f;
        void Move(float x, float y) => content.Num(x).Byte((byte)' ').Num(y).Ascii(" m ");
        void Line(float x, float y) => content.Num(x).Byte((byte)' ').Num(y).Ascii(" l ");
        void Curve(float x1, float y1, float x2, float y2, float x, float y)
            => content.Num(x1).Byte((byte)' ').Num(y1).Byte((byte)' ').Num(x2).Byte((byte)' ').Num(y2).Byte((byte)' ').Num(x).Byte((byte)' ').Num(y).Ascii(" c ");
        Move(r.Left + rx, r.Top);
        Line(r.Right - rx, r.Top); Curve(r.Right - rx + kx, r.Top, r.Right, r.Top + ry - ky, r.Right, r.Top + ry);
        Line(r.Right, r.Bottom - ry); Curve(r.Right, r.Bottom - ry + ky, r.Right - rx + kx, r.Bottom, r.Right - rx, r.Bottom);
        Line(r.Left + rx, r.Bottom); Curve(r.Left + rx - kx, r.Bottom, r.Left, r.Bottom - ry + ky, r.Left, r.Bottom - ry);
        Line(r.Left, r.Top + ry); Curve(r.Left, r.Top + ry - ky, r.Left + rx - kx, r.Top, r.Left + rx, r.Top);
        content.Ascii("h ");
    }

    /// <summary>True when a JPEG's SOF frame header declares a single (greyscale) component.</summary>
    private static bool IsGreyscaleJpeg(ReadOnlySpan<byte> data)
    {
        var at = 2;
        while (at + 4 <= data.Length)
        {
            while (at < data.Length && data[at] != 0xFF) at++;
            while (at < data.Length && data[at] == 0xFF) at++;
            if (at >= data.Length) return false;
            var marker = data[at++];
            if (marker is 0xD8 or 0xD9 or 0x01 or (>= 0xD0 and <= 0xD7)) continue;
            if (at + 2 > data.Length) return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                return at + 7 < data.Length && data[at + 7] == 1;
            if (length < 2 || at + length > data.Length) return false;
            at += length;
        }
        return false;
    }

    private static unsafe void WriteImage(ObjectWriter pdf, int id, SKImage image)
    {
        using var encoded = image.EncodedData;
        if (encoded != null)
        {
            var span = encoded.AsSpan();
            if (span.Length > 3 && span[0] == 0xFF && span[1] == 0xD8)
            {
                var space = IsGreyscaleJpeg(span) ? "/DeviceGray" : "/DeviceRGB";
                // JPEG source is passed through untouched: no decode, no re-encode
                pdf.SetStream(id, $"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} /ColorSpace {space} /BitsPerComponent 8 /Filter /DCTDecode", span, compress: false);
                return;
            }
        }
        int width = image.Width, height = image.Height;
        var rgba = new byte[width * height * 4];
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        fixed (byte* p = rgba)
        {
            if (!image.ReadPixels(info, (nint)p, width * 4, 0, 0))
            {
                // fallback if direct read fails
                using var bitmap = SKBitmap.FromImage(image);
                var pixels = bitmap.Pixels;
                var fallbackRgb = new byte[pixels.Length * 3];
                for (var i = 0; i < pixels.Length; i++)
                {
                    var c = pixels[i];
                    var a = c.Alpha / 255f;
                    fallbackRgb[i * 3] = (byte)(c.Red * a + 255 * (1 - a));
                    fallbackRgb[i * 3 + 1] = (byte)(c.Green * a + 255 * (1 - a));
                    fallbackRgb[i * 3 + 2] = (byte)(c.Blue * a + 255 * (1 - a));
                }
                pdf.SetStream(id, $"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8", fallbackRgb);
                return;
            }
        }
        var count = width * height;
        var rgb = new byte[count * 3];
        for (int s = 0, d = 0; s < rgba.Length; s += 4, d += 3)
        {
            var a = rgba[s + 3];
            if (a == 255)
            {
                rgb[d] = rgba[s];
                rgb[d + 1] = rgba[s + 1];
                rgb[d + 2] = rgba[s + 2];
            }
            else if (a == 0)
            {
                rgb[d] = 255; rgb[d + 1] = 255; rgb[d + 2] = 255;
            }
            else
            {
                var af = a / 255f;
                var inv = 255f * (1f - af);
                rgb[d] = (byte)(rgba[s] * af + inv);
                rgb[d + 1] = (byte)(rgba[s + 1] * af + inv);
                rgb[d + 2] = (byte)(rgba[s + 2] * af + inv);
            }
        }
        pdf.SetStream(id, $"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8", rgb);
    }

    private static ByteBuffer ToUnicode(FontUse use)
    {
        var known = new List<(ushort Glyph, int Unicode)>(use.Used.Count);
        foreach (var g in use.Used)
            if (use.Unicode[g] >= 0) known.Add((g, use.Unicode[g]));

        var buf = new ByteBuffer(256 + known.Count * 16);
        buf.Ascii("/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def " +
                  "/CMapName /Adobe-Identity-UCS def /CMapType 2 def 1 begincodespacerange <0000> <FFFF> endcodespacerange\n");
        for (var i = 0; i < known.Count; i += 100)
        {
            var end = Math.Min(i + 100, known.Count);
            buf.Int(end - i).Ascii(" beginbfchar\n");
            for (var j = i; j < end; j++)
            {
                var (glyph, unicode) = known[j];
                buf.Byte((byte)'<').Hex4(glyph).Ascii("> <").Hex4(unicode).Ascii(">\n");
            }
            buf.Ascii("endbfchar\n");
        }
        buf.Ascii("endcmap CMapName currentdict /CMap defineresource pop end end");
        return buf;
    }

    private static string N(double value) => Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);

    private sealed class ObjectWriter
    {
        private readonly List<byte[]?> _objects = [];

        public int Reserve() { _objects.Add(null); return _objects.Count; }
        public void Set(int id, string body) => _objects[id - 1] = Encoding.ASCII.GetBytes(body);
        public void SetBytes(int id, ReadOnlySpan<byte> body) => _objects[id - 1] = body.ToArray();

        public void SetStream(int id, string dictionary, ReadOnlySpan<byte> data, bool compress = true)
        {
            ReadOnlySpan<byte> payload = data;
            byte[]? compressed = null;
            if (compress)
            {
                using var buffer = new MemoryStream(Math.Max(64, data.Length / 3));
                using (var zlib = new ZLibStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                {
#if NETFRAMEWORK
                    zlib.Write(data.ToArray(), 0, data.Length);
#else
                    zlib.Write(data);
#endif
                }
                compressed = buffer.GetBuffer();
                payload = compressed.AsSpan(0, (int)buffer.Length);
                dictionary += " /Filter /FlateDecode";
            }
            var head = Encoding.ASCII.GetBytes($"<< {dictionary} /Length {payload.Length} >>\nstream\n");
            var tail = "\nendstream"u8;
            var body = new byte[head.Length + payload.Length + tail.Length];
            head.CopyTo(body, 0);
            payload.CopyTo(body.AsSpan(head.Length));
            tail.CopyTo(body.AsSpan(head.Length + payload.Length));
            _objects[id - 1] = body;
        }

        public byte[] Finish(int root)
        {
            long estimated = 64 + _objects.Count * 40;
            foreach (var obj in _objects) if (obj != null) estimated += obj.Length;
            using var output = new MemoryStream((int)Math.Min(estimated, int.MaxValue));
            void Ascii(string text)
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                output.Write(bytes, 0, bytes.Length);
            }
            var header = "%PDF-1.7\n%\xE2\xE3\xCF\xD3\n"u8.ToArray();
            output.Write(header, 0, header.Length);
            var offsets = new long[_objects.Count];
            var nullBytes = "null"u8.ToArray();
            for (var i = 0; i < _objects.Count; i++)
            {
                offsets[i] = output.Position;
                Ascii($"{i + 1} 0 obj\n");
                var body = _objects[i] ?? nullBytes;
                output.Write(body, 0, body.Length);
                Ascii("\nendobj\n");
            }
            var xref = output.Position;
            Ascii($"xref\n0 {_objects.Count + 1}\n0000000000 65535 f \n");
            foreach (var offset in offsets) Ascii($"{offset:D10} 00000 n \n");
            Ascii($"trailer\n<< /Size {_objects.Count + 1} /Root {root} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            return output.ToArray();
        }
    }
}

/// <summary>
/// Parsed TrueType face, cached per typeface (bounded) for the process. Produces subsets that keep glyph ids
/// (so the content stream can use the layout's glyph ids directly) while truncating glyf/loca/hmtx/maxp/hhea at
/// the highest used glyph id.
/// </summary>
internal sealed class FontProgram
{
    private sealed class CacheEntry(FontProgram? program) { public readonly FontProgram? Program = program; }
    // Weakly keyed by SKTypeface: long-lived system fonts stay cached, while embedded fonts are freed once their PagedDocument is disposed.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SKTypeface, CacheEntry> Cache = new();

    private readonly byte[] _head, _hhea, _maxp, _hmtx, _glyf;
    private readonly byte[]? _cvt, _fpgm, _prep;
    private readonly uint[] _loca;
    private readonly int _numGlyphs, _numHMetrics;

    public int NumGlyphs => _numGlyphs;
    public int UnitsPerEm { get; }
    public short XMin { get; }
    public short YMin { get; }
    public short XMax { get; }
    public short YMax { get; }
    public short Ascent { get; }
    public short Descent { get; }
    public string PostScriptName { get; }

    public static FontProgram? Get(SKTypeface typeface)
    {
        if (Cache.TryGetValue(typeface, out var cached)) return cached.Program;
        FontProgram? built;
        try { built = new FontProgram(typeface); }
        catch (Exception) { built = null; }
        return Cache.GetValue(typeface, _ => new CacheEntry(built)).Program;
    }

    private static uint Tag(string tag) => (uint)(tag[0] << 24 | tag[1] << 16 | tag[2] << 8 | tag[3]);
    private static byte[]? Table(SKTypeface face, string tag) => face.TryGetTableData(Tag(tag), out var data) ? data : null;
    private static byte[] Required(SKTypeface face, string tag) => Table(face, tag) ?? throw new NotSupportedException("missing table " + tag);

    private FontProgram(SKTypeface face)
    {
        _head = Required(face, "head");
        _hhea = Required(face, "hhea");
        _maxp = Required(face, "maxp");
        _hmtx = Required(face, "hmtx");
        _glyf = Required(face, "glyf");
        var loca = Required(face, "loca");
        _cvt = Table(face, "cvt ");
        _fpgm = Table(face, "fpgm");
        _prep = Table(face, "prep");

        UnitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(_head.AsSpan(18));
        XMin = BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(36));
        YMin = BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(38));
        XMax = BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(40));
        YMax = BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(42));
        var longLoca = BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(50)) != 0;
        Ascent = BinaryPrimitives.ReadInt16BigEndian(_hhea.AsSpan(4));
        Descent = BinaryPrimitives.ReadInt16BigEndian(_hhea.AsSpan(6));
        _numHMetrics = BinaryPrimitives.ReadUInt16BigEndian(_hhea.AsSpan(34));
        _numGlyphs = BinaryPrimitives.ReadUInt16BigEndian(_maxp.AsSpan(4));

        _loca = new uint[_numGlyphs + 1];
        for (var i = 0; i <= _numGlyphs; i++)
            _loca[i] = longLoca ? BinaryPrimitives.ReadUInt32BigEndian(loca.AsSpan(i * 4)) : (uint)BinaryPrimitives.ReadUInt16BigEndian(loca.AsSpan(i * 2)) * 2;

        var name = new StringBuilder();
        foreach (var ch in face.FamilyName + (face.IsBold ? "-Bold" : "") + (face.IsItalic ? "-Italic" : ""))
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-') name.Append(ch);
        PostScriptName = name.Length > 0 ? name.ToString() : "Font";
    }

    public int Advance(ushort glyph)
    {
        if (_numHMetrics <= 0) return 0;
        var index = Math.Min(glyph, _numHMetrics - 1);
        var at = index * 4;
        return at + 2 <= _hmtx.Length ? BinaryPrimitives.ReadUInt16BigEndian(_hmtx.AsSpan(at)) : 0;
    }

    private ReadOnlySpan<byte> Outline(int glyph)
    {
        if ((uint)glyph >= (uint)_numGlyphs) return default;
        uint start = _loca[glyph], end = _loca[glyph + 1];
        return end > start && end <= _glyf.Length ? _glyf.AsSpan((int)start, (int)(end - start)) : default;
    }

    public byte[] Subset(IEnumerable<ushort> glyphs)
    {
        // closure over composite glyphs: a composite references other glyph ids that must stay too
        // every glyph is expanded once (.notdef = 0 included), so a composite that refers to itself cannot loop
        var keep = new HashSet<int>();
        var pending = new Stack<int>();
        void Enqueue(int g) { if ((uint)g < (uint)_numGlyphs && keep.Add(g)) pending.Push(g); }
        Enqueue(0);
        foreach (var g in glyphs) Enqueue(g);
        var maxGlyph = 0;
        var componentsSeen = 0;
        while (pending.Count > 0)
        {
            if ((++componentsSeen & 1023) == 0) Guard.Check();
            var glyph = pending.Pop();
            if (glyph > maxGlyph) maxGlyph = glyph;
            var data = Outline(glyph);
            if (data.Length < 10 || BinaryPrimitives.ReadInt16BigEndian(data) >= 0) continue;
            var at = 10;
            var parts = 0;
            while (at + 4 <= data.Length && ++parts <= 1024)
            {
                var flags = BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
                Enqueue(BinaryPrimitives.ReadUInt16BigEndian(data[(at + 2)..]));
                at += 4 + ((flags & 0x1) != 0 ? 4 : 2);
                if ((flags & 0x8) != 0) at += 2; else if ((flags & 0x40) != 0) at += 4; else if ((flags & 0x80) != 0) at += 8;
                if ((flags & 0x20) == 0) break;
            }
        }

        // Truncate glyf/loca/hmtx/maxp/hhea at maxGlyph + 1: glyph ids stay identical while dropping tens of thousands of
        // unused trailing slots in large fonts (Arial, Calibri, Segoe UI, CJK).
        var newNumGlyphs = Math.Min(_numGlyphs, maxGlyph + 1);
        var newNumHMetrics = Math.Min(_numHMetrics, newNumGlyphs);
        var hmtxBytes = newNumHMetrics * 4 + (newNumGlyphs - newNumHMetrics) * 2;
        byte[] hmtx, hhea, maxp;
        if (newNumGlyphs < _numGlyphs && hmtxBytes > 0 && hmtxBytes <= _hmtx.Length && _hhea.Length >= 36 && _maxp.Length >= 6)
        {
            hmtx = _hmtx.AsSpan(0, hmtxBytes).ToArray();
            hhea = (byte[])_hhea.Clone();
            BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34), (ushort)newNumHMetrics);
            maxp = (byte[])_maxp.Clone();
            BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4), (ushort)newNumGlyphs);
        }
        else
        {
            newNumGlyphs = _numGlyphs;
            hmtx = _hmtx;
            hhea = _hhea;
            maxp = _maxp;
        }

        var maxGlyfOut = Math.Min(Math.Max((long)_glyf.Length * 2, 1L << 20), 32L << 20);
        using var glyf = new MemoryStream();
        var loca = new byte[(newNumGlyphs + 1) * 4];
        for (var glyph = 0; glyph < newNumGlyphs; glyph++)
        {
            if ((glyph & 1023) == 0) Guard.Check();
            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(glyph * 4), (uint)glyf.Position);
            if (!keep.Contains(glyph)) continue;
            var outline = Outline(glyph);
            if (glyf.Position + outline.Length > maxGlyfOut)
                throw new ResourceLimitExceededException("The embedded font glyph table expands past the subset limit.");
#if NETFRAMEWORK
            if (outline.Length > 0) { var copy = outline.ToArray(); glyf.Write(copy, 0, copy.Length); }
#else
            glyf.Write(outline);
#endif
            while (glyf.Position % 4 != 0) glyf.WriteByte(0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(newNumGlyphs * 4), (uint)glyf.Position);

        var head = (byte[])_head.Clone();
        head.AsSpan(8, 4).Clear();                                   // checkSumAdjustment
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1);     // long loca

        var tables = new List<(string Tag, byte[] Data)> { ("glyf", glyf.ToArray()), ("head", head), ("hhea", hhea), ("hmtx", hmtx), ("loca", loca), ("maxp", maxp) };
        if (_cvt != null) tables.Add(("cvt ", _cvt));
        if (_fpgm != null) tables.Add(("fpgm", _fpgm));
        if (_prep != null) tables.Add(("prep", _prep));
        tables.Sort((a, b) => string.CompareOrdinal(a.Tag, b.Tag));

        var count = tables.Count;
        var power = 1; var log = 0;
        while (power * 2 <= count) { power *= 2; log++; }
        var size = 12 + 16 * count + tables.Sum(t => (t.Data.Length + 3) & ~3);
        var font = new byte[size];
        BinaryPrimitives.WriteUInt32BigEndian(font, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), (ushort)count);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(6), (ushort)(power * 16));
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(8), (ushort)log);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(10), (ushort)(count * 16 - power * 16));
        var offset = 12 + 16 * count;
        for (var i = 0; i < count; i++)
        {
            var (tag, data) = tables[i];
            data.CopyTo(font, offset);
            var record = font.AsSpan(12 + 16 * i);
            BinaryPrimitives.WriteUInt32BigEndian(record, Tag(tag));
            BinaryPrimitives.WriteUInt32BigEndian(record[4..], Checksum(font.AsSpan(offset, (data.Length + 3) & ~3)));
            BinaryPrimitives.WriteUInt32BigEndian(record[8..], (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(record[12..], (uint)data.Length);
            offset += (data.Length + 3) & ~3;
        }
        return font;
    }

    private static uint Checksum(ReadOnlySpan<byte> padded)
    {
        uint sum = 0;
        for (var i = 0; i + 4 <= padded.Length; i += 4) sum += BinaryPrimitives.ReadUInt32BigEndian(padded[i..]);
        return sum;
    }
}
