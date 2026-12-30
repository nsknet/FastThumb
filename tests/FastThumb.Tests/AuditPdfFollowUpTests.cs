using System.Security.Cryptography;
using System.Text;
using FastThumb.Scene;
using FastThumb.Tests.Fixtures;

namespace FastThumb.Tests;

/// <summary>
/// The PDF check against files that it once read differently from PDFium, or found cheaper than they are. What PDFium
/// makes of each was tried on the bundled build.
/// </summary>
public partial class AuditSecurityRegressionTests
{
    private static void Allowed(byte[] pdf) => Assert.Null(TestUtil.Within(Limit, () => PdfPreflight.Check(pdf, 1)));

    private static void TooCostly(byte[] pdf) => TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(pdf, 1));

    /// <summary>Not measured as something harmless: refused, for whichever reason.</summary>
    private static void NotAllowed(byte[] pdf) =>
        Assert.True(TestUtil.Within(Limit, () => PdfPreflight.Check(pdf, 1)) is ResourceLimitExceededException or InvalidDocumentException);

    /// <summary>A page of one stream with these resources; /R 5 0 R, /R 6 0 R and so on refer to <paramref name="more"/>.</summary>
    private static byte[] Drawing(string content, string resources, params byte[][] more) => SimplePdf(
    [
        Bytes("<< /Type /Catalog /Pages 2 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
        Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << {resources} >> >>"),
        PdfStreamObj("", content), .. more,
    ]);

    /// <summary>A page whose dictionary holds this besides its type and size; object 4 is heavy content, object 5 light content.</summary>
    private static byte[] PageEntries(string entries) => SimplePdf(
    [
        Bytes("<< /Type /Catalog /Pages 2 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
        Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] {entries} >>"), PdfStreamObj("", Heavy), PdfStreamObj("", Light),
    ]);

    private static byte[] Replaced(byte[] pdf, string old, string with)
    {
        var text = Encoding.Latin1.GetString(pdf);
        Assert.Equal(old.Length, with.Length);   // offsets stay
        Assert.Contains(old, text);
        return Bytes(text.Replace(old, with));
    }

    // ---- syntax ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("4 . obj")]
    [InlineData("4 + obj")]
    [InlineData("4 - obj")]
    public void PdfPreflight_reads_an_object_header_with_a_lone_sign_or_dot(string header) =>
        NotAllowed(Replaced(PageEntries("/Contents 4 0 R"), "4 0 obj", header));

    [Theory]
    [InlineData("4. 0 R")]
    [InlineData("4 0. R")]
    [InlineData("4 . R")]
    [InlineData("4.9 0 R")]
    [InlineData("4 -0 R")]
    [InlineData("+4 0 R")]
    [InlineData("4-1 0 R")]
    public void PdfPreflight_reads_a_reference_with_signs_and_dots(string reference)
    {
        NotAllowed(PageEntries("/Contents " + reference));
        Allowed(PageEntries("/Contents " + reference.Replace('4', '5')));
    }

    [Theory]
    // junk in the place of a value leaves the earlier one
    [InlineData("/Contents 4 0 R /Contents ]")]
    [InlineData("/Contents 4 0 R /Contents )")]
    [InlineData("/Contents 4 0 R /Contents foo")]
    [InlineData("/Contents 4 0 R /Contents ] 5 0 R")]
    [InlineData("/Contents 4 0 R /Contents } 5 0 R")]
    [InlineData("/Contents 4 0 R /Contents > 5 0 R")]
    // and ends an array
    [InlineData("/Contents [4 0 R )]")]
    [InlineData("/Q [1 ) /Contents 5 0 R] /Contents 4 0 R")]
    // between entries it means nothing
    [InlineData("] /Contents 4 0 R")]
    [InlineData("> /Contents 4 0 R")]
    [InlineData(") /Contents 4 0 R")]
    public void PdfPreflight_passes_over_stray_brackets_as_PDFium_does(string entries) => NotAllowed(PageEntries(entries));

    [Fact]
    public void PdfPreflight_reads_a_table_header_with_a_sign()
    {
        // the table says where the heavy content is, a scan for objects would find the light one behind it
        var pdf = Encoding.Latin1.GetString(PageEntries("/Contents 4 0 R"));
        var table = pdf.LastIndexOf("xref\n0 6", StringComparison.Ordinal);
        Assert.True(table > 0);
        var decoy = "4 0 obj\n" + Encoding.Latin1.GetString(PdfStreamObj("", Light)) + "\nendobj\n";
        foreach (var header in new[] { "xref\n+0 6", "xref\n0 +6", "xref\n0. 6" })
            NotAllowed(Bytes(pdf.Substring(0, table) + header + pdf.Substring(table + 8) + "\n" + decoy));
    }

    // ---- cross-reference -------------------------------------------------------------------------

    /// <summary>The content of object 4, then a second object 4 that only a scan of the file finds, then the cross-reference stream.</summary>
    private static byte[] StreamTable(string listed, string decoy, string entries, Func<long[], byte[]> rows)
    {
        using var output = new MemoryStream();
        void Write(byte[] data) => output.Write(data, 0, data.Length);
        Write(Bytes("%PDF-1.7\n"));
        var offsets = new long[5];
        byte[][] bodies =
        [
            Bytes("<< /Type /Catalog /Pages 2 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>"), PdfStreamObj("", listed), PdfStreamObj("", decoy),
        ];
        for (var i = 0; i < bodies.Length; i++)
        {
            var number = Math.Min(i + 1, 4);
            if (i < 4) offsets[number] = output.Length;
            Write(Bytes($"{number} 0 obj\n"));
            Write(bodies[i]);
            Write(Bytes("\nendobj\n"));
        }
        var at = output.Length;
        Write(Bytes("9 0 obj\n"));
        Write(PdfStreamObj($"/Type /XRef /Size 5 /Root 1 0 R {entries}", Encoding.Latin1.GetString(rows(offsets))));
        Write(Bytes($"\nendobj\nstartxref\n{at}\n%%EOF"));
        return output.ToArray();
    }

    /// <summary>Entries with a type of one byte, an offset of <paramref name="width"/> bytes and what follows it.</summary>
    private static byte[] Rows(long[] offsets, int width, int rest = 1) => offsets.SelectMany((offset, number) =>
        new[] { (byte)(number == 0 ? 0 : 1) }
            .Concat(Enumerable.Range(0, width).Select(i => (byte)(width - 1 - i >= 8 ? 0 : offset >> 8 * (width - 1 - i))))
            .Concat(new byte[rest])).ToArray();

    [Theory]
    [InlineData("0 5 20 90")]
    [InlineData("20 90 0 5")]
    public void PdfPreflight_passes_over_a_range_longer_than_the_table(string index)
    {
        NotAllowed(StreamTable(Heavy, Light, $"/W [1 4 1] /Index [{index}]", offsets => Rows(offsets, 4)));
        Allowed(StreamTable(Light, Heavy, $"/W [1 4 1] /Index [{index}]", offsets => Rows(offsets, 4)));
    }

    [Fact]
    public void PdfPreflight_reads_cross_reference_fields_as_wide_as_PDFium_does()
    {
        Allowed(StreamTable(Light, Heavy, "/W [1 8 1] /Index [0 5]", offsets => Rows(offsets, 8)));
        NotAllowed(StreamTable(Heavy, Light, "/W [1 12 1] /Index [0 5]", offsets => Rows(offsets, 12)));
        // a fourth width makes the rows longer
        NotAllowed(StreamTable(Heavy, Light, "/W [1 4 1 1] /Index [0 5]", offsets => Rows(offsets, 4, rest: 2)));
        // PDFium keeps the low 32 bits of a field
        NotAllowed(StreamTable(Heavy, Light, "/W [1 8 1] /Index [0 5]", offsets => Rows(offsets.Select(o => o + (1L << 32)).ToArray(), 8)));
    }

    [Theory]
    [InlineData("0000000012 00001 n ")]
    [InlineData("0009999999 00001 n ")]
    public void PdfPreflight_hides_an_object_behind_an_entry_that_leads_nowhere(string entry)
    {
        // the newer table has the last word on object 4, also when nothing is there: PDFium draws nothing
        var pdf = Encoding.Latin1.GetString(PageEntries("/Contents 4 0 R"));
        var previous = pdf.LastIndexOf("xref\n0 6", StringComparison.Ordinal);
        Allowed(Bytes(pdf + $"\nxref\n4 1\n{entry}\ntrailer\n<< /Size 6 /Root 1 0 R /Prev {previous} >>\nstartxref\n{pdf.Length + 1}\n%%EOF"));
    }

    [Fact]
    public void PdfPreflight_counts_the_tables_of_object_streams()
    {
        // each stream lists a million objects, and what it lists is kept
        var header = new StringBuilder();
        for (var i = 0; i < 1_000_000; i++) header.Append(100 + i).Append(" 0 ");
        var stream = PdfStreamObj($"/Type /ObjStm /N 1000000 /First {header.Length} /Filter /FlateDecode",
            Encoding.Latin1.GetString(CraftedImages.Zlib(Bytes(header + "null "))));
        byte[] Pdf(int streams)
        {
            using var output = new MemoryStream();
            void Write(byte[] data) => output.Write(data, 0, data.Length);
            Write(Bytes("%PDF-1.7\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"));
            Write(Bytes("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>\nendobj\n"));
            for (var i = 0; i < streams; i++)
            {
                Write(Bytes($"{10 + i} 0 obj\n"));
                Write(stream);
                Write(Bytes("\nendobj\n"));
            }
            Write(Bytes("trailer\n<< /Root 1 0 R /Size 100 >>\n%%EOF"));
            return output.ToArray();
        }
        Allowed(Pdf(1));
        TooCostly(Pdf(10));
    }

    [Fact]
    public void PdfPreflight_counts_the_comments_behind_the_objects_it_looks_for()
    {
        // each object is followed by a comment that runs to the end of the file, and is read up to there
        var objects = string.Concat(Enumerable.Range(10, 20_000).Select(i => $"{i} 0 obj<<>>%"));
        TooCostly(Bytes("%PDF-1.7\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"
            + "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>\nendobj\n" + objects + new string(' ', 4_000_000)
            + "\ntrailer\n<< /Root 1 0 R /Size 100 >>\n%%EOF"));
    }

    [Fact]
    public void PdfPreflight_does_not_take_kids_that_are_no_array_for_pages()
    {
        // without a /Count, PDFium counts the kids: none here, so it looks for the objects itself and finds the second tree
        var text = Encoding.Latin1.GetString(PageEntries("/Contents 4 0 R"));
        var broken = text.Replace("/Kids [3 0 R] /Count 1", "/Kids 3333333         ");
        Assert.Equal(text.Length, broken.Length);
        NotAllowed(Bytes(broken + "\n2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"));
    }

    // ---- encryption ------------------------------------------------------------------------------

    [Theory]
    [InlineData("/StmF 5")]
    [InlineData("/StmF [/Identity]")]
    [InlineData("/StmF true")]
    public void PdfPreflight_takes_only_a_name_for_the_stream_filter(string entry)
    {
        var encryption = Encryption("");
        Assert.Contains("/StmF /Identity", encryption);
        TestUtil.Throws<InvalidDocumentException>(Limit, () => PdfPreflight.Check(PageWith(Light, trailer: encryption.Replace("/StmF /Identity", entry)), 1));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("/Length 256", true)]
    [InlineData("/Length 128", false)]
    public void PdfPreflight_does_not_guess_the_key_length_of_AES_256(string length, bool allowed)
    {
        // revision 5 with the empty password, all salts and the file key zero
        using var sha = SHA256.Create();
        using var aes = Aes.Create();
        aes.Key = sha.ComputeHash(new byte[8]);
        (aes.IV, aes.Padding) = (new byte[16], PaddingMode.None);
        using var encryptor = aes.CreateEncryptor();
        static string Hex(byte[] data) => string.Concat(data.Select(b => b.ToString("x2")));
        var user = Hex([.. aes.Key, .. new byte[16]]);
        var key = Hex(encryptor.TransformFinalBlock(new byte[32], 0, 32));
        var pdf = PageWith(Light, trailer: $"/Encrypt << /Filter /Standard /V 5 /R 5 {length} /P 0 /O <{user}> /U <{user}> /OE <{key}> /UE <{key}> "
            + $"/Perms <{new string('0', 32)}> /CF << /StdCF << /CFM /AESV3 /Length 32 >> >> /StmF /Identity /StrF /Identity >>");
        if (allowed) Allowed(pdf);
        else TestUtil.Throws<InvalidDocumentException>(Limit, () => PdfPreflight.Check(pdf, 1));
    }

    // ---- what drawing takes ----------------------------------------------------------------------

    [Fact]
    public void PdfPreflight_measures_a_page_where_its_boxes_overlap()
    {
        // 10 x 10 of page: each of these small fills covers all of it
        var content = Many("190 190 10 10 re f ", 2_500);
        byte[] Page(string crop) => SimplePdf(
        [
            Bytes("<< /Type /Catalog /Pages 2 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] {crop} /Contents 4 0 R >>"), PdfStreamObj("", content),
        ]);
        TooCostly(Page("/CropBox [190 190 400 400]"));
        Allowed(Page("/CropBox [0 0 200 200]"));
        Allowed(Page("/CropBox [500 500 600 600]"));   // nothing in common: a page of no size
    }

    [Fact]
    public void PdfPreflight_counts_what_filters_write_on_the_way()
    {
        // 40 MB of white space between two filters, for nothing at the end
        var inner = CraftedImages.Zlib(Bytes(new string(' ', 40_000_000) + ">"));
        var form = PdfStreamObj("/Type /XObject /Subtype /Form /BBox [0 0 1 1] /Filter [/FlateDecode /ASCIIHexDecode]", Encoding.Latin1.GetString(inner));
        TooCostly(PageWith(Many("/X Do ", 50), more: form));
        Allowed(PageWith("/X Do ", more: form));
    }

    [Fact]
    public void PdfPreflight_counts_the_patterns_of_a_form_each_time_it_is_drawn()
    {
        var pattern = PdfStreamObj("/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 1 1] /XStep 1 /YStep 1 /Resources << >>", "0 0 1 1 re f");
        var form = PdfStreamObj("/Type /XObject /Subtype /Form /BBox [0 0 200 200] /Resources << /Pattern << /P 6 0 R >> >>", "/Pattern cs /P scn 0 0 200 200 re f");
        Allowed(Drawing(Many("/X Do ", 5), "/XObject << /X 5 0 R >>", form, pattern));
        TooCostly(Drawing(Many("/X Do ", 1_300), "/XObject << /X 5 0 R >>", form, pattern));
    }

    [Theory]
    [InlineData("/LW 400")]
    [InlineData("/D [[0.01] 0]")]
    public void PdfPreflight_takes_line_width_and_dashes_from_a_graphics_state(string entry)
    {
        var lines = Many("0 0 m 200 0 l S ", 3_000);
        TooCostly(Drawing("/G gs " + lines, $"/ExtGState << /G << {entry} >> >>"));
        Allowed(Drawing(lines, $"/ExtGState << /G << {entry} >> >>"));
    }

    /// <summary>A calculator function of one input that takes this many bytes.</summary>
    private static byte[] Calculator(int length, int inputs = 1) => PdfStreamObj(
        $"/FunctionType 4 /Domain [{Many("0 1 ", inputs)}] /Range [0 1]", "{" + Many("dup pop ", length / 8) + Many("pop ", inputs - 1) + "}");

    private static byte[] Picture(string dictionary, int width, int height) =>
        PdfStreamObj($"/Subtype /Image /Width {width} /Height {height} /BitsPerComponent 8 {dictionary}", "");

    [Fact]
    public void PdfPreflight_counts_functions_wherever_they_run()
    {
        var shading = Bytes("<< /ShadingType 1 /ColorSpace /DeviceGray /Function 6 0 R >>");
        TooCostly(Drawing("/S sh", "/Shading << /S 5 0 R >>", shading, Calculator(4_000, 2)));
        Allowed(Drawing("/S sh", "/Shading << /S 5 0 R >>", shading, Calculator(80, 2)));
        // one for each component
        var several = Bytes("<< /ShadingType 1 /ColorSpace /DeviceRGB /Function [6 0 R 6 0 R 6 0 R] >>");
        TooCostly(Drawing("/S sh", "/Shading << /S 5 0 R >>", several, Calculator(800, 2)));

        // an image of 9 million pixels: a colour of several components goes through the function for each
        const string tint = "/ColorSpace [/DeviceN [/A /B] /DeviceGray 6 0 R]";
        TooCostly(Drawing("/I Do", "/XObject << /I 5 0 R >>", Picture(tint, 3_000, 3_000), Calculator(800, 2)));
        Allowed(Drawing("/I Do", "/XObject << /I 5 0 R >>", Picture(tint, 300, 300), Calculator(800, 2)));
        // of one it is looked up
        Allowed(Drawing("/I Do", "/XObject << /I 5 0 R >>", Picture("/ColorSpace [/Separation /A /DeviceGray 6 0 R]", 3_000, 3_000), Calculator(800)));
        // the colour space that takes the place of a device one, or of a profile that is no good
        var replaced = Drawing("/I Do", "/XObject << /I 5 0 R >> /ColorSpace << /DefaultCMYK [/DeviceN [/A /B /C /D] /DeviceGray 6 0 R] >>",
            Picture("/ColorSpace /DeviceCMYK", 3_000, 3_000), Calculator(800, 4));
        TooCostly(replaced);
        TooCostly(Drawing("/I Do", "/XObject << /I 5 0 R >>", Picture("/ColorSpace [/ICCBased 7 0 R]", 3_000, 3_000), Calculator(800, 4),
            PdfStreamObj("/N 4 /Alternate [/DeviceN [/A /B /C /D] /DeviceGray 6 0 R]", "")));
    }

    [Fact]
    public void PdfPreflight_lets_a_page_set_many_colours_through_a_function()
    {
        // 0.2 ms each with a function forty times as long
        Allowed(Drawing("/C cs " + Many("0.5 scn 0 0 1 1 re f ", 5_000), "/ColorSpace << /C [/Separation /A /DeviceGray 5 0 R] >>", Calculator(4_000)));
    }

    [Fact]
    public void PdfPreflight_measures_a_mesh_by_the_size_of_its_parts()
    {
        // free triangles with 16-bit coordinates over the page
        static byte[] Triangles(int count, int side)
        {
            var data = new StringBuilder();
            void Number(int value) => data.Append((char)(value >> 8)).Append((char)(value & 255));
            for (var i = 0; i < count * 3; i++)
            {
                data.Append('\0');
                Number(i % 3 == 1 ? side : 0);
                Number(i % 3 == 2 ? side : 0);
                data.Append('\x7F');
            }
            return PdfStreamObj("/ShadingType 4 /ColorSpace /DeviceGray /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 200 0 200 0 1]", data.ToString());
        }
        const string resources = "/Shading << /S 5 0 R >>";
        TooCostly(Drawing("/S sh", resources, Triangles(2_000, 65_535)));   // 11 s in PDFium
        Allowed(Drawing("/S sh", resources, Triangles(30_000, 655)));       // 0.04 s, and once refused for its 720 KB
        TooCostly(Drawing("200 0 0 200 0 0 cm /S sh", resources, Triangles(30_000, 655)));

        // two rows of a lattice, over and over
        var lattice = PdfStreamObj("/ShadingType 5 /VerticesPerRow 2 /ColorSpace /DeviceGray /BitsPerCoordinate 8 /BitsPerComponent 8 /Decode [0 200 0 200 0 1]",
            Many("\0\0\x01\xFF\0\x02\0\xFF\x03\xFF\xFF\x04", 1_000));
        TooCostly(Drawing("/S sh", resources, lattice));
    }

    [Fact]
    public void PdfPreflight_counts_the_pixels_of_masks_and_inline_images()
    {
        const string resources = "/XObject << /I 5 0 R >>";
        var masked = Picture("/ColorSpace /DeviceGray /Mask 6 0 R", 1, 1);
        TooCostly(Drawing(Many("/I Do ", 100), resources, masked, Picture("/ImageMask true", 8_000, 8_000)));
        Allowed(Drawing(Many("/I Do ", 100), resources, masked, Picture("/ImageMask true", 80, 80)));

        static string Inline(int side) => Many($"q 0.1 0 0 0.1 0 0 cm BI /W {side} /H {side} /BPC 8 /CS /G /F /Fl ID x EI Q ", 100);
        TooCostly(Drawing(Inline(8_000), ""));
        Allowed(Drawing(Inline(80), ""));
    }

    // ---- after an inline image -------------------------------------------------------------------

    private const string InlineImage = "BI /W 1 /H 1 /BPC 8 /CS /G ID x EI ";

    [Theory]
    // the image can end behind the operator that takes the costly state back
    [InlineData("/P gs BI /W 9 /H 1 /BPC 8 /CS /G ID x EI /N gs 0 0 0 0 0 EI ")]
    [InlineData("400 w BI /W 9 /H 1 /BPC 8 /CS /G ID x EI 0 w 0 0 0 0 0 EI ")]
    [InlineData("q /P gs q /N gs BI /W 9 /H 1 /BPC 8 /CS /G ID x EI Q 0 0 0 0 0 EI ")]
    public void PdfPreflight_keeps_the_costliest_state_while_an_image_may_go_on(string start) =>
        TooCostly(Drawing(start + Many("0 0 m 200 0 l S ", 3_000), "/ExtGState << /P << /LW 400 >> /N << /LW 0 >> >>"));

    [Fact]
    public void PdfPreflight_keeps_a_pattern_saved_before_an_inline_image()
    {
        const string resources = "/Pattern << /P << /PatternType 2 /Shading << /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 1 1] /Function << /FunctionType 2 /Domain [0 1] /N 1 >> >> >> >>";
        var dots = Many("0 0 1 1 re f ", 2_500);
        TooCostly(Drawing("/Pattern cs /P scn q 0 g " + InlineImage + "Q " + dots, resources));
        // behind the last image, what a page sets holds
        Allowed(Drawing("/Pattern cs /P scn 0 0 9 9 re f " + InlineImage + "0 g " + dots, resources));
        Allowed(Drawing(InlineImage + "q /Pattern cs /P scn 0 0 9 9 re f Q 0 g q /Pattern cs /P scn 0 0 9 9 re f Q " + dots, resources));
    }

    // ---- memory ----------------------------------------------------------------------------------

    [Fact]
    public void A_page_of_nested_transparent_forms_is_drawn_with_fewer_pixels()
    {
        static byte[] Nested(int depth, string extra) => SimplePdf(
        [
            Bytes("<< /Type /Catalog /Pages 2 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >> >>"),
            PdfStreamObj("", "/X Do"),
            .. Enumerable.Range(0, depth).Select(i => PdfStreamObj(
                $"/Type /XObject /Subtype /Form /BBox [0 0 200 200] {extra} /Resources << /XObject << /X {6 + i} 0 R >> /ExtGState << /G << /ca 0.5 >> >> >>",
                i < depth - 1 ? "/X Do" : "0 0 9 9 re f")),
        ]);
        Assert.Equal(12, PdfPreflight.Check(Nested(12, "/Group << /S /Transparency >>"), 1));
        Assert.Equal(0, PdfPreflight.Check(Nested(12, ""), 1));
        Assert.Equal(long.MaxValue, PdfPreflight.PixelsFor(1, long.MaxValue));
        Assert.InRange(PdfPreflight.PixelsFor(12, long.MaxValue), 1_000_000, 12_000_000);

        // the size asked for is still what comes out
        var options = ThumbnailOptions.Default with { Sizes = [100], IncludeFullSize = false };
        var result = Generates(Nested(12, "/Group << /S /Transparency >>"), "nested.pdf", new ThumbnailGenerator(options));
        Assert.NotEmpty(result.Images);
    }

    [Fact]
    public void PdfPreflight_takes_padding_off_as_PDFium_does()
    {
        var encryption = Encryption("/CF << /StdCF << /CFM /AESV2 /Length 16 >> >>", out var key).Replace("/StmF /Identity", "/StmF /StdCF");
        byte[] Encrypted(byte number, string plain)
        {
            Assert.Equal(0, plain.Length % 16);
            using var md5 = MD5.Create();
            using var aes = Aes.Create();
            aes.Key = md5.ComputeHash([.. key, number, 0, 0, 0, 0, .. Bytes("sAlT")]);
            (aes.IV, aes.Padding) = (new byte[16], PaddingMode.None);
            using var encryptor = aes.CreateEncryptor();
            return PdfStreamObj("", Encoding.Latin1.GetString([.. new byte[16], .. encryptor.TransformFinalBlock(Bytes(plain), 0, plain.Length)]));
        }
        // the last block is no valid padding, but PDFium drops it by its last byte alone: the comment in it does not hide
        // the stream that follows
        byte[] Pdf(string drawn) => SimplePdf(
        [
            Bytes("<< /Type /Catalog /Pages 2 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents [4 0 R 5 0 R] >>"),
            Encrypted(4, "0 0 1 1 re f    %a hidden stream"), Encrypted(5, drawn.PadRight((drawn.Length + 15) / 16 * 16) + new string('\x10', 16)),
        ], encryption);
        TooCostly(Pdf(Heavy));
        Allowed(Pdf(Light));
    }
}
