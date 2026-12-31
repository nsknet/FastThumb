using System.IO.Compression;
using System.Text;
using FastThumb.Scene;
using FastThumb.Tests.Fixtures;

namespace FastThumb.Tests;

/// <summary>
/// The PDF pre-flight: pages whose work PDFium would not bound are refused before PDFium sees the file (PDFium would
/// take the test host down with it), ordinary files in every container the format has pass, and damaged ones end in
/// the documented exception types.
/// </summary>
public class PdfPreflightTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);   // generous: a loaded CI machine must not make these flaky
    private static readonly ThumbnailGenerator Generator = new(ThumbnailOptions.Default with { Sizes = [100] });

    private const string Catalog = "<< /Type /Catalog /Pages 2 0 R >>";
    private const string OnePage = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
    private const string FormDictionary = "/Type /XObject /Subtype /Form /BBox [0 0 200 200]";

    // ---- building blocks -------------------------------------------------------------------------

    private static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] Stream(string dictionary, byte[] data) => Join(Bytes($"<< {dictionary} /Length {data.Length} >>\nstream\n"), data, Bytes("\nendstream"));

    private static byte[] Stream(string dictionary, string data) => Stream(dictionary, Bytes(data));

    /// <summary>Objects 1, 2, 3... with a cross-reference table; <paramref name="trailer"/> is added to the trailer dictionary.</summary>
    private static byte[] Pdf(IReadOnlyList<byte[]> objects, string trailer = "")
    {
        var output = new MemoryStream();
        void Write(string text) => output.Write(Bytes(text), 0, text.Length);
        Write("%PDF-1.7\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(output.Length);
            Write($"{i + 1} 0 obj\n");
            output.Write(objects[i], 0, objects[i].Length);
            Write("\nendobj\n");
        }
        var xref = output.Length;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R {trailer} >>\nstartxref\n{xref}\n%%EOF");
        return output.ToArray();
    }

    private static byte[] Pdf(params string[] objects) => Pdf(objects.Select(Bytes).ToArray());

    /// <summary>A page 200 points square with the given entries, as object 3 of a one-page document.</summary>
    private static byte[] Page(string entries) => Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] {entries} >>");

    /// <summary>Forms that each draw the next one twice: 2^levels fills from a few kilobytes. The first is object <paramref name="first"/>.</summary>
    private static IEnumerable<byte[]> Doubling(int first, int levels = 40) => Enumerable.Range(0, levels).Select(i =>
        i + 1 < levels
            ? Stream($"{FormDictionary} /Resources << /XObject << /X {first + i + 1} 0 R >> >>", "/X Do /X Do")
            : Stream(FormDictionary, "0 0 1 1 re f"));

    /// <summary>A page whose content is <paramref name="content"/> and whose /X is a form of 100 000 fills: 60 uses are over the limit.</summary>
    private static byte[] HeavyForm(byte[] content, string contentDictionary = "", string resources = "/XObject << /X 5 0 R >>") => Pdf(
    [
        Bytes(Catalog), Bytes(OnePage), Page($"/Contents 4 0 R /Resources << {resources} >>"),
        Stream(contentDictionary, content),
        // small rectangles (a ten-thousandth of the page each): what costs here is the operators, not the area
        Stream($"{FormDictionary} /Filter /FlateDecode", Zlib(Bytes(Repeat("0 0 2 2 re f\n", 100_000)))),
    ]);

    private static string Repeat(string text, int count) => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();

    private static byte[] Zlib(byte[] data)
    {
        var output = new MemoryStream();
        output.WriteByte(0x78);
        output.WriteByte(0x9C);
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(data, 0, data.Length);
        uint a = 1, b = 0;
        foreach (var value in data)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        var adler = b << 16 | a;
        for (var shift = 24; shift >= 0; shift -= 8) output.WriteByte((byte)(adler >> shift));
        return output.ToArray();
    }

    private static void Refused(byte[] pdf, int pages = 1)
    {
        var error = TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(pdf, pages));
        Assert.IsType<ResourceLimitExceededException>(error);
    }

    private static void Passes(byte[] pdf, int pages = 1) => Assert.Null(TestUtil.Within(Limit, () => PdfPreflight.Check(pdf, pages)));

    // ---- the bombs -------------------------------------------------------------------------------

    public static IEnumerable<object[]> Bombs()
    {
        object[] Case(string name, IEnumerable<byte[]> objects) => [name, Pdf(new[] { Bytes(Catalog), Bytes(OnePage) }.Concat(objects).ToArray())];
        const string draw = "/Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >>";
        var heavy = Stream($"{FormDictionary} /Filter /FlateDecode", Zlib(Bytes(Repeat("0 0 1 1 re f\n", 100_000))));

        yield return Case("forms that draw the next one twice", [Page(draw), Stream("", "/X Do"), .. Doubling(5)]);
        yield return Case("a form whose resources name the form itself",
            [Page(draw), Stream("", "/X Do"), Stream($"{FormDictionary} /Resources << /XObject << /X 5 0 R >> >>", "/X Do /X Do")]);
        yield return Case("the chain inside a tiling pattern",
        [
            Page("/Contents 4 0 R /Resources << /Pattern << /P 5 0 R >> >>"), Stream("", "/Pattern cs /P scn 0 0 200 200 re f"),
            Stream("/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 200 200] /XStep 200 /YStep 200 /Resources << /XObject << /X 6 0 R >> >>", "/X Do"),
            .. Doubling(6),
        ]);
        yield return Case("the chain inside a stroking pattern, the name escaped",
        [
            Page("/Contents 4 0 R /Resources << /Pattern << /P#20a 5 0 R >> >>"), Stream("", "/Pattern CS /P#20a SCN 0 0 200 200 re S"),
            Stream("/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 200 200] /XStep 200 /YStep 200 /Resources << /XObject << /X 6 0 R >> >>", "/X Do"),
            .. Doubling(6),
        ]);
        yield return Case("the chain inside a Type 3 glyph",
        [
            Page("/Contents 4 0 R /Resources << /Font << /F 5 0 R >> >>"), Stream("", "BT /F 20 Tf 10 100 Td (a) Tj ET"),
            Bytes("<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 6 0 R >> /Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] /Resources << /XObject << /X 7 0 R >> >> >>"),
            Stream("", "1000 0 d0 /X Do"), .. Doubling(7),
        ]);
        yield return Case("a Type 3 glyph of 1 000 fills shown 10 000 times",
        [
            Page("/Contents 4 0 R /Resources << /Font << /F 5 0 R >> >>"), Stream("", $"BT /F 20 Tf [({Repeat("a", 5_000)}) 10 <{Repeat("61", 5_000)}>] TJ ET"),
            Bytes("<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 6 0 R >> /Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>"),
            Stream("", "1000 0 d0 " + Repeat("0 0 1 1 re f ", 1_000)),
        ]);
        yield return Case("the chain inside a soft-mask group",
        [
            Page("/Contents 4 0 R /Resources << /ExtGState << /G 5 0 R >> >>"), Stream("", "/G gs 0 0 200 200 re f"),
            Bytes("<< /Type /ExtGState /SMask << /Type /Mask /S /Luminosity /G 6 0 R >> >>"),
            Stream($"{FormDictionary} /Group << /S /Transparency >> /Resources << /XObject << /X 7 0 R >> >>", "/X Do"), .. Doubling(7),
        ]);
        yield return Case("the chain in the appearance stream of an annotation",
        [
            Page("/Contents 4 0 R /Annots [5 0 R]"), Stream("", "0 0 1 1 re f"),
            Bytes("<< /Type /Annot /Subtype /Stamp /Rect [0 0 100 100] /AP << /N 6 0 R >> >>"), .. Doubling(6),
        ]);
        yield return Case("the chain behind one state of an annotation's appearance",
        [
            Page("/Contents 4 0 R /Annots [5 0 R]"), Stream("", "0 0 1 1 re f"),
            Bytes("<< /Type /Annot /Subtype /Widget /Rect [0 0 100 100] /AS /On /AP << /N << /On 6 0 R >> >> >>"), .. Doubling(6),
        ]);
        yield return Case("one long form drawn 40 000 times",
        [
            Page(draw), Stream("", Repeat("/X Do\n", 40_000)),
            Stream($"{FormDictionary} /Filter /FlateDecode", Zlib(Bytes(Repeat("0 0 200 200 re f\n", 100_000)))),
        ]);
        // F has no resources of its own: under the page's it draws a leaf 16 times, under each G's the G below 16 times
        var inherited = new List<byte[]>
        {
            Page($"/Contents 4 0 R /Resources << /XObject << /F 5 0 R /X 6 0 R /G {7 + 24} 0 R >> >>"), Stream("", "/F Do /G Do"),
            Stream(FormDictionary, Repeat("/X Do ", 16)), Stream(FormDictionary, "0 0 1 1 re f"),
        };
        for (var k = 0; k < 25; k++) inherited.Add(Stream($"{FormDictionary} /Resources << /XObject << /F 5 0 R /X {(k == 0 ? 6 : 7 + k - 1)} 0 R >> >>", "/F Do"));
        yield return Case("a form without resources that is cheap in one place and enormous in another", inherited);
        // the same without the form being entered twice: a form without resources, drawn by forms that give its /X another meaning
        yield return Case("a form without resources, measured once and drawn with heavier ones",
        [
            Page("/Contents 4 0 R /Resources << /XObject << /F 5 0 R /X 6 0 R /G 7 0 R >> >>"), Stream("", "/F Do " + Repeat("/G Do ", 60)),
            Stream(FormDictionary, "/X Do"), Stream(FormDictionary, "0 0 1 1 re f"),
            Stream($"{FormDictionary} /Resources << /XObject << /F 5 0 R /X 8 0 R >> >>", "/F Do"),
            heavy,
        ]);
        yield return Case("a tiling pattern with a step of 0.0001",
        [
            Page("/Contents 4 0 R /Resources << /Pattern << /P 5 0 R >> >>"), Stream("", "/Pattern cs /P scn 0 0 200 200 re f"),
            Stream("/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 1 1] /XStep 0.0001 /YStep 0.0001 /Resources << >>", "0 0 1 1 re f"),
        ]);
        yield return Case("a tiling pattern made tiny by the form it is used in",
        [
            Page(draw), Stream("", "q 0.0001 0 0 0.0001 0 0 cm /X Do Q"),
            Stream($"{FormDictionary} /Resources << /Pattern << /P 6 0 R >> >>", "/Pattern cs /P scn 0 0 200 200 re f"),
            Stream("/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 1 1] /XStep 1 /YStep 1 /Resources << >>", "0 0 1 1 re f"),
        ]);
        yield return Case("a tiling pattern whose cells overlap a thousand times",
        [
            Page("/Contents 4 0 R /Resources << /Pattern << /P 5 0 R >> >>"), Stream("", "/Pattern cs /P scn 0 0 200 200 re f"),
            Stream("/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 1000 1000] /XStep 1 /YStep 1 /Resources << >>", "0 0 1000 1000 re f"),
        ]);
        yield return Case("a form with empty resources that draws what only the page names",
        [
            Page("/Contents 4 0 R /Resources << /XObject << /X 5 0 R /Y 6 0 R >> >>"), Stream("", "/X Do"),
            Stream($"{FormDictionary} /Resources << >>", Repeat("/Y Do\n", 60)), heavy,
        ]);
        yield return Case("the content spread over several streams, the operator in another one than its operand",
        [
            Page("/Contents [4 0 R 6 0 R] /Resources << /XObject << /X 5 0 R >> >>"), Stream("", Repeat("/X Do\n", 59) + "/X"),
            heavy, Stream("", "Do"),
        ]);
    }

    [Theory]
    [MemberData(nameof(Bombs))]
    public void A_page_that_takes_too_much_work_is_refused(string name, byte[] pdf)
    {
        Assert.True(pdf.Length < 400_000, $"{name}: {pdf.Length:N0} bytes");
        Refused(pdf);
    }

    [Fact]
    public void The_generator_and_the_inspector_refuse_before_PDFium_is_reached()
    {
        // PDFium overflows its stack on this file, which ends the process: that the test host is still here is the proof
        var bomb = (byte[])Bombs().First()[1];
        TestUtil.Throws<ResourceLimitExceededException>(Limit * 3, () => Generator.Generate(bomb, "bomb.pdf"));
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Generator.Inspect(bomb));
        var text = new ThumbnailGenerator(ThumbnailOptions.Default with { Outputs = ThumbnailOutputs.Text });
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => text.Generate(bomb, "bomb.pdf"));
    }

    [Fact]
    public void Only_the_pages_asked_for_are_measured()
    {
        var objects = new List<byte[]>
        {
            Bytes(Catalog), Bytes("<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 2 >>"),
            Page("/Contents 4 0 R"), Stream("", "0 0 1 1 re f"),
            Page("/Contents 6 0 R /Resources << /XObject << /X 7 0 R >> >>"), Stream("", "/X Do"),
        };
        objects.AddRange(Doubling(7));
        var pdf = Pdf(objects);
        Passes(pdf, 1);
        Refused(pdf, 2);
        // page 1 is drawn, and PDFium never loads page 2 for a picture
        Assert.Equal(2, Generator.Generate(pdf, "two.pdf").PageCount);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => new ThumbnailGenerator(ThumbnailOptions.Default with { Outputs = ThumbnailOutputs.Text }).Generate(pdf, "two.pdf"));
    }

    // ---- ordinary files --------------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void An_ordinary_PDF_passes(int pages)
    {
        var pdf = PdfFiles.Pdf(pages);
        Passes(pdf, pages);
        Assert.Equal(pages, Generator.Generate(pdf, "a.pdf").PageCount);
    }

    [Fact]
    public void A_page_within_the_limit_passes()
    {
        // 5 uses of a form of 100 000 small rectangles filled: 1 500 000 (an operator each, and the least area)
        Passes(HeavyForm(Bytes(Repeat("/X Do\n", 5))));
        Refused(HeavyForm(Bytes(Repeat("/X Do\n", 20))));
    }

    [Fact]
    public void Painting_the_whole_page_costs_more_than_painting_a_corner()
    {
        // PDFium draws a form in one go, without the pauses a call can stop at: the area is what takes the time
        // (about 1.5 ms for each fill of a whole page at the default size, against microseconds for a small one)
        byte[] Fills(string draw, string rectangle, int count) => Pdf(
        [
            Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >>"),
            Stream("", draw),
            Stream($"{FormDictionary} /Filter /FlateDecode", Zlib(Bytes(Repeat(rectangle + " re f\n", count)))),
        ]);
        Passes(Fills("/X Do", "0 0 2 2", 100_000));
        Passes(Fills("/X Do", "0 0 200 200", 1_000));
        Refused(Fills("/X Do", "0 0 200 200", 5_000));
        // scaled up by whoever draws the form, the same small rectangles cover the page
        Refused(Fills("100 0 0 100 0 0 cm /X Do", "0 0 2 2", 5_000));
        // images paint their area too
        var image = Stream("/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", "x");
        Refused(Pdf(
        [
            Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >>"),
            Stream("", "/X Do"),
            Stream($"{FormDictionary} /Resources << /XObject << /I 6 0 R >> >>", Repeat("q 200 0 0 200 0 0 cm /I Do Q\n", 5_000)),
            image,
        ]));
    }

    [Fact]
    public void An_image_and_a_form_that_is_not_one_cost_nothing_more()
    {
        var image = Stream("/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", Repeat("/X Do ", 1000));
        Passes(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >>"), Stream("", Repeat("/X Do\n", 100_000)), image]));
    }

    [Fact]
    public void A_sensible_tiling_pattern_passes()
    {
        Passes(Pdf(
        [
            Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R /Resources << /Pattern << /P 5 0 R >> >>"), Stream("", "/Pattern cs /P scn 0 0 200 200 re f"),
            Stream("/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 4 4] /XStep 4 /YStep 4 /Matrix [0.5 0 0 0.5 0 0] /Resources << >>", "0 0 2 2 re f"),
        ]));
    }

    // ---- containers ------------------------------------------------------------------------------

    /// <summary>
    /// A PDF 1.5 file: catalogue, page tree and page inside an object stream, a cross-reference stream with a PNG
    /// predictor instead of a table. Object 4 is the content, object 5 the form /X, object 6 the object stream.
    /// </summary>
    private static byte[] Compressed(byte[] content, byte[] form)
    {
        var inside = new[] { Catalog, OnePage, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >> >>" };
        var header = new StringBuilder();
        var body = new StringBuilder();
        for (var i = 0; i < inside.Length; i++)
        {
            header.Append($"{i + 1} {body.Length} ");
            body.Append(inside[i]).Append('\n');
        }
        var container = Stream($"/Type /ObjStm /N {inside.Length} /First {header.Length} /Filter /FlateDecode", Zlib(Bytes(header.ToString() + body)));

        var output = new MemoryStream();
        void Write(byte[] bytes) => output.Write(bytes, 0, bytes.Length);
        Write(Bytes("%PDF-1.5\n"));
        var offsets = new long[8];
        foreach (var (number, value) in new[] { (4, content), (5, form), (6, container) })
        {
            offsets[number] = output.Length;
            Write(Join(Bytes($"{number} 0 obj\n"), value, Bytes("\nendobj\n")));
        }
        offsets[7] = output.Length;
        // entries of 1 + 2 + 1 bytes: free, three objects in stream 6, three at their offsets, and this stream itself
        var rows = new List<byte[]> { new byte[] { 0, 0, 0, 255 } };
        for (var i = 0; i < 3; i++) rows.Add([2, 0, 6, (byte)i]);
        for (var number = 4; number <= 7; number++) rows.Add([1, (byte)(offsets[number] >> 8), (byte)offsets[number], 0]);
        // PNG predictor "up": each row is stored as the difference to the one above
        var predicted = new MemoryStream();
        var above = new byte[4];
        foreach (var row in rows)
        {
            predicted.WriteByte(2);
            for (var i = 0; i < 4; i++) predicted.WriteByte((byte)(row[i] - above[i]));
            above = row;
        }
        Write(Join(Bytes("7 0 obj\n"),
            Stream("/Type /XRef /Size 8 /W [1 2 1] /Root 1 0 R /Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns 4 >>", Zlib(predicted.ToArray())),
            Bytes($"\nendobj\nstartxref\n{offsets[7]}\n%%EOF")));
        return output.ToArray();
    }

    [Fact]
    public void A_cross_reference_stream_and_an_object_stream_are_read()
    {
        var light = Stream(FormDictionary, "0 0 1 1 re f");
        var heavy = Stream(FormDictionary, Repeat("0 0 1 1 re f\n", 100_000));
        Passes(Compressed(Stream("", "/X Do"), light));
        Passes(Compressed(Stream("", Repeat("/X Do\n", 60)), light));
        Refused(Compressed(Stream("", Repeat("/X Do\n", 60)), heavy));
        Assert.Equal(1, Generator.Generate(Compressed(Stream("", "/X Do"), light), "a.pdf").PageCount);
    }

    [Fact]
    public void A_file_whose_cross_reference_stream_is_damaged_is_read_from_its_objects()
    {
        var heavy = Stream(FormDictionary, Repeat("0 0 1 1 re f\n", 100_000));
        var pdf = Compressed(Stream("", Repeat("/X Do\n", 60)), heavy);
        var text = Encoding.Latin1.GetString(pdf);
        var broken = Encoding.Latin1.GetBytes(text.Substring(0, text.LastIndexOf("startxref", StringComparison.Ordinal)) + "startxref\n99999999\n%%EOF");
        Refused(broken);   // the page is inside the object stream: found without the table
        var light = Compressed(Stream("", "/X Do"), Stream(FormDictionary, "0 0 1 1 re f"));
        text = Encoding.Latin1.GetString(light);
        Passes(Encoding.Latin1.GetBytes(text.Substring(0, text.LastIndexOf("startxref", StringComparison.Ordinal))));
    }

    /// <summary>The file with a second version of one object appended, as an editor saves a change.</summary>
    private static byte[] Updated(byte[] pdf, int number, byte[] value, int size)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var previous = int.Parse(text.Substring(text.LastIndexOf("startxref", StringComparison.Ordinal) + 10).Split('\n')[0]);
        var head = Join(pdf, Bytes($"\n{number} 0 obj\n"));
        var offset = head.Length - $"{number} 0 obj\n".Length;
        var body = Join(head, value, Bytes("\nendobj\n"));
        return Join(body, Bytes($"xref\n{number} 1\n{offset:D10} 00000 n \ntrailer\n<< /Size {size} /Root 1 0 R /Prev {previous} >>\nstartxref\n{body.Length}\n%%EOF"));
    }

    [Fact]
    public void The_newest_version_of_an_object_is_the_one_measured()
    {
        var bomb = HeavyForm(Bytes(Repeat("/X Do\n", 60)));
        var harmless = HeavyForm(Bytes("/X Do"));
        Refused(bomb);
        Passes(Updated(bomb, 4, Stream("", "/X Do"), 6));
        Refused(Updated(harmless, 4, Stream("", Repeat("/X Do\n", 60)), 6));
        // and the same when the tables are gone and the objects are found by scanning
        Passes(Join(Updated(bomb, 4, Stream("", "/X Do"), 6), Bytes("\nstartxref\n7\n%%EOF")));
        Refused(Join(Updated(harmless, 4, Stream("", Repeat("/X Do\n", 60)), 6), Bytes("\nstartxref\n7\n%%EOF")));
    }

    [Fact]
    public void A_broken_cross_reference_table_is_no_way_around_the_check()
    {
        var bomb = (byte[])Bombs().First()[1];
        var text = Encoding.Latin1.GetString(bomb);
        var table = text.IndexOf("xref\n", StringComparison.Ordinal);
        // no table at all, a startxref that points nowhere, offsets that are all wrong, and bytes in front of the header
        Refused(Encoding.Latin1.GetBytes(text.Substring(0, table)));
        Refused(Encoding.Latin1.GetBytes(text.Substring(0, text.LastIndexOf("startxref", StringComparison.Ordinal)) + "startxref\n5\n%%EOF"));
        Refused(Encoding.Latin1.GetBytes(text.Replace(" 00000 n ", " 00001 n ").Replace("00000000", "00000001")));
        Refused(Join(Bytes("junk in front\n"), bomb));
        var ordinary = PdfFiles.Pdf(2);
        text = Encoding.Latin1.GetString(ordinary);
        Passes(Encoding.Latin1.GetBytes(text.Substring(0, text.IndexOf("xref\n", StringComparison.Ordinal))), 2);
        Passes(Join(Bytes("junk in front\n"), ordinary), 2);
    }

    [Fact]
    public void A_file_without_a_table_is_measured_in_every_way_its_objects_can_be_found()
    {
        // PDFium has collected the objects of such a file in two ways: word by word, where a string hides what is in
        // it, and byte by byte, where it does not. /X is object 5; a second "5 0 obj" stands inside a string.
        const string harmless = "<< /Type /XObject /Subtype /Form /BBox [0 0 1 1] /Length 12 >>\nstream\n0 0 1 1 re f\nendstream";
        var heavy = Stream(FormDictionary, Repeat("0 0 1 1 re f\n", 100_000));
        byte[] File(byte[] five, string inString) => WithoutTable(Pdf(
        [
            Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >>"), Stream("", Repeat("/X Do\n", 60)), five,
            Bytes($"<< /Note (\n5 0 obj\n{inString}\nendobj\n) >>"),
        ]));
        // the heavy form is the real object, the harmless one only text: refused by the reading that skips strings
        Refused(File(heavy, harmless));
        // the other way round: refused by the reading that does not
        Refused(File(Bytes(harmless), "<< /Type /XObject /Subtype /Form /BBox [0 0 1 1] /Length 1400000 >>\nstream\n" + Repeat("0 0 1 1 re f\n", 100_000) + "\nendstream"));
        Passes(File(Bytes(harmless), harmless));
    }

    [Fact]
    public void An_object_that_is_both_in_the_file_and_in_an_object_stream_is_measured_as_both()
    {
        // without a table PDFium takes the one in the object stream; with one, whatever the table says
        var heavy = Stream(FormDictionary, Repeat("0 0 1 1 re f\n", 100_000));
        const string light = "<< /Type /XObject /Subtype /Form /BBox [0 0 1 1] /Length 12 >>\nstream\n0 0 1 1 re f\nendstream";
        var page = Page("/Contents 4 0 R /Resources << /XObject << /X 5 0 R /Y 7 0 R >> >>");
        // object 3 (the page) once more inside an object stream, there with resources that make /X the heavy form
        var inside = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << /X 7 0 R >> >> >>";
        var container = Stream($"/Type /ObjStm /N 1 /First 4", "3 0 " + inside);
        var pdf = Pdf([Bytes(Catalog), Bytes(OnePage), page, Stream("", Repeat("/X Do\n", 60)), Bytes(light), container, heavy]);
        Passes(pdf);   // the table names the page that stands in the file
        Refused(WithoutTable(pdf));
    }

    private static byte[] WithoutTable(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        return Encoding.Latin1.GetBytes(text.Substring(0, text.LastIndexOf("xref\n0", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_cross_reference_chain_that_leads_back_to_itself_ends()
    {
        var pdf = PdfFiles.Pdf(1);
        var text = Encoding.Latin1.GetString(pdf);
        var xref = text.Substring(text.LastIndexOf("startxref", StringComparison.Ordinal) + 10).Split('\n')[0];
        Passes(Encoding.Latin1.GetBytes(text.Replace("/Root 1 0 R", $"/Root 1 0 R /Prev {xref}")));
    }

    // ---- filters ---------------------------------------------------------------------------------

    private static byte[] AsciiHex(byte[] data) => Bytes(string.Concat(data.Select(b => b.ToString("x2"))) + ">");

    private static byte[] Ascii85(byte[] data)
    {
        var output = new StringBuilder();
        for (var i = 0; i < data.Length; i += 4)
        {
            var count = Math.Min(4, data.Length - i);
            uint group = 0;
            for (var n = 0; n < 4; n++) group = group << 8 | (n < count ? data[i + n] : (byte)0);
            if (group == 0 && count == 4)
            {
                output.Append('z');
                continue;
            }
            var digits = new char[5];
            for (var n = 4; n >= 0; n--, group /= 85) digits[n] = (char)('!' + group % 85);
            output.Append(digits, 0, count + 1);
        }
        return Bytes(output.Append("~>").ToString());
    }

    private static byte[] RunLength(byte[] data)
    {
        var output = new MemoryStream();
        for (var i = 0; i < data.Length;)
        {
            var run = 1;
            while (i + run < data.Length && run < 128 && data[i + run] == data[i]) run++;
            if (run > 1)
            {
                output.WriteByte((byte)(257 - run));
                output.WriteByte(data[i]);
                i += run;
                continue;
            }
            var count = Math.Min(128, data.Length - i);
            output.WriteByte((byte)(count - 1));
            output.Write(data, i, count);
            i += count;
        }
        output.WriteByte(128);
        return output.ToArray();
    }

    /// <summary>LZW without looking for repetitions: every byte is its own code, and the table is cleared before the codes grow past 9 bits.</summary>
    private static byte[] Lzw(byte[] data)
    {
        var output = new MemoryStream();
        int buffer = 0, held = 0;
        void Code(int code)
        {
            buffer = buffer << 9 | code;
            held += 9;
            while (held >= 8)
            {
                output.WriteByte((byte)(buffer >> (held - 8)));
                held -= 8;
            }
            buffer &= (1 << held) - 1;
        }
        for (var i = 0; i < data.Length; i++)
        {
            if (i % 250 == 0) Code(256);
            Code(data[i]);
        }
        Code(257);
        if (held > 0) output.WriteByte((byte)(buffer << (8 - held)));
        return output.ToArray();
    }

    public static IEnumerable<object[]> Filters()
    {
        // enough uses of the heavy form to pass the limit: the page is refused only when the content was decoded
        var content = Bytes(Repeat("/X Do\n", 60));
        yield return ["/Filter /FlateDecode", Zlib(content)];
        yield return ["/Filter /Fl", Zlib(content)];
        yield return ["/Filter [/FlateDecode]", Zlib(content)];
        yield return ["/Filter /ASCIIHexDecode", AsciiHex(content)];
        yield return ["/Filter /AHx", AsciiHex(content)];
        yield return ["/Filter /ASCII85Decode", Ascii85(content)];
        yield return ["/Filter /A85", Ascii85(content)];
        yield return ["/Filter /RunLengthDecode", RunLength(content)];
        yield return ["/Filter /RL", RunLength(content)];
        yield return ["/Filter /LZWDecode", Lzw(content)];
        yield return ["/Filter /LZW /DecodeParms << /EarlyChange 1 >>", Lzw(content)];
        yield return ["/Filter [/ASCII85Decode /FlateDecode]", Ascii85(Zlib(content))];
        yield return ["/Filter [/AHx /RL /Fl]", AsciiHex(RunLength(Zlib(content)))];
        yield return ["/Filter [/ASCIIHexDecode /LZWDecode] /DecodeParms [null << /EarlyChange 1 >>]", AsciiHex(Lzw(content))];
        // a predictor on text: every row of 6 bytes is stored as the difference to the row above
        var rows = new MemoryStream();
        for (var i = 0; i < content.Length; i += 6)
        {
            rows.WriteByte(2);
            for (var n = 0; n < 6; n++) rows.WriteByte((byte)(content[i + n] - (i == 0 ? 0 : content[i + n - 6])));
        }
        yield return ["/Filter /FlateDecode /DecodeParms << /Predictor 12 /Columns 6 >>", Zlib(rows.ToArray())];
        // what PDFium does with these was measured: a filter it does not know ends the decoding and the bytes are the
        // content; /Crypt is passed over; and a stream that inflates to nothing is read as it stands in the file
        yield return ["/Filter /DCTDecode", content];
        yield return ["/Filter [/ASCIIHexDecode /JBIG2Decode]", AsciiHex(content)];
        yield return ["/Filter [/Crypt /FlateDecode] /DecodeParms [<< /Name /Identity >> null]", Zlib(content)];
        yield return ["/Filter /FlateDecode", content];
        // inflated data that is cut short or damaged at the end still gives its beginning
        var cut = Zlib(Bytes(Repeat("/X Do\n", 60) + Repeat("% padding that will be lost\n", 2000)));
        yield return ["/Filter /FlateDecode", cut.AsSpan(0, cut.Length * 3 / 4).ToArray()];
        var damaged = Zlib(Join(Bytes(Repeat("/X Do\n", 60)), HostileFiles.Garbage(7, 30_000)));
        for (var i = damaged.Length - 2000; i < damaged.Length - 1900; i++) damaged[i] ^= 0x55;
        yield return ["/Filter /FlateDecode", damaged];
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public void A_content_stream_is_decoded_through_its_filters(string dictionary, byte[] content) => Refused(HeavyForm(content, dictionary));

    [Fact]
    public void A_stream_whose_length_is_wrong_or_in_another_object_is_still_read()
    {
        var content = Repeat("/X Do\n", 60);
        var form = Stream(FormDictionary, Repeat("0 0 1 1 re f\n", 100_000));
        byte[] File(string contentObject) => Pdf(
        [
            Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >>"), Bytes(contentObject), form, Bytes(content.Length.ToString()),
        ]);
        Refused(File($"<< /Length 6 0 R >>\nstream\n{content}\nendstream"));
        Refused(File($"<< /Length 3 >>\nstream\n{content}\nendstream"));
        Refused(File($"<< /Length 99999999 >>\nstream\r\n{content}\r\nendstream"));
        Refused(File($"<< >>\nstream\n{content}endstream"));
        Refused(File($"<< /Length 4 0 R >>\nstream\n{content}\nendstream"));   // its own length: not followed
    }

    [Fact]
    public void A_stream_that_inflates_to_more_than_the_limit_is_refused()
    {
        // 100 MB of spaces in 100 KB: as page content, as a form, behind a second filter, and as an object stream
        var spaces = new byte[100 << 20];
        spaces.AsSpan().Fill((byte)' ');
        var bomb = Zlib(spaces);
        Assert.True(bomb.Length < 1 << 20);
        Refused(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R"), Stream("/Filter /FlateDecode", bomb)]));
        Refused(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R /Resources << /XObject << /Y 5 0 R >> >>"), Stream("", "/Y Do"), Stream($"{FormDictionary} /Filter /FlateDecode", bomb)]));
        Refused(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R"), Stream("/Filter [/ASCIIHexDecode /FlateDecode]", AsciiHex(bomb))]));
        Refused(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R"), Stream("/Filter /RunLengthDecode", RunLength(new byte[70 << 20]))]));
        // found when the objects are collected from a file without a table
        var text = Encoding.Latin1.GetString(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R"), Stream("", "0 0 1 1 re f"), Stream("/Type /ObjStm /N 1 /First 4 /Filter /FlateDecode", bomb)]));
        Refused(Encoding.Latin1.GetBytes(text.Substring(0, text.LastIndexOf("xref\n0", StringComparison.Ordinal))));
    }

    // ---- content syntax --------------------------------------------------------------------------

    [Fact]
    public void The_data_of_an_inline_image_is_not_read_as_operators()
    {
        // 32 bytes of image data that hold "EI" and what looks like sixty uses of the heavy form
        var data = "abEIcd " + Repeat("/X Do ", 60);
        var image = $"BI /W {data.Length} /H 1 /BPC 8 /CS /G ID {data}\nEI\n";
        Passes(HeavyForm(Bytes("q 10 0 0 10 0 0 cm " + image + " Q /X Do")));
        // strings, comments and names are no operators either
        Passes(HeavyForm(Bytes($"({Repeat("/X Do ", 60)}) Tj\n% {Repeat("/X Do ", 60)}\n<{Repeat("2F5820446F20", 60)}> Tj /X#20Do /Do /X Do garbage 1e5 ]]> }}")));
        // and after the image the operators count again
        Refused(HeavyForm(Bytes(image + Repeat("/X Do ", 60))));
    }

    [Theory]
    [InlineData("BI /W 1 /H 1 /BPC 8 /CS /G ID x ]EI {0} EI")]              // PDFium ends the image at an EI after a delimiter
    [InlineData("BI /W 4 /H 1 /BPC 8 /CS /G ID  EI( EI {0}")]               // the first EI is data and opens a string for a careless reader
    [InlineData("BI /W 1 /H 1 /BPC 8 /CS /G ID x EI/a {0} EI")]             // an EI followed by a delimiter
    [InlineData("BI /W 2 /H 1 /BPC 8 /CS /G ID xxEI {0} EI")]               // an EI right behind the data
    [InlineData("BI /W 1 5 (]EI {0} ) ID zz EI")]                           // a dictionary that is none: the data starts early
    [InlineData("BI /W 1 /H 1 /BPC 8 /CS /G ID x EI q ( EI Q {0} ) Tj")]    // a second place, inside a string
    public void Operators_behind_any_place_where_PDFium_may_end_an_inline_image_are_counted(string content) =>
        Refused(HeavyForm(Bytes(string.Format(content, Repeat("/X Do ", 60)))));

    [Fact]
    public void Characters_that_PDFium_takes_for_spaces_separate_tokens()
    {
        var content = Bytes(Repeat("/X\u0080Doÿ", 60));
        Refused(HeavyForm(content));
    }

    // ---- encryption ------------------------------------------------------------------------------

    [Theory]
    [InlineData(PlainRc440, BombRc440)]
    [InlineData(PlainRc4128, BombRc4128)]
    [InlineData(PlainAes128, BombAes128)]
    [InlineData(PlainAes256, BombAes256)]
    [InlineData(PlainAes256Objstm, BombAes256Objstm)]
    public void A_file_encrypted_with_the_empty_user_password_is_decrypted_and_measured(string plain, string bomb)
    {
        var ordinary = Convert.FromBase64String(plain);
        Passes(ordinary);
        Assert.Equal(1, Generator.Generate(ordinary, "a.pdf").PageCount);   // PDFium opens it without a password as well
        // the same file with a form that draws itself: seen only when the content stream was decrypted
        var error = TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(Convert.FromBase64String(bomb), 1));
        Assert.Contains("draws itself", error.Message);
    }

    [Theory]
    [InlineData(UserAes256)]
    [InlineData(UserRc4128)]
    public void A_file_that_needs_a_password_is_unsupported(string file)
    {
        var error = TestUtil.Throws<UnsupportedFormatException>(Limit, () => PdfPreflight.Check(Convert.FromBase64String(file), 1));
        Assert.Contains("password", error.Message);
    }

    [Fact]
    public void A_security_handler_that_is_not_the_standard_one_is_unsupported()
    {
        var pdf = Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R"), Stream("", "0 0 1 1 re f"), Bytes("<< /Filter /Adobe.PubSec /V 4 >>")], "/Encrypt 5 0 R");
        TestUtil.Throws<UnsupportedFormatException>(Limit, () => PdfPreflight.Check(pdf, 1));
    }

    // ---- damaged and hostile structure -----------------------------------------------------------

    [Fact]
    public void Nesting_200_000_deep_does_not_overflow_the_stack()
    {
        var deep = Repeat("[", 200_000) + Repeat("]", 200_000);
        var dictionaries = Repeat("<< /A ", 200_000) + "1" + Repeat(" >>", 200_000);
        // in the content, in an object nobody uses, and in the objects the page is made of
        Passes(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R"), Stream("", deep + dictionaries), Bytes(deep), Bytes(dictionaries)]));
        Passes(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R /Resources 5 0 R /Annots 6 0 R"), Stream("", "/X Do"), Bytes(dictionaries), Bytes(deep)]));
        Passes(Pdf([Bytes(Catalog), Bytes(OnePage), Page($"/Contents 4 0 R /Resources {dictionaries} /Annots {deep}"), Stream("", "/X Do")]));
        // and when every object is parsed because the table is missing
        var broken = Encoding.Latin1.GetString(Pdf([Bytes(Catalog), Bytes(OnePage), Page("/Contents 4 0 R"), Stream("", deep), Bytes(deep), Bytes(dictionaries)]));
        Passes(Encoding.Latin1.GetBytes(broken.Substring(0, broken.LastIndexOf("xref\n0", StringComparison.Ordinal))));
    }

    [Fact]
    public void References_that_lead_in_circles_end()
    {
        // an object that is a reference to itself, a page tree that contains itself, a parent chain that never ends
        Passes(Pdf(Catalog, "<< /Type /Pages /Kids [3 0 R 2 0 R] /Count 2 /Parent 2 0 R >>", "<< /Type /Page /Parent 2 0 R /Contents 4 0 R /Resources 5 0 R >>", "4 0 R", "6 0 R", "5 0 R"));
        // two nodes that are each other's kid: PDFium walks them 1024 levels deep and then stops
        Passes(Pdf(Catalog, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", "<< /Type /Pages /Kids [2 0 R] /Count 1 >>"), 3000);
    }

    [Fact]
    public void A_page_tree_with_more_branches_than_can_be_walked_is_refused()
    {
        // 40 levels, each node twice the kid of the one above, and no page at the end: PDFium would look for page 1 forever
        var objects = new List<string> { Catalog };
        for (var level = 0; level < 40; level++) objects.Add($"<< /Type /Pages /Kids [{level + 3} 0 R {level + 3} 0 R] /Count 1 >>");
        objects.Add("<< /Type /Pages /Kids [] /Count 0 >>");
        Refused(Pdf(objects.ToArray()));
    }

    [Fact]
    public void The_page_tree_is_walked_and_its_count_not_believed()
    {
        var objects = new List<byte[]>
        {
            Bytes(Catalog), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            // an intermediate node that claims to hold no page at all, and gives its page the resources
            Bytes("<< /Type /Pages /Parent 2 0 R /Kids [4 0 R] /Count 0 /Resources << /XObject << /X 6 0 R >> >> >>"),
            Bytes("<< /Type /Page /Parent 3 0 R /MediaBox [0 0 200 200] /Contents 5 0 R >>"), Stream("", "/X Do"),
        };
        objects.AddRange(Doubling(6));
        Refused(Pdf(objects));
    }

    [Fact]
    public void A_truncated_file_is_read_as_far_as_it_goes_or_reported_as_damaged()
    {
        var pdf = PdfFiles.Pdf(3);
        for (var length = 1; length < pdf.Length; length += 37)
        {
            var cut = pdf.AsSpan(0, length).ToArray();
            var error = TestUtil.Within(Limit, () => PdfPreflight.Check(cut, 3));
            if (error != null) Assert.IsType<InvalidDocumentException>(error);
        }
        // cut in the middle of a bomb's objects: what is left of it is still measured
        var bomb = (byte[])Bombs().First()[1];
        Refused(bomb.AsSpan(0, Encoding.Latin1.GetString(bomb).LastIndexOf("xref\n0", StringComparison.Ordinal) - 10).ToArray());
    }

    [Fact]
    public void A_file_that_is_no_PDF_inside_is_reported_as_damaged()
    {
        Assert.IsType<InvalidDocumentException>(TestUtil.Within(Limit, () => PdfPreflight.Check("%PDF-1.7\n"u8.ToArray(), 1)));
        Assert.IsType<InvalidDocumentException>(TestUtil.Within(Limit, () => PdfPreflight.Check("no header at all"u8.ToArray(), 1)));
        Assert.IsType<InvalidDocumentException>(TestUtil.Within(Limit, () => PdfPreflight.Check(Pdf("<< /Type /Catalog >>"), 1)));
        for (var seed = 1; seed <= 20; seed++)
        {
            var data = HostileFiles.Garbage(seed, 20_000);
            "%PDF-1.7\n1 0 obj\n<<"u8.CopyTo(data);
            var error = TestUtil.Within(Limit, () => PdfPreflight.Check(data, 3));
            if (error != null) Assert.IsType<InvalidDocumentException>(error);
        }
    }

    [Fact]
    public void Cancellation_is_not_reported_as_a_damaged_file()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Generator.Generate(HeavyForm(Bytes(Repeat("/X Do\n", 20))), "a.pdf", cancel.Token));
    }

    // ---- files written by MuPDF 1.28 with the owner password "owner": the user password is empty, or "secret" --------

    private const string PlainRc440 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggMjI+PgpzdHJlYW0KtkqPstamr3Dzi37WJZh1T1w7bcLlXQplbmRzdHJlYW0KZW5kb2JqCgo1IDAgb2JqCjw8L1" +
        "R5cGUvWE9iamVjdC9TdWJ0eXBlL0Zvcm0vQkJveFswIDAgMjAwIDIwMF0vTGVuZ3RoIDIzPj4Kc3RyZWFtClrBv8Pmk2fXxmuaZrvVups3R3Ng1LIbCmVuZHN0cmVhbQplbmRvYmoKCnhyZWYKMCA2" +
        "CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDA0MiAwMDAwMCBuIAowMDAwMDAwMDg4IDAwMDAwIG4gCjAwMDAwMDAxNDAgMDAwMDAgbiAKMDAwMDAwMDI1NSAwMDAwMCBuIAowMDAwMDAwMzI2ID" +
        "AwMDAwIG4gCgp0cmFpbGVyCjw8L1NpemUgNi9Sb290IDEgMCBSL0lEWzwxRUMyQjAzQTAxQzI4MEMzQTJDMjk5MUU2QUMyQTQ3OD48MzM3MUY4ODUwMkE5NTlFREVBNkQ4QTQ0MTMxOUJCOEU+XS9F" +
        "bmNyeXB0PDwvRmlsdGVyL1N0YW5kYXJkL1IgMi9WIDEvTGVuZ3RoIDQwL1AgLTQvRW5jcnlwdE1ldGFkYXRhIHRydWUvTzxDOTI0MjI2ODdGQUNFRTY4NkUzNzNGMTBCNUM3RDA0NzM4MDUzMTUyRj" +
        "dFMkVFMzBFMTFDNjlFQzQ0MjU3NkFCPi9VPDIyQUQ2QTBFMTVFRjZGMzE2OEQ2NkE4MkE1MzlFNEMyQ0Y1QzM2NTFFMkEwRjE0MjUyNkY3MjhDOUIwQTVCOEY+Pj4+PgpzdGFydHhyZWYKNDQyCiUl" +
        "RU9GCg==";

    private const string BombRc440 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggNT4+CnN0cmVhbQrljEEqDQplbmRzdHJlYW0KZW5kb2JqCgo1IDAgb2JqCjw8L1R5cGUvWE9iamVjdC9TdWJ0eX" +
        "BlL0Zvcm0vQkJveFswIDAgMjAwIDIwMF0vUmVzb3VyY2VzPDwvWE9iamVjdDw8L1ggNSAwIFI+Pj4+L0xlbmd0aCAxMT4+CnN0cmVhbQr8rd1u3q1CpFi4iQplbmRzdHJlYW0KZW5kb2JqCgp4cmVm" +
        "CjAgNgowMDAwMDAwMDAwIDY1NTM1IGYgCjAwMDAwMDAwNDIgMDAwMDAgbiAKMDAwMDAwMDA4OCAwMDAwMCBuIAowMDAwMDAwMTQwIDAwMDAwIG4gCjAwMDAwMDAyNTUgMDAwMDAgbiAKMDAwMDAwMD" +
        "MwOCAwMDAwMCBuIAoKdHJhaWxlcgo8PC9TaXplIDYvUm9vdCAxIDAgUi9JRFs8NkIxMDc2QzI5NEMyQjdDM0JEQzJCQ0MzQjQzQjM0QzI+PENCNTM1RUM5OTA2QTk2RDJCNENDOERGQkM4M0YyQTVB" +
        "Pl0vRW5jcnlwdDw8L0ZpbHRlci9TdGFuZGFyZC9SIDIvViAxL0xlbmd0aCA0MC9QIC00L0VuY3J5cHRNZXRhZGF0YSB0cnVlL088QzkyNDIyNjg3RkFDRUU2ODZFMzczRjEwQjVDN0QwNDczODA1Mz" +
        "E1MkY3RTJFRTMwRTExQzY5RUM0NDI1NzZBQj4vVTwzOTA4REQ2RTMyRTdGMEUxRjEwMjczOTgyODZCQkYxQTM4MTc0MTI2MEE2NkJERDZDMkM0QTYyQ0M0NDM5NURGPj4+Pj4Kc3RhcnR4cmVmCjQ0" +
        "NgolJUVPRgo=";

    private const string PlainRc4128 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggMjI+PgpzdHJlYW0KJIWBo+vJTN7goKwLIPWC8+BtA3//awplbmRzdHJlYW0KZW5kb2JqCgo1IDAgb2JqCjw8L1" +
        "R5cGUvWE9iamVjdC9TdWJ0eXBlL0Zvcm0vQkJveFswIDAgMjAwIDIwMF0vTGVuZ3RoIDIzPj4Kc3RyZWFtCkAITBBml7T5NxgJ/m0hSoh8LXj6k/EOCmVuZHN0cmVhbQplbmRvYmoKCnhyZWYKMCA2" +
        "CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDA0MiAwMDAwMCBuIAowMDAwMDAwMDg4IDAwMDAwIG4gCjAwMDAwMDAxNDAgMDAwMDAgbiAKMDAwMDAwMDI1NSAwMDAwMCBuIAowMDAwMDAwMzI2ID" +
        "AwMDAwIG4gCgp0cmFpbGVyCjw8L1NpemUgNi9Sb290IDEgMCBSL0lEWzxDM0JBMUVDM0JCQzM5OTFBQzI5RTU3NDc0QTJCMTNDMj48M0Q3NjM4QTA4NDY0MTQzNTk1NjUwOTY1RjAyNzMwRDc+XS9F" +
        "bmNyeXB0PDwvRmlsdGVyL1N0YW5kYXJkL1IgMy9WIDIvTGVuZ3RoIDEyOC9QIC00L0VuY3J5cHRNZXRhZGF0YSB0cnVlL088NTY2RkE4NzNFRTMzQzc5N0NEM0I5MDRGREFERjgxNEFGQTM0REY5QT" +
        "M4RjZFRDQxQjk4NEUyQzZEQTJBQTZGNT4vVTw1MzRGNUREMDdFMEY3NDkyNUU2OTVCRUFCRjFFMjUwOTI4QkY0RTVFNEU3NThBNDE2NDAwNEU1NkZGRkEwMTA4Pj4+Pj4Kc3RhcnR4cmVmCjQ0Mgol" +
        "JUVPRgo=";

    private const string BombRc4128 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggNT4+CnN0cmVhbQoNZOsSegplbmRzdHJlYW0KZW5kb2JqCgo1IDAgb2JqCjw8L1R5cGUvWE9iamVjdC9TdWJ0eX" +
        "BlL0Zvcm0vQkJveFswIDAgMjAwIDIwMF0vUmVzb3VyY2VzPDwvWE9iamVjdDw8L1ggNSAwIFI+Pj4+L0xlbmd0aCAxMT4+CnN0cmVhbQpak9/PJTQH0IuOvAplbmRzdHJlYW0KZW5kb2JqCgp4cmVm" +
        "CjAgNgowMDAwMDAwMDAwIDY1NTM1IGYgCjAwMDAwMDAwNDIgMDAwMDAgbiAKMDAwMDAwMDA4OCAwMDAwMCBuIAowMDAwMDAwMTQwIDAwMDAwIG4gCjAwMDAwMDAyNTUgMDAwMDAgbiAKMDAwMDAwMD" +
        "MwOCAwMDAwMCBuIAoKdHJhaWxlcgo8PC9TaXplIDYvUm9vdCAxIDAgUi9JRFs8N0Q3RkMyOUUxNEMyOURDMkE5N0VDMjlEQzM4QkMyQUQ+KD99WU5cMzIyelwzNTBcMjM1XDMwM1pRSFwzNzY0YVxi" +
        "KV0vRW5jcnlwdDw8L0ZpbHRlci9TdGFuZGFyZC9SIDMvViAyL0xlbmd0aCAxMjgvUCAtNC9FbmNyeXB0TWV0YWRhdGEgdHJ1ZS9PPDU2NkZBODczRUUzM0M3OTdDRDNCOTA0RkRBREY4MTRBRkEzNE" +
        "RGOUEzOEY2RUQ0MUI5ODRFMkM2REEyQUE2RjU+L1U8ODAxOUI5QkJFNDMzMkQ1RTg2RjBGRTkxNzM5NkQ1M0UyOEJGNEU1RTRFNzU4QTQxNjQwMDRFNTZGRkZBMDEwOD4+Pj4+CnN0YXJ0eHJlZgo0" +
        "NDYKJSVFT0YK";

    private const string PlainAes128 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggNDg+PgpzdHJlYW0KNMWMeNGQwFz047BHXuTqeUKJiOoAupsHlKjGTRu45/kkhLN/qX4/Atdo2uKgymtxCmVuZH" +
        "N0cmVhbQplbmRvYmoKCjUgMCBvYmoKPDwvVHlwZS9YT2JqZWN0L1N1YnR5cGUvRm9ybS9CQm94WzAgMCAyMDAgMjAwXS9MZW5ndGggNDg+PgpzdHJlYW0KwMbBQUuM44jT7JaHnk6TmUv0syj6PABw" +
        "dSW/FZBft3kOp97XEqmqN0+4e2lhxTBICmVuZHN0cmVhbQplbmRvYmoKCnhyZWYKMCA2CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDA0MiAwMDAwMCBuIAowMDAwMDAwMDg4IDAwMDAwIG4gCj" +
        "AwMDAwMDAxNDAgMDAwMDAgbiAKMDAwMDAwMDI1NSAwMDAwMCBuIAowMDAwMDAwMzUyIDAwMDAwIG4gCgp0cmFpbGVyCjw8L1NpemUgNi9Sb290IDEgMCBSL0lEWzxDMkFBQzM5NTMyQzI4NzMzMDM0" +
        "NTc4QzNCMkMzOUYzOD48ODQwQjk1MTg2RTkxMjc4QzcxRDBCOTY3NjdDQTUxRjI+XS9FbmNyeXB0PDwvRmlsdGVyL1N0YW5kYXJkL1IgNC9WIDQvTGVuZ3RoIDEyOC9QIC00L0VuY3J5cHRNZXRhZG" +
        "F0YSB0cnVlL1N0bUYvU3RkQ0YvU3RyRi9TdGRDRi9DRjw8L1N0ZENGPDwvQXV0aEV2ZW50L0RvY09wZW4vQ0ZNL0FFU1YyL0xlbmd0aCAxNj4+Pj4vTzw1NjZGQTg3M0VFMzNDNzk3Q0QzQjkwNEZE" +
        "QURGODE0QUZBMzRERjlBMzhGNkVENDFCOTg0RTJDNkRBMkFBNkY1Pi9VPDIzRUNBMzE4Qjc2OUI0MkQ5NDZDQzEyNkYyNzRDQjYyMjhCRjRFNUU0RTc1OEE0MTY0MDA0RTU2RkZGQTAxMDg+Pj4+Pg" +
        "pzdGFydHhyZWYKNDkzCiUlRU9GCg==";

    private const string BombAes128 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggMzI+PgpzdHJlYW0KLwTf4vPQIVNV9Q//72ijScgaZbcff7fCU64CFrAxz/4KZW5kc3RyZWFtCmVuZG9iagoKNS" +
        "AwIG9iago8PC9UeXBlL1hPYmplY3QvU3VidHlwZS9Gb3JtL0JCb3hbMCAwIDIwMCAyMDBdL1Jlc291cmNlczw8L1hPYmplY3Q8PC9YIDUgMCBSPj4+Pi9MZW5ndGggMzI+PgpzdHJlYW0K7lA3wZrA" +
        "JbGDov3XSq9iLI8tFSkukNpqcQZJxfaP/mUKZW5kc3RyZWFtCmVuZG9iagoKeHJlZgowIDYKMDAwMDAwMDAwMCA2NTUzNSBmIAowMDAwMDAwMDQyIDAwMDAwIG4gCjAwMDAwMDAwODggMDAwMDAgbi" +
        "AKMDAwMDAwMDE0MCAwMDAwMCBuIAowMDAwMDAwMjU1IDAwMDAwIG4gCjAwMDAwMDAzMzYgMDAwMDAgbiAKCnRyYWlsZXIKPDwvU2l6ZSA2L1Jvb3QgMSAwIFIvSURbPEMzOEZDM0IzN0YyQTZBMzMw" +
        "MkMzOEYwM0MzOUZDMjg2PjxBNzUxQjAwRDVENTAzMTEzMUREMDNCNkIxOTI0QkQwMD5dL0VuY3J5cHQ8PC9GaWx0ZXIvU3RhbmRhcmQvUiA0L1YgNC9MZW5ndGggMTI4L1AgLTQvRW5jcnlwdE1ldG" +
        "FkYXRhIHRydWUvU3RtRi9TdGRDRi9TdHJGL1N0ZENGL0NGPDwvU3RkQ0Y8PC9BdXRoRXZlbnQvRG9jT3Blbi9DRk0vQUVTVjIvTGVuZ3RoIDE2Pj4+Pi9PPDU2NkZBODczRUUzM0M3OTdDRDNCOTA0" +
        "RkRBREY4MTRBRkEzNERGOUEzOEY2RUQ0MUI5ODRFMkM2REEyQUE2RjU+L1U8OTAzRDA0QjdGNEI0MDM5RjY5N0M3MDQwQzJDMTVFMkEyOEJGNEU1RTRFNzU4QTQxNjQwMDRFNTZGRkZBMDEwOD4+Pj" +
        "4+CnN0YXJ0eHJlZgo0OTUKJSVFT0YK";

    private const string PlainAes256 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggNDg+PgpzdHJlYW0KhODCZ0Etu4z6a+5bz6PL6KtyUDlfL3MxxVqwXbc2t1lw4cw1etlR1dvgYoyIVV8FCmVuZH" +
        "N0cmVhbQplbmRvYmoKCjUgMCBvYmoKPDwvVHlwZS9YT2JqZWN0L1N1YnR5cGUvRm9ybS9CQm94WzAgMCAyMDAgMjAwXS9MZW5ndGggNDg+PgpzdHJlYW0KPA//Qkb6rylAw1HeOgAmEjH5XtsK801+" +
        "AUzKpvoBD/iDC3KvaQ1n4MM7R6gyCIBQCmVuZHN0cmVhbQplbmRvYmoKCnhyZWYKMCA2CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDA0MiAwMDAwMCBuIAowMDAwMDAwMDg4IDAwMDAwIG4gCj" +
        "AwMDAwMDAxNDAgMDAwMDAgbiAKMDAwMDAwMDI1NSAwMDAwMCBuIAowMDAwMDAwMzUyIDAwMDAwIG4gCgp0cmFpbGVyCjw8L1NpemUgNi9Sb290IDEgMCBSL0lEWzwwOUMyOUFDMjgxQzNBMzYwNEQy" +
        "RjZEMUQ0QUMyOUVDMj48NDc2NzI5QTBGNEMxRDJFODM5ODQyRjhGQTU1NDE1MjI+XS9FbmNyeXB0PDwvRmlsdGVyL1N0YW5kYXJkL1IgNi9WIDUvTGVuZ3RoIDI1Ni9QIC00L0VuY3J5cHRNZXRhZG" +
        "F0YSB0cnVlL1N0bUYvU3RkQ0YvU3RyRi9TdGRDRi9DRjw8L1N0ZENGPDwvQXV0aEV2ZW50L0RvY09wZW4vQ0ZNL0FFU1YzL0xlbmd0aCAzMj4+Pj4vTzxGRTdEMDgzNjMxNzVCOTlDQ0EzNEU5MUVB" +
        "MEVFMEY2QUI3OThDNzk5M0U2MjZDODcyMkQ3MDREQjIxNjQ3ODE0MDQ2QzlGRUZEMTA1QUMyQzY3MEMzNEY0QUQ3OUY5NzY+L1U8ODlCRjM0NTlGMTU5RTU5RjM0NTFCNkFGRDYyMkM2MTI4N0QzOT" +
        "VBQzM0MjdFMjEyQTg4OTFDQUVBQjU3NUJFMEY3RTlEOUQwQjQ3MDZDNzNERjQzMjBCQjk5RDE0RTdFPi9PRTxFM0Q3RDkzQUQ2NUMxMTcyOEM4RUE2NTRGNjJFRjYzOTMxQjk4RDQ5MkM0NTgyOUM5" +
        "OTkwMENBMjUyNjNGQTlCPi9VRTw4ODMwODE1RkRFODlFNDZBQkY2NjA5RDAyMjMyRTc5ODQ0MEQzMEUzNUREMDA4Rjk4OEYzNzU1OTQxODJGMEQyPi9QZXJtczxEM0JBNkY5REJCRTE2NDM3NEMzND" +
        "A4RDgwNkRENTk0NT4+Pj4+CnN0YXJ0eHJlZgo0OTMKJSVFT0YK";

    private const string BombAes256 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggMzI+PgpzdHJlYW0KkFbNvBDmiNnidxbEuWZ5UF2VWmTpgKMdI76j9jMra1UKZW5kc3RyZWFtCmVuZG9iagoKNS" +
        "AwIG9iago8PC9UeXBlL1hPYmplY3QvU3VidHlwZS9Gb3JtL0JCb3hbMCAwIDIwMCAyMDBdL1Jlc291cmNlczw8L1hPYmplY3Q8PC9YIDUgMCBSPj4+Pi9MZW5ndGggMzI+PgpzdHJlYW0KC2JoQeFv" +
        "Lxs+BiIWKVm/L81bHn8ULB9GVgo3aSOOyoIKZW5kc3RyZWFtCmVuZG9iagoKeHJlZgowIDYKMDAwMDAwMDAwMCA2NTUzNSBmIAowMDAwMDAwMDQyIDAwMDAwIG4gCjAwMDAwMDAwODggMDAwMDAgbi" +
        "AKMDAwMDAwMDE0MCAwMDAwMCBuIAowMDAwMDAwMjU1IDAwMDAwIG4gCjAwMDAwMDAzMzYgMDAwMDAgbiAKCnRyYWlsZXIKPDwvU2l6ZSA2L1Jvb3QgMSAwIFIvSURbPDA3QzJCRTU4MDBDM0FBQzNB" +
        "N0MyQUNDMjk2QzM5REMyPjw5NTNBNUQwMDQ1ODhFQkJCQ0VCNTA4MUVGREQwN0I3RD5dL0VuY3J5cHQ8PC9GaWx0ZXIvU3RhbmRhcmQvUiA2L1YgNS9MZW5ndGggMjU2L1AgLTQvRW5jcnlwdE1ldG" +
        "FkYXRhIHRydWUvU3RtRi9TdGRDRi9TdHJGL1N0ZENGL0NGPDwvU3RkQ0Y8PC9BdXRoRXZlbnQvRG9jT3Blbi9DRk0vQUVTVjMvTGVuZ3RoIDMyPj4+Pi9PPDdCNENCRkMzMEIwMTczN0Y1MjNBMzJC" +
        "QzZGQzBENjVCMjM4RjhCNkNBRkI0MjY0ODg2QkZBRURGNkVBNTkyOEFERjgyODY4MzczMTlGMzAzQUIyOEUzMzk0QjJGQTUzQj4vVTwzNjgxNjI5OERCQTJCNzhDOEVCRTdFMTBFQkU5NDk3RkVFOU" +
        "U1Njc2Mjg4MDMwQjdDRERGQTYxQ0NDRDdCMzk5Rjk1NjkzMzRERDU3RTE2QkYzMTYxQzg5NTNDODA0NDY+L09FPDMwMkM0NUE2RTI3NDQxNEQ3MzlEQTZEODAxNjgwRjM2RjFGRUQ1RURCMkNEREY3" +
        "MEQ0N0VFRDY1MzI4RTQyQzA+L1VFPDA3QkQ3NEE2QTJEMDNDNDlBQjQwNUM0MEZEMEFBQjEyQjUwMkMyRjY2NDQyMjM5MUY5OEFCQkQzOTkwNThCQkY+L1Blcm1zPDhDMjFFNTY2QkE1OUY2M0MxRT" +
        "M1NzNCODIyNzEwMkI0Pj4+Pj4Kc3RhcnR4cmVmCjQ5NQolJUVPRgo=";

    private const string BombAes256Objstm =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjQgMCBvYmoKPDwvTGVuZ3RoIDMyPj4Kc3" +
        "RyZWFtCjDacMQozBhUEMaQ2tPbJx3h9TVTSn05jaz6njiKYhBFCmVuZHN0cmVhbQplbmRvYmoKCjUgMCBvYmoKPDwvVHlwZS9YT2JqZWN0L1N1YnR5cGUvRm9ybS9CQm94WzAgMCAyMDAgMjAwXS9S" +
        "ZXNvdXJjZXM8PC9YT2JqZWN0PDwvWCA1IDAgUj4+Pj4vTGVuZ3RoIDMyPj4Kc3RyZWFtCiy0++UUrHXvxhtk+muxuf/fUYZVbdtleH/IUmXmyUtGCmVuZHN0cmVhbQplbmRvYmoKCjYgMCBvYmoKPD" +
        "wvVHlwZS9PYmpTdG0vRmlyc3QgOS9OIDIvTGVuZ3RoIDE2MD4+CnN0cmVhbQpo+N19QPur8iYFDWYjgjYg7xpmCcoJnBo2b61H0Y6CurfsOPB8TP3JDpRch0oER3bYriQrzZ5WZFydRxlOXYn2BAOH" +
        "i6XiQ3jhrtCvdgb4kFRiCYeE7AiwzE7aU3plIc6K9EXhJ1+YCCMLyxarkhquBj/DNxrDNdhG9cQA7dXTbQvDk9rNfWtyhvo/3HHtpSrCLGEqCffWKt++ADDD8he0CmVuZHN0cmVhbQplbmRvYmoKCj" +
        "cgMCBvYmoKPDwvVHlwZS9YUmVmL1Jvb3QgMSAwIFIvSURbPDU5QzJCMzVGNTg3REMzQkVDMjk5QzM5MDI1NUYzNEMyPjw5M0RERURFQkUyRjAyOUU3RkUyNjU1OUY3QkJDQzBDMT5dL0VuY3J5cHQ8" +
        "PC9GaWx0ZXIvU3RhbmRhcmQvUiA2L1YgNS9MZW5ndGggMjU2L1AgLTQvRW5jcnlwdE1ldGFkYXRhIHRydWUvU3RtRi9TdGRDRi9TdHJGL1N0ZENGL0NGPDwvU3RkQ0Y8PC9BdXRoRXZlbnQvRG9jT3" +
        "Blbi9DRk0vQUVTVjMvTGVuZ3RoIDMyPj4+Pi9PPEQ0MjYyOUVDNkJFQjZGNDZDQ0RDRkRCNUUwRDJCODI3M0ExRTcxMzAyRkM3MDI3Nzk1MUUzRDVDODkwM0Q5NEU0MkY2Nzk5NTE0MkU3QjQ4QjVE" +
        "NjJBQzc1NUI5RkZBMz4vVTwzMkQ2QTE4MkY0NTJEMzk1QjExQzc2RTQzQkZEQzBBNkM1QTgyODBBNUZBMzI4MjU3MUQzQjU4MTU4RUNGMzhBRkUxQ0M4N0YxOTk0RjlDMTk0NjVFMDExODhDN0JFMT" +
        "U+L09FPEU2RTRGN0JENThGODA2N0UyRUFBNDZDNjA4NjY2MzFBMzAyMjYxRUIxN0FDOTg3MDBEQjBFQTk0MkEwRkE5OEU+L1VFPEFFRjFDNTg2RTFCREI2MzI2NTE4NEQwMTAyMkY0MDYzNUM2MUJC" +
        "MjZCQTEzNzY3QTZCQzZGNTYzMzU3QjM3MEE+L1Blcm1zPDFCOTEyRjY5NDVFN0VFMDE0QzNCMzExMjI5RDY2MkIwPj4+L1NpemUgOC9XWzEgNCAxXS9JbmRleFswIDhdL0xlbmd0aCA0OD4+CnN0cm" +
        "VhbQoAAAAAAP8BAAAAKgACAAAABgACAAAABgEBAAAAWAABAAAAqQABAAABSAABAAACMgAKZW5kc3RyZWFtCmVuZG9iagoKc3RhcnR4cmVmCjU2MgolJUVPRgo=";

    private const string PlainAes256Objstm =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjQgMCBvYmoKPDwvTGVuZ3RoIDQ4Pj4Kc3" +
        "RyZWFtCr30HZzdB0hiIN66ip2qr9j6MCwuj7o/uyrSlO91eS4bZbl9nC6Tgw+e1OX082h4oQplbmRzdHJlYW0KZW5kb2JqCgo1IDAgb2JqCjw8L1R5cGUvWE9iamVjdC9TdWJ0eXBlL0Zvcm0vQkJv" +
        "eFswIDAgMjAwIDIwMF0vTGVuZ3RoIDQ4Pj4Kc3RyZWFtCs1ZGEwWWDOz9njGWsju995C5LaesXmB0vsJA9HuAjUdMU8xuWX8I50PLyrczzi8uwplbmRzdHJlYW0KZW5kb2JqCgo2IDAgb2JqCjw8L1" +
        "R5cGUvT2JqU3RtL0ZpcnN0IDkvTiAyL0xlbmd0aCAxNjA+PgpzdHJlYW0KNnTLHzyOOVPU5+o2RNqQX/RQjzRPr3UPUiU6NfPNOks1qrMNMxD/nFqXmrYrHpiWkcATanYSfi07/CZDoIz2h4BZxE4P" +
        "FP0Bk5kv40coOmoCEovlaZE3mL3kb+cxUvOCLiFH2rGZYnKz29SWEKWRsGUeAuixoTKZuIvO/7m2Jpmq91pa9kTJ1Yz/HGnyCbXUcmUYWoEiqPUc3hV56twWGAplbmRzdHJlYW0KZW5kb2JqCgo3ID" +
        "Agb2JqCjw8L1R5cGUvWFJlZi9Sb290IDEgMCBSL0lEWzxDM0EwMDM3OTdDMTE1REMzODVDMzk1N0VDM0IwQzJCRT48MzQ1MUQyRjI4RTk3NkQyRkJFNjk0ODNENjcwRUY5NjQ+XS9FbmNyeXB0PDwv" +
        "RmlsdGVyL1N0YW5kYXJkL1IgNi9WIDUvTGVuZ3RoIDI1Ni9QIC00L0VuY3J5cHRNZXRhZGF0YSB0cnVlL1N0bUYvU3RkQ0YvU3RyRi9TdGRDRi9DRjw8L1N0ZENGPDwvQXV0aEV2ZW50L0RvY09wZW" +
        "4vQ0ZNL0FFU1YzL0xlbmd0aCAzMj4+Pj4vTzxCRkJGNjk5MjE2MTVBNjJBMUFGNjQ5NzI4OEJEMjU2RTYyRjM5REMwRjRERDhEMTY1MjIxRDkwQTZERDVEREUyNUE0NkE3MUJBMUExRDA5ODQyMkU0" +
        "N0UwOUQ2NUVEQkQ+L1U8RkE3NzIzM0M4MTIzM0E5QzM4MjYwRTJGRTBEQUUxNUUzQTAyNEM5NTk1RTA2NkFERjMyMDVBQTg3NkI1NzQxMkU3OERDMkEzQjFEREM1RTc5NjgyOUNDQzU2NzgyNDBDPi" +
        "9PRTw4NzNGMTJCQjE4N0FCNDk3RjQxMDNDNzM1MkJFODcyNjdGRTBENzNGRDRGM0I4QzU2NUY3NTQ3MkM1Q0Y2NjZEPi9VRTw4MDI3MjBCNDQwODQ1RTJCRTE3Q0ZCRjE4RDg2QTRERjE3MjE0NUMy" +
        "MTY0NTg4NTAyQkZCMURBQ0MxNTVBODk0Pi9QZXJtczxGQzFBNTc3NkNEQUVCREFGQzAwQzVDMkJDNDRBQjM1Mz4+Pi9TaXplIDgvV1sxIDQgMV0vSW5kZXhbMCA4XS9MZW5ndGggNDg+PgpzdHJlYW" +
        "0KAAAAAAD/AQAAACoAAgAAAAYAAgAAAAYBAQAAAFgAAQAAALkAAQAAAUYAAQAAAjAACmVuZHN0cmVhbQplbmRvYmoKCnN0YXJ0eHJlZgo1NjAKJSVFT0YK";

    private const string UserAes256 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggNDg+PgpzdHJlYW0KIfM4vQu+nJibsqQMbmxofuaOZDTccLFiINWyXSWGyfm+6EcuAdph9/DVVi3iHCZqCmVuZH" +
        "N0cmVhbQplbmRvYmoKCjUgMCBvYmoKPDwvVHlwZS9YT2JqZWN0L1N1YnR5cGUvRm9ybS9CQm94WzAgMCAyMDAgMjAwXS9MZW5ndGggNDg+PgpzdHJlYW0KtJQ05tw6QwfeWh25JIKKYuSjKzv3tCVR" +
        "ikFzIEIwUyyB0BEbKSm7h+aI//H51Mt3CmVuZHN0cmVhbQplbmRvYmoKCnhyZWYKMCA2CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDA0MiAwMDAwMCBuIAowMDAwMDAwMDg4IDAwMDAwIG4gCj" +
        "AwMDAwMDAxNDAgMDAwMDAgbiAKMDAwMDAwMDI1NSAwMDAwMCBuIAowMDAwMDAwMzUyIDAwMDAwIG4gCgp0cmFpbGVyCjw8L1NpemUgNi9Sb290IDEgMCBSL0lEWzwwMDBDQzNBMEMyQUUzRDM2MkRD" +
        "M0EyMTMwMEMyQTM0Nz48RDEwM0EyQjNBNkZDODIyMUE3QjcwOUQ1QzMzOERFQjU+XS9FbmNyeXB0PDwvRmlsdGVyL1N0YW5kYXJkL1IgNi9WIDUvTGVuZ3RoIDI1Ni9QIC00L0VuY3J5cHRNZXRhZG" +
        "F0YSB0cnVlL1N0bUYvU3RkQ0YvU3RyRi9TdGRDRi9DRjw8L1N0ZENGPDwvQXV0aEV2ZW50L0RvY09wZW4vQ0ZNL0FFU1YzL0xlbmd0aCAzMj4+Pj4vTzxCRkVBQTU2MEUwMzRGMDVBMDZCNjRFREZD" +
        "RDAzMDcxRUIwQ0E1NUFFQjk2NUVEM0QzMTVGQTE0NDhDQ0ZFNjY5MzlEQjFEMUU2RjFBNkI2Nzc3M0M2MUY5MUMxNTEwREU+L1U8QjZDQUM1QjhEODY3OUQyQjcyODIwODM1RDM3MzE2RDU4NDU3Qk" +
        "ZDRDlGMEY5N0Q2ODM4QUZBMjgzOEE3REZCNTRDRjczRTkxNEU5RjlDNjM2OUZGQkEyMkMzMDc1RjFGPi9PRTwwQTBBNjg2Mjk0OUZEQTRERDM1RjAyQTMxOERBREQzOEQ3QURFRTE4Njk3RTBDNUVF" +
        "OTg4QzBDMzgxNTgwOURGPi9VRTxDRDkzODU1RkE0MTgxODU2RjVCMTBFNzY1QUM5Nzg0Mjk1MDA3MjRERDQ4MjMzNEFEODg1NDAxNkJERTQ5NkNEPi9QZXJtczw1NTI2RkY4MUYxNUM3NThFMDIxNT" +
        "Y3Q0Q0NThCNTZDRD4+Pj4+CnN0YXJ0eHJlZgo0OTMKJSVFT0YK";

    private const string UserRc4128 =
        "JVBERi0xLjcKJcK1wrYKJSBXcml0dGVuIGJ5IE11UERGIDEuMjguMgoKMSAwIG9iago8PC9UeXBlL0NhdGFsb2cvUGFnZXMgMiAwIFI+PgplbmRvYmoKCjIgMCBvYmoKPDwvVHlwZS9QYWdlcy9LaW" +
        "RzWzMgMCBSXS9Db3VudCAxPj4KZW5kb2JqCgozIDAgb2JqCjw8L1R5cGUvUGFnZS9QYXJlbnQgMiAwIFIvTWVkaWFCb3hbMCAwIDIwMCAyMDBdL0NvbnRlbnRzIDQgMCBSL1Jlc291cmNlczw8L1hP" +
        "YmplY3Q8PC9YIDUgMCBSPj4+Pj4+CmVuZG9iagoKNCAwIG9iago8PC9MZW5ndGggMjI+PgpzdHJlYW0KXRl7Tdpyzto1ryANUIgqvIK6YOqcwwplbmRzdHJlYW0KZW5kb2JqCgo1IDAgb2JqCjw8L1" +
        "R5cGUvWE9iamVjdC9TdWJ0eXBlL0Zvcm0vQkJveFswIDAgMjAwIDIwMF0vTGVuZ3RoIDIzPj4Kc3RyZWFtCr0t2srrNgCsDgOxca0joTJTJ2TRBiYfCmVuZHN0cmVhbQplbmRvYmoKCnhyZWYKMCA2" +
        "CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDA0MiAwMDAwMCBuIAowMDAwMDAwMDg4IDAwMDAwIG4gCjAwMDAwMDAxNDAgMDAwMDAgbiAKMDAwMDAwMDI1NSAwMDAwMCBuIAowMDAwMDAwMzI2ID" +
        "AwMDAwIG4gCgp0cmFpbGVyCjw8L1NpemUgNi9Sb290IDEgMCBSL0lEWzwxNkMyOEIzMUMyODM0MUMyODJDMzkyNkUyM0MyQUIxRD48RDU4NEE0NTQyRjhFNjMxNzQ4NjBFNjcyMDdCRDNCMkQ+XS9F" +
        "bmNyeXB0PDwvRmlsdGVyL1N0YW5kYXJkL1IgMy9WIDIvTGVuZ3RoIDEyOC9QIC00L0VuY3J5cHRNZXRhZGF0YSB0cnVlL088MERCNTg1NUZDNTMyNjU2OUU3NjU5MDZDQUY2NEU0NDI5QTRDMjBENk" +
        "U5OTZGREVGOTYzRTlCNTA4MEY5RTA4Mz4vVTw5NTcwMUE3ODQyNzlDMzA3MERDQjJFMzVCNkEwM0EzODI4QkY0RTVFNEU3NThBNDE2NDAwNEU1NkZGRkEwMTA4Pj4+Pj4Kc3RhcnR4cmVmCjQ0Mgol" +
        "JUVPRgo=";
}
