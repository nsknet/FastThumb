using System.Globalization;
using System.IO.Compression;
using System.Text;
using FastThumb.Fixed;
using FastThumb.Images;
using FastThumb.Slides;
using FastThumb.Tests.Fixtures;
using SkiaSharp;

namespace FastThumb.Tests;

/// <summary>Drawings, fixed pages, slides, pictures and videos: files that got past a limit, and ordinary ones a limit refused.</summary>
public partial class AuditSecurityRegressionTests
{
    // ---- Illustrator artwork ---------------------------------------------------------------------

    private static byte[] Artwork(int width, int height, string operators) =>
        Bytes($"%!PS-Adobe-3.0 EPSF-3.0\n%%Creator: Adobe Illustrator(R) 8.0\n%%BoundingBox: 0 0 {width} {height}\n%%EndComments\n{operators}\n%%EOF\n");

    /// <summary>A line that runs up and down <paramref name="points"/> times, each time somewhere else.</summary>
    private static string Zigzag(int points, int width, int height, string line = "L", string move = "m")
    {
        var random = new Random(1);
        var text = new StringBuilder($"0 0 {move}\n");
        for (var i = 1; i < points; i++) text.Append(random.Next(width)).Append(' ').Append((i & 1) * height).Append(' ').Append(line).Append('\n');
        return text.ToString();
    }

    private static SKColor[] Drawn(byte[] eps, int width, int height)
    {
        using var image = ManagedImages.Decode(eps, ".eps", DecodeRequest.Full(1 << 26))!;
        Assert.Equal((width, height), (image.Width, image.Height));
        var pixels = image.WriteToMemory<byte>();
        return Enumerable.Range(0, width * height).Select(i => new SKColor(pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2])).ToArray();
    }

    [Fact]
    public void Illustrator_edges_that_keep_changing_places_are_refused()
    {
        // 100 000 edges side by side in 50 rows: ten seconds in one call that cannot be interrupted
        var path = Zigzag(100_000, 1000, 50);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Drawn(Artwork(1000, 50, path + "f\n" + path + "f\n" + path + "f\n"), 1000, 50));
    }

    [Fact]
    public void Illustrator_dashes_too_small_to_see_are_drawn_as_a_solid_line()
    {
        var strokes = string.Concat(Enumerable.Repeat("0 0 m 3000 3000 L S\n", 12));
        SKColor[] pixels = [];
        Assert.Null(TestUtil.Within(Limit, () => pixels = Drawn(Artwork(3000, 3000, "1 J 700 w [0.13 0.13] 0 d 0 G\n" + strokes), 3000, 3000)));
        Assert.Equal(SKColors.Black, pixels[1500 * 3000 + 1500]);
        Assert.Equal(SKColors.White, pixels[100 * 3000 + 100]);
    }

    [Fact]
    public void Illustrator_dashes_and_wide_lines_of_ordinary_artwork_are_kept()
    {
        // a line along the bottom, 40 on and 40 off, and one wide enough to be the background
        var pixels = Drawn(Artwork(400, 100, "0.5 G 400 w 0 50 m 400 50 L S\n0 G 10 w [40 40] 0 d 0 20 m 400 20 L S"), 400, 100);
        Assert.Equal((byte)0, pixels[80 * 400 + 20].Red);
        Assert.Equal((byte)128, pixels[80 * 400 + 60].Red);
        Assert.Equal((byte)128, pixels[2 * 400 + 200].Red);
    }

    [Fact]
    public void Illustrator_clips_nested_deeper_than_eight_still_clip()
    {
        var nested = string.Concat(Enumerable.Range(0, 20).Select(i => $"q 0 0 m {200 - i * 5} 0 L {200 - i * 5} 200 L 0 200 L W n\n"));
        var pixels = Drawn(Artwork(200, 200, nested + "0 g 0 0 m 200 0 L 200 200 L 0 200 L f\n" + string.Concat(Enumerable.Repeat("Q\n", 20))), 200, 200);
        Assert.Equal(SKColors.Black, pixels[100 * 200 + 50]);
        Assert.Equal(SKColors.White, pixels[100 * 200 + 150]);
    }

    [Fact]
    public void Illustrator_clip_masks_do_not_add_up()
    {
        // sixty masks in force at once, each about two bytes for every pixel of a large page
        var clip = "q\n" + Zigzag(3000, 6000, 6000) + "W n\n";
        var error = TestUtil.Within(LongLimit, () => Drawn(Artwork(6000, 6000, string.Concat(Enumerable.Repeat(clip, 60)) + "0 g 0 0 m 6000 0 L 6000 6000 L f"), 6000, 6000));
        Assert.True(error is null or ResourceLimitExceededException, error?.ToString());
    }

    [Fact]
    public void Illustrator_maps_with_many_small_shapes_are_drawn()
    {
        var random = new Random(2);
        var map = new StringBuilder("0 g\n");
        for (var i = 0; i < 60_000; i++)
        {
            int x = random.Next(1000), y = random.Next(1000);
            map.Append($"{x} {y} m {x + 3} {y} L {x + 3} {y + 3} L {x} {y + 3} L f\n");
        }
        Assert.Null(TestUtil.Within(LongLimit, () => Drawn(Artwork(1000, 1000, map.ToString()), 1000, 1000)));
    }

    // ---- EPS sizes -------------------------------------------------------------------------------

    [Theory]
    [InlineData("%AI7_Thumbnail: 9000 8000 8\n%%BeginData: 4 Hex Bytes\n%0000\n%%EndData\n", 9000, 8000)]
    [InlineData("%%BeginPreview: 9000 8000 8 1\n%00\n%%EndPreview\n", 9000, 8000)]
    [InlineData("%%BeginPreview: 9000 8000 1 1\n%00\n%%EndPreview\n", 9000, 8000)]
    [InlineData("%%Creator: Adobe Illustrator(R) 8.0\n%%HiResBoundingBox: 0 0 8999.5 8000\n%%EndComments\n0 0 m 9 9 L S\n", 9000, 8000)]
    public void Eps_without_a_bounding_box_is_measured_without_decoding(string body, int width, int height)
    {
        var tight = new ThumbnailGenerator(ThumbnailOptions.Default with { Limits = new ResourceLimits { MaxPixels = 1_000_000 } });
        var info = tight.Inspect(Bytes("%!PS-Adobe-3.0 EPSF-3.0\n" + body));
        Assert.Equal((width, height), (info.Width, info.Height));
    }

    // ---- JPEG 2000 -------------------------------------------------------------------------------

    /// <summary>A codestream of one tile without data, with any number of 8-bit components.</summary>
    private static byte[] Jpeg2000Header(int width, int height, int components)
    {
        using var output = new MemoryStream();
        void U16(int v) { output.WriteByte((byte)(v >> 8)); output.WriteByte((byte)v); }
        void U32(int v) { U16(v >> 16); U16(v & 0xFFFF); }
        U16(0xFF4F);
        U16(0xFF51); U16(38 + 3 * components); U16(0); U32(width); U32(height); U32(0); U32(0); U32(width); U32(height); U32(0); U32(0); U16(components);
        for (var c = 0; c < components; c++) output.Write([7, 1, 1], 0, 3);
        U16(0xFF52); U16(12); output.Write([0, 0, 0, 1, 0, 0, 4, 4, 0, 1], 0, 10);
        U16(0xFF5C); U16(4); output.Write([0x40, 8 << 3], 0, 2);
        U16(0xFF90); U16(10); U16(0); U32(0); output.Write([0, 1], 0, 2);
        U16(0xFF93);
        output.Write(new byte[16], 0, 16);
        U16(0xFFD9);
        return output.ToArray();
    }

    [Fact]
    public void Jpeg2000_components_that_are_not_shown_are_not_decoded()
    {
        var tight = new ThumbnailGenerator(ThumbnailOptions.Default with { Limits = new ResourceLimits { MaxPixels = 5_000_000 } });
        var full = tight.Generate(Jpeg2000Header(2200, 2200, 16), "many.j2k").FullSize!;
        Assert.Equal((2200, 2200), (full.Width, full.Height));
    }

    [Fact]
    public void Jpeg2000_tile_that_takes_gigabytes_is_refused_before_it_is_allocated()
    {
        var before = GC.GetTotalMemory(false);
        // 268 megapixels, within MaxPixels: five gigabytes of samples and wavelet bands
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Generator.Generate(Jpeg2000Header(16384, 16384, 4), "large.j2k"));
        Assert.True(GC.GetTotalMemory(false) - before < 2L << 30);
    }

    // ---- XPS -------------------------------------------------------------------------------------

    private static byte[] Xps(IEnumerable<string> pages, params (string Name, byte[] Content, CompressionLevel Level)[] parts) => Zip.Build(
    [
        .. pages.Select((page, i) => ($"Documents/1/Pages/{i + 1}.fpage", Encoding.UTF8.GetBytes(
            $"<FixedPage xmlns=\"http://schemas.microsoft.com/xps/2005/06\" xmlns:x=\"http://schemas.microsoft.com/xps/2005/06/resourcedictionary-key\" Width=\"1000\" Height=\"1000\">{page}</FixedPage>"), CompressionLevel.Fastest)),
        .. parts,
    ]);

    [Fact]
    public void Xps_drawing_of_lines_that_span_the_page_is_drawn()
    {
        // 400 contour lines of 1 000 points: each one's bounds are as wide as the page, what it paints is next to nothing
        var random = new Random(3);
        var page = new StringBuilder();
        for (var line = 0; line < 400; line++)
        {
            double y = random.Next(1000);
            page.Append("<Path Stroke=\"#FF000000\" StrokeThickness=\"1\" Data=\"M 0,").Append(y.ToString(CultureInfo.InvariantCulture));
            for (var x = 1; x < 1400; x++)
                page.Append(" L ").Append(x).Append(',').Append((y += (random.NextDouble() - 0.5) * 40).ToString("F1", CultureInfo.InvariantCulture));
            page.Append("\"/>");
        }
        Assert.Null(TestUtil.Within(LongLimit, () => Generates(Xps([page.ToString()]), "map.xps")));
    }

    [Fact]
    public void Xps_paths_with_edges_as_tall_as_the_page_are_refused()
    {
        var path = $"<Path Fill=\"#FF000000\" Data=\"{Zigzag(70_000, 1000, 1000, "", "L").Replace("0 0 L", "M 0 0 L").Replace('\n', ' ')}\"/>";
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Generator.Generate(Xps([string.Concat(Enumerable.Repeat(path, 7))]), "edges.xps"));
    }

    [Fact]
    public void Xps_geometry_shared_by_all_pages_counts_each_time_it_is_placed()
    {
        var points = string.Join(" ", Enumerable.Range(0, 90_000).Select(i => $"{i % 1000},{i / 90}"));
        var dictionary = Encoding.UTF8.GetBytes(
            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/xps/2005/06\" xmlns:x=\"http://schemas.microsoft.com/xps/2005/06/resourcedictionary-key\">" +
            $"<PathGeometry x:Key=\"g\"><PathFigure StartPoint=\"0,0\"><PolyLineSegment Points=\"{points}\"/></PathFigure></PathGeometry></ResourceDictionary>");
        var page = "<FixedPage.Resources><ResourceDictionary Source=\"/shared.dict\"/></FixedPage.Resources>" + string.Concat(Enumerable.Range(0, 5).Select(i =>
            $"<Path Fill=\"#FF000000\" RenderTransform=\"1,0,0,1,{i},0\" Data=\"{{StaticResource g}}\"/>"));
        TestUtil.Throws<ResourceLimitExceededException>(LongLimit, () => XpsReader.Read(Xps(Enumerable.Repeat(page, 40), ("shared.dict", dictionary, CompressionLevel.Fastest))).Dispose());
        using var few = XpsReader.Read(Xps(Enumerable.Repeat(page, 3), ("shared.dict", dictionary, CompressionLevel.Fastest)));
        Assert.Equal([5, 5, 5], few.Pages.Select(p => p.Count));
    }

    [Fact]
    public void Xps_right_to_left_text_is_not_one_operation_a_glyph()
    {
        using var stream = SKTypeface.Default.OpenStream(out _);
        var font = new byte[stream.Length];
        Assert.Equal(font.Length, stream.Read(font, font.Length));
        var page = $"<Glyphs BidiLevel=\"1\" OriginX=\"900\" OriginY=\"50\" FontUri=\"/font.ttf\" FontRenderingEmSize=\"16\" Fill=\"#FF000000\" UnicodeString=\"{new string('a', 50_000)}\"/>";
        using var document = XpsReader.Read(Xps([page], ("font.ttf", font, CompressionLevel.Fastest)));
        Assert.InRange(document.Pages[0].Count, 1, 20);
    }

    // ---- PowerPoint 97 ---------------------------------------------------------------------------

    private static byte[] Record(int version, int instance, int type, params byte[][] content)
    {
        var length = content.Sum(c => c.Length);
        return [.. BitConverter.GetBytes((ushort)(version | instance << 4)), .. BitConverter.GetBytes((ushort)type), .. BitConverter.GetBytes(length), .. content.SelectMany(c => c)];
    }

    private static byte[] Ints(params int[] values) => values.SelectMany(BitConverter.GetBytes).ToArray();

    /// <summary>A presentation whose slides are records at the offsets given in <paramref name="body"/>, which follows an 8-byte gap.</summary>
    private static byte[] Presentation(byte[] body, IReadOnlyList<int> slides)
    {
        const int start = 8;
        using var stream = new MemoryStream();
        stream.Write(new byte[start], 0, start);
        stream.Write(body, 0, body.Length);
        var documentAt = (int)stream.Length;
        var document = Record(15, 0, 1000,
            Record(1, 0, 1001, Ints(5760, 4320, 0, 0, 0, 0, 0, 0, 0, 0)),
            Record(15, 0, 4080, slides.Select((_, i) => Record(0, 0, 1011, Ints(i + 2, 0, 0, 0, 0))).ToArray()));
        stream.Write(document, 0, document.Length);
        var directoryAt = (int)stream.Length;
        var directory = Record(0, 0, 6002, Ints((slides.Count + 1) << 20 | 1, documentAt), Ints(slides.Select(s => s + start).ToArray()));
        stream.Write(directory, 0, directory.Length);
        var editAt = (int)stream.Length;
        var edit = Record(0, 0, 4085, Ints(0, 0, 0, directoryAt, 1, 0, 0));
        stream.Write(edit, 0, edit.Length);
        return Compound(("PowerPoint Document", stream.ToArray()), ("Current User", [.. new byte[16], .. BitConverter.GetBytes(editAt), .. new byte[8]]));
    }

    /// <summary>A compound file with 512-byte sectors and every stream padded past the mini stream.</summary>
    private static byte[] Compound(params (string Name, byte[] Data)[] streams)
    {
        static int Sectors(int bytes) => (bytes + 511) / 512;
        var padded = streams.Select(s => (s.Name, Data: s.Data.Length < 4096 ? [.. s.Data, .. new byte[4096 - s.Data.Length]] : s.Data)).ToArray();
        var used = 1 + padded.Sum(s => Sectors(s.Data.Length));                         // the directory first
        var fatSectors = 1;
        while (fatSectors * 128 < used + fatSectors) fatSectors++;
        Assert.InRange(fatSectors, 1, 109);
        var fat = Enumerable.Repeat(0xFFFFFFFFu, fatSectors * 128).ToArray();
        var directory = new byte[512];
        void Entry(int index, string name, byte type, uint first, int size)
        {
            var bytes = Encoding.Unicode.GetBytes(name);
            bytes.CopyTo(directory, index * 128);
            BitConverter.GetBytes((ushort)(bytes.Length + 2)).CopyTo(directory, index * 128 + 64);
            directory[index * 128 + 66] = type;
            BitConverter.GetBytes(first).CopyTo(directory, index * 128 + 116);
            BitConverter.GetBytes(size).CopyTo(directory, index * 128 + 120);
        }
        Entry(0, "Root Entry", 5, 0xFFFFFFFE, 0);
        fat[0] = 0xFFFFFFFE;
        var file = new byte[512 * (1 + used + fatSectors)];
        var sector = 1;
        for (var i = 0; i < padded.Length; i++)
        {
            Entry(i + 1, padded[i].Name, 2, (uint)sector, padded[i].Data.Length);
            padded[i].Data.CopyTo(file, 512 * (1 + sector));
            for (var left = Sectors(padded[i].Data.Length); left > 0; left--, sector++) fat[sector] = left == 1 ? 0xFFFFFFFE : (uint)sector + 1;
        }
        directory.CopyTo(file, 512);
        for (var i = 0; i < fatSectors; i++) fat[used + i] = 0xFFFFFFFD;
        Buffer.BlockCopy(fat, 0, file, 512 * (1 + used), fatSectors * 512);
        BitConverter.GetBytes(0xE11AB1A1E011CFD0).CopyTo(file, 0);
        BitConverter.GetBytes((ushort)9).CopyTo(file, 30);
        BitConverter.GetBytes((ushort)6).CopyTo(file, 32);
        BitConverter.GetBytes(fatSectors).CopyTo(file, 44);
        BitConverter.GetBytes(4096).CopyTo(file, 56);
        BitConverter.GetBytes(0xFFFFFFFE).CopyTo(file, 60);
        BitConverter.GetBytes(0xFFFFFFFE).CopyTo(file, 68);
        for (var i = 0; i < 109; i++) BitConverter.GetBytes(i < fatSectors ? used + i : -1).CopyTo(file, 76 + i * 4);
        return file;
    }

    private static byte[] Rectangle() => Record(15, 0, 0xF004,
        Record(2, 1, 0xF00A, Ints(1, 0xA00)),
        Record(3, 2, 0xF00B, [.. BitConverter.GetBytes((ushort)385), .. Ints(0xFF), .. BitConverter.GetBytes((ushort)447), .. Ints(0x100010)]),
        Record(0, 0, 0xF010, [.. new short[] { 100, 100, 900, 900 }.SelectMany(BitConverter.GetBytes)]));

    [Fact]
    public void Ppt_slides_that_overlap_do_not_multiply_their_shapes()
    {
        // every slide has headers of its own, then a record that skips the headers of the others: all reach the same shapes
        const int slides = 300, shapes = 200, headers = 32;
        var shared = Enumerable.Range(0, shapes + 1).SelectMany(_ => Rectangle()).ToArray();
        var body = new byte[slides * headers + shared.Length];
        for (var i = 0; i < slides; i++)
        {
            void Header(int at, int version, int type, int length)
            {
                BitConverter.GetBytes((ushort)version).CopyTo(body, i * headers + at);
                BitConverter.GetBytes((ushort)type).CopyTo(body, i * headers + at + 2);
                BitConverter.GetBytes(length).CopyTo(body, i * headers + at + 4);
            }
            var rest = body.Length - i * headers;
            Header(0, 15, 1006, rest - 8);
            Header(8, 15, 0xF002, rest - 16);
            Header(16, 15, 0xF003, rest - 24);
            Header(24, 0, 0, (slides - 1 - i) * headers);
        }
        shared.CopyTo(body, slides * headers);
        var deck = PptReader.Read(Presentation(body, Enumerable.Range(0, slides).Select(i => i * headers).ToArray()));
        Assert.Equal(slides, deck.Slides.Count);
        Assert.Equal(shapes, deck.Slides[0].Shapes.Count);
        Assert.Equal(shapes, deck.Slides.Sum(s => s.Shapes.Count));
    }

    [Fact]
    public void Ppt_text_of_millions_of_empty_paragraphs_is_refused()
    {
        static byte[] Deck(int paragraphs) => Presentation(Record(15, 0, 1006, Record(15, 0, 0xF002, Record(15, 0, 0xF003, Rectangle(), Record(15, 0, 0xF004,
            Record(2, 202, 0xF00A, Ints(2, 0xA00)),
            Record(0, 0, 0xF010, new byte[8]),
            Record(15, 0, 0xF00D, Record(0, 0, 3999, Ints(4)), Record(0, 0, 4008, Bytes("a" + new string('\r', paragraphs)))))))), [0]);
        Assert.Equal(2_000, PptReader.Read(Deck(2_000)).Slides[0].Shapes.Single().Text.Count);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PptReader.Read(Deck(3_000_000)));
    }

    // ---- video -----------------------------------------------------------------------------------

    private static byte[] Box(string type, params byte[][] content) =>
        [.. BigEndian(8 + content.Sum(c => c.Length)), .. Bytes(type), .. content.SelectMany(c => c)];

    private static byte[] BigEndian(params int[] values) => values.SelectMany(v => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }).ToArray();

    private static int IndexOf(byte[] data, string text) => data.AsSpan().IndexOf(Bytes(text));

    /// <summary>
    /// An MP4 of AV1 tracks: each has its samples in one chunk at the start of <paramref name="data"/>, by their sizes, or
    /// <c>Same</c> samples of one byte when that is not 0.
    /// </summary>
    private static byte[] Mp4(byte[] data, params (int[] Sizes, int Same)[] tracks)
    {
        var source = File.ReadAllBytes(VideoFixtures.PathOf("av1.mp4"));
        byte[] Copy(string type)
        {
            var at = IndexOf(source, type) - 4;
            return source.AsSpan(at, source[at] << 24 | source[at + 1] << 16 | source[at + 2] << 8 | source[at + 3]).ToArray();
        }
        var file = Box("ftyp", Bytes("isom"), BigEndian(512), Bytes("isomav01"));
        var offset = file.Length + 8;
        byte[] Track((int[] Sizes, int Same) track)
        {
            var count = track.Same > 0 ? track.Same : track.Sizes.Length;
            return Box("trak", Copy("tkhd"), Box("mdia", Copy("mdhd"), Copy("hdlr"), Box("minf", Copy("vmhd"), Copy("dinf"), Box("stbl", Copy("stsd"),
                Box("stts", BigEndian(0, 1, count, 512)), Box("stss", BigEndian(0, 1, 1)), Box("stsc", BigEndian(0, 1, 1, count, 1)),
                Box("stsz", BigEndian(0, track.Same > 0 ? 1 : 0, count), track.Same > 0 ? [] : BigEndian(track.Sizes)), Box("stco", BigEndian(0, 1, offset))))));
        }
        return [.. file, .. Box("mdat", data), .. Box("moov", [Copy("mvhd"), .. tracks.Select(Track)])];
    }

    /// <summary>The first two samples of the AV1 fixture: a keyframe, then four pictures that are not shown and one that is.</summary>
    private static (byte[] Key, byte[] Next) Av1Samples()
    {
        var source = File.ReadAllBytes(VideoFixtures.PathOf("av1.mp4"));
        int sizes = IndexOf(source, "stsz") + 16, data = IndexOf(source, "mdat") + 4;
        int Size(int i) => source[sizes + i * 4 + 2] << 8 | source[sizes + i * 4 + 3];
        return (source.AsSpan(data, Size(0)).ToArray(), source.AsSpan(data + Size(0), Size(1)).ToArray());
    }

    [VideoLimitFact]
    public void Mp4_tables_of_all_tracks_together_are_bounded()
    {
        var (key, _) = Av1Samples();
        Generates(Mp4(key, ([key.Length], 0)), "one.mp4");
        // twelve tracks that declare ten million samples in a few bytes: gigabytes of tables, and each compared with all others
        var tracks = Enumerable.Repeat((Array.Empty<int>(), 10_000_000), 12).Append(([key.Length], 0)).ToArray();
        TestUtil.Throws<InvalidDocumentException>(Limit, () => Generator.Generate(Mp4(key, tracks), "tables.mp4"));
    }

    [VideoLimitFact]
    public void Av1_packet_of_pictures_that_are_never_shown_is_bounded()
    {
        var (key, next) = Av1Samples();
        var hidden = next.AsSpan(0, 2 + next[1]).ToArray();                            // OBU header, one byte of size, one picture
        double Shown(int count)
        {
            byte[] packet = [.. Enumerable.Repeat(hidden, count).SelectMany(h => h), .. next];
            using var stream = new MemoryStream(Mp4([.. key, .. packet], ([key.Length, packet.Length], 0)));
            using var image = FastThumb.Video.VideoFrame.Grab(stream, out var info, 0.9);
            return info.FrameTime;
        }
        Assert.True(Shown(8) > 0);
        Assert.Equal(0, Shown(2_000));                                                 // given up: the keyframe before it is shown
    }
}
