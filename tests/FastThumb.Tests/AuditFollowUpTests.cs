using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FastThumb.Cells;
using FastThumb.Images;
using FastThumb.Scene;
using FastThumb.Tests.Fixtures;

namespace FastThumb.Tests;

/// <summary>
/// Follow-up to the audit: ordinary files that the limits must let through, and ways around the limits that must stay closed.
/// </summary>
public partial class AuditSecurityRegressionTests
{
    /// <summary>All pages, with the preview PDF: what an application gets by default.</summary>
    private static readonly ThumbnailGenerator Whole = new(ThumbnailOptions.Default with { Sizes = [100], IncludeFullSize = false });
    private static readonly TimeSpan LongLimit = TimeSpan.FromSeconds(50);

    private static ThumbnailResult Generates(byte[] data, string name, ThumbnailGenerator? generator = null)
    {
        ThumbnailResult? result = null;
        Assert.Null(TestUtil.Within(LongLimit, () => result = (generator ?? Whole).Generate(data, name)));
        return result!;
    }

    /// <summary>Not string.Concat: that builds the text in arrays of a pool, which holds on to hundreds of megabytes.</summary>
    private static string Many(string text, int count) => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();

    // ---- ordinary files --------------------------------------------------------------------------

    [Fact]
    public void A_text_of_a_thousand_pages_is_laid_out_whole()
    {
        var line = string.Join(" ", Enumerable.Repeat("the quick brown fox jumps over the lazy dog", 7)) + "\n";
        Assert.InRange(Generates(Bytes(Many(line, 11_000)), "long.txt").PageCount, 900, 2_999);
    }

    [Fact]
    public void Layout_stops_at_a_page_when_the_drawing_operations_run_out()
    {
        Assert.Null(TestUtil.Within(Limit, () =>
        {
            using (Guard.EnterBudget())
            {
                Assert.False(Guard.OpsNearlySpent);
                Guard.ConsumeOps((int)(Guard.MaxTotalOps - 2 * Guard.MaxPageOps));
                Assert.False(Guard.OpsNearlySpent);
                Guard.ConsumeOps();
                Assert.True(Guard.OpsNearlySpent);
            }
        }));
    }

    [Fact]
    public void A_worksheet_of_sixty_thousand_rows_is_cut_and_not_refused()
    {
        const string s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var sheet = new StringBuilder($"<worksheet xmlns=\"{s}\"><sheetData>");
        for (var row = 1; row <= 60_000; row++)
        {
            sheet.Append($"<row r=\"{row}\">");
            for (var column = 0; column < 8; column++) sheet.Append($"<c r=\"{(char)('A' + column)}{row}\"><v>{row + column}</v></c>");
            sheet.Append("</row>");
        }
        sheet.Append("</sheetData></worksheet>");
        var xlsx = Zip.Build(
            ("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/></Types>"""),
            ("_rels/.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{r}/officeDocument" Target="xl/workbook.xml"/></Relationships>"""),
            ("xl/_rels/workbook.xml.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{r}/worksheet" Target="worksheets/sheet1.xml"/></Relationships>"""),
            ("xl/workbook.xml", $"""<workbook xmlns="{s}" xmlns:r="{r}"><sheets><sheet name="A" sheetId="1" r:id="rId1"/></sheets></workbook>"""),
            ("xl/worksheets/sheet1.xml", sheet.ToString()));
        Assert.Equal(200, Generates(xlsx, "rows.xlsx").PageCount);
    }

    [Fact]
    public void Cells_and_their_text_are_left_out_once_the_budget_of_the_workbook_is_used_up()
    {
        Assert.Null(TestUtil.Within(Limit, () =>
        {
            using (Guard.EnterBudget())
            {
                var sheet = new SheetSnapshot();
                Assert.True(Guard.TryConsumeCells(Guard.MaxTotalCells - 1));
                var last = sheet.Cell(0, 0);
                Assert.Same(last, sheet.Cell(0, 0));
                sheet.Cell(0, 1).Text = "left out";
                sheet.Cell(1, 0).Text = "left out";
                Assert.Same(last, Assert.Single(Assert.Single(sheet.Rows).Value).Value);

                Assert.True(Guard.TryConsumeTextChars(Guard.MaxTotalTextChars - 3));
                Assert.Equal("abc", SheetSnapshot.ClipText("abc"));
                Assert.Equal("", SheetSnapshot.ClipText("d"));
            }
        }));
    }

    [Fact]
    public void A_picture_too_large_for_the_presentation_is_left_out_and_the_slides_are_drawn()
    {
        const string a = "http://schemas.openxmlformats.org/drawingml/2006/main", r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        using var buffer = new MemoryStream();
        buffer.Write(OfficeFiles.Pptx(), 0, OfficeFiles.Pptx().Length);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            string Read(string name) { using var reader = new StreamReader(zip.GetEntry(name)!.Open()); return reader.ReadToEnd(); }
            void Replace(string name, string content)
            {
                zip.GetEntry(name)?.Delete();
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
            var slide = Read("ppt/slides/slide1.xml");
            Assert.Contains("</p:spTree>", slide);
            Replace("ppt/slides/slide1.xml", slide.Replace("</p:spTree>",
                $"<p:pic><p:blipFill><a:blip xmlns:a=\"{a}\" xmlns:r=\"{r}\" r:embed=\"huge\"/></p:blipFill><p:spPr><a:xfrm xmlns:a=\"{a}\"><a:off x=\"0\" y=\"0\"/><a:ext cx=\"900000\" cy=\"900000\"/></a:xfrm></p:spPr></p:pic></p:spTree>"));
            const string rels = "ppt/slides/_rels/slide1.xml.rels";
            var relationship = $"<Relationship Id=\"huge\" Type=\"{r}/image\" Target=\"../media/huge.png\"/></Relationships>";
            Replace(rels, zip.GetEntry(rels) != null
                ? Read(rels).Replace("</Relationships>", relationship)
                : "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" + relationship);
            using var picture = zip.CreateEntry("ppt/media/huge.png", CompressionLevel.Fastest).Open();
            var block = new byte[1 << 20];
            for (var i = 0; i < 129; i++) picture.Write(block, 0, block.Length);
        }
        Assert.Equal(2, Generates(buffer.ToArray(), "large.pptx").PageCount);
    }

    private const string DrawingNamespaces =
        "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" "
        + "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" "
        + "xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"";

    private static byte[] DocxWith(string body, string relationships, params (string Name, byte[] Content, CompressionLevel Level)[] parts)
    {
        const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        (string, byte[], CompressionLevel) Part(string name, string content) => (name, Encoding.UTF8.GetBytes(content), CompressionLevel.Optimal);
        return Zip.Build(
        [
            Part("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="jpg" ContentType="image/jpeg"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>"""),
            Part("_rels/.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{r}/officeDocument" Target="word/document.xml"/></Relationships>"""),
            Part("word/_rels/document.xml.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{relationships}</Relationships>"""),
            Part("word/document.xml", $"<w:document {DrawingNamespaces}><w:body>{body}</w:body></w:document>"),
            .. parts,
        ]);
    }

    [Fact]
    public void A_document_keeps_all_of_its_twenty_photos()
    {
        const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var photo = ImageFiles.BareJpeg(4000, 3000);   // 48 MB once decoded, which happens one picture at a time
        var body = string.Concat(Enumerable.Range(1, 20).Select(i =>
            $"<w:p><w:r><w:drawing><wp:inline><wp:extent cx=\"4000000\" cy=\"3000000\"/><a:graphic><a:graphicData><pic:pic><pic:blipFill><a:blip r:embed=\"p{i}\"/></pic:blipFill></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>"));
        var docx = DocxWith(body,
            string.Concat(Enumerable.Range(1, 20).Select(i => $"<Relationship Id=\"p{i}\" Type=\"{r}/image\" Target=\"media/{i}.jpg\"/>")),
            Enumerable.Range(1, 20).Select(i => ($"word/media/{i}.jpg", photo, CompressionLevel.NoCompression)).ToArray());
        var preview = Encoding.Latin1.GetString(Generates(docx, "photos.docx").PreviewPdf!);
        Assert.Equal(20, preview.Split(["/Subtype /Image"], StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void A_floating_shape_in_the_footer_shows_on_every_page()
    {
        const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string shape = "<w:p><w:r><w:drawing><wp:anchor behindDoc=\"1\"><wp:positionH relativeFrom=\"page\"><wp:posOffset>0</wp:posOffset></wp:positionH>"
            + "<wp:positionV relativeFrom=\"page\"><wp:posOffset>9000000</wp:posOffset></wp:positionV><wp:extent cx=\"7772400\" cy=\"500000\"/>"
            + "<a:graphic><a:graphicData><a:spPr><a:solidFill><a:srgbClr val=\"FF0000\"/></a:solidFill></a:spPr></a:graphicData></a:graphic></wp:anchor></w:drawing></w:r>"
            + "<w:r><w:t>Footer</w:t></w:r></w:p>";
        const string page = "<w:p><w:r><w:t>Body</w:t></w:r></w:p>";
        const string pageBreak = "<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>";
        var docx = DocxWith(
            page + pageBreak + page + pageBreak + page
                + "<w:sectPr><w:headerReference w:type=\"default\" r:id=\"h1\"/><w:footerReference w:type=\"default\" r:id=\"f1\"/><w:pgSz w:w=\"12240\" w:h=\"15840\"/><w:pgMar w:top=\"1440\" w:right=\"1440\" w:bottom=\"1440\" w:left=\"1440\" w:header=\"720\" w:footer=\"720\"/></w:sectPr>",
            $"<Relationship Id=\"f1\" Type=\"{r}/footer\" Target=\"footer1.xml\"/><Relationship Id=\"h1\" Type=\"{r}/header\" Target=\"header1.xml\"/>",
            ("word/header1.xml", Encoding.UTF8.GetBytes($"<w:hdr {DrawingNamespaces}><w:p><w:r><w:t>Header</w:t></w:r></w:p></w:hdr>"), CompressionLevel.Optimal),
            ("word/footer1.xml", Encoding.UTF8.GetBytes($"<w:ftr {DrawingNamespaces}>{shape}</w:ftr>"), CompressionLevel.Optimal));
        var result = Generates(docx, "footer.docx");
        Assert.Equal(3, result.PageCount);
        for (var i = 0; i < 3; i++)
        {
            using var bitmap = Pdfium.RenderPage(result.PreviewPdf!, i, 792, out _, out _, out _);
            var red = 0;
            for (var y = 0; y < bitmap.Height; y++)
            {
                var pixel = bitmap.GetPixel(bitmap.Width / 3, y);
                if (pixel is { Red: > 200, Green: < 60, Blue: < 60 }) red++;
            }
            Assert.InRange(red, 30, 48);   // 500,000 EMU are 39 points
        }
    }

    [Fact]
    public void An_illustrator_svg_with_namespace_entities_is_drawn()
    {
        const string svg = """
            <?xml version="1.0"?>
            <!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd" [
            <!ENTITY ns_extend "http://ns.adobe.com/Extensibility/1.0/">
            ]>
            <svg xmlns:x="&ns_extend;" xmlns="http://www.w3.org/2000/svg" width="40" height="30"><rect width="20" height="10" fill="red"/></svg>
            """;
        Assert.NotEmpty(Generates(Bytes(svg), "old.svg").Images);
    }

    [Fact]
    public void A_large_photo_whose_metadata_mentions_svg_is_not_taken_for_one()
    {
        var jpeg = ImageFiles.BareJpeg(64, 48);
        var note = Bytes("\xFF\xE1\0\x20http://ns.adobe.com/ <svg/>\0\0\0\0");
        var data = new byte[(33 << 20) + jpeg.Length];
        jpeg.AsSpan(0, 2).CopyTo(data);
        note.CopyTo(data, 2);
        jpeg.AsSpan(2).CopyTo(data.AsSpan(2 + note.Length));   // the rest are zeros after the end of the picture
        Assert.False(SvgLimits.IsSvg(data));
        Assert.NotEmpty(Generates(data, "photo.jpg").Images);
    }

    private static byte[] HatchPdf(string content) => SimplePdf(
    [
        Bytes("<< /Type /Catalog /Pages 2 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
        Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Pattern << /P 5 0 R >> >> >>"),
        PdfStreamObj("", "/Pattern cs /P scn " + content),
        PdfStreamObj("/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 8 8] /XStep 8 /YStep 8 /Resources << >>", "0.5 w 0 0 m 8 8 l S"),
    ]);

    [Fact]
    public void Hundreds_of_small_hatched_shapes_pass_and_hundreds_of_hatched_pages_do_not()
    {
        var shapes = string.Concat(Enumerable.Range(0, 240).Select(i => $"{20 + i % 15 * 38} {20 + i / 15 * 45} 30 20 re f\n"));
        Assert.Null(TestUtil.Within(Limit, () => PdfPreflight.Check(HatchPdf(shapes), 1)));
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(HatchPdf(Many("0 0 612 792 re f\n", 200)), 1));
    }

    [Fact]
    public void A_blank_after_the_stream_keyword_is_no_damage()
    {
        var pdf = Encoding.Latin1.GetString(PageWith("0 0 10 10 re f")).Replace("stream\n0 0", "stream \n0 0");
        Assert.Contains("stream \n", pdf);
        // the offsets behind the change are off by one, as after any edit by hand: found again, or read from the rebuilt table
        Assert.Null(TestUtil.Within(Limit, () => PdfPreflight.Check(Bytes(pdf), 1)));
    }

    // ---- SVG and XML: ways around the limits -----------------------------------------------------

    private static string Layers(int count, string attributes, string extra = "") =>
        $"<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" width=\"6000\" height=\"6000\">{extra}"
        + Many($"<rect class=\"a\" width=\"6000\" height=\"6000\" {attributes}/>", count) + "</svg>";

    public static IEnumerable<object[]> HiddenLayers()
    {
        yield return ["plain", Layers(300, "opacity=\".5\"")];
        yield return ["comment in a style attribute", Layers(300, "style=\"opacity/**/:.5\"")];
        yield return ["escape in a style attribute", Layers(300, "style=\"\\6fpacity:.5\"")];
        yield return ["comment in a style sheet", Layers(300, "", "<style>.a{fill:red;/*;*/opacity:.5}</style>")];
        yield return ["escape in a style sheet", Layers(300, "", "<style>.a{o\\70 acity:.5}</style>")];
        yield return ["brace in a string", Layers(300, "", "<style>.a{font-family:\"}\";opacity:.5}</style>")];
        yield return ["inside a media rule", Layers(300, "", "<style>@media all{.a{opacity:.5}}</style>")];
        yield return ["entity", "<!DOCTYPE svg [<!ENTITY o \"opacity:.5\">]>" + Layers(300, "style=\"&o;\"")];
        yield return ["after an empty style", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"6000\" height=\"6000\">"
            + Many("<style/><rect width=\"6000\" height=\"6000\" opacity=\".5\"/>", 300) + "</svg>"];
        yield return ["after a style with text", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"6000\" height=\"6000\">"
            + Many("<style>b{}</style><rect width=\"6000\" height=\"6000\" opacity=\".5\"/>", 300) + "</svg>"];
        // ten copies of ten copies of ten copies
        yield return ["nested use", Layers(0, "", "<defs><g id=\"l0\"><rect width=\"6000\" height=\"6000\" opacity=\".5\"/></g>"
            + string.Concat(Enumerable.Range(1, 4).Select(i => $"<g id=\"l{i}\">{Many($"<use xlink:href=\"#l{i - 1}\"/>", 10)}</g>")) + "</defs><use href=\"#l4\"/>")];
    }

    [Theory]
    [MemberData(nameof(HiddenLayers))]
    public void Svg_layers_are_counted_however_they_are_written(string way, string svg)
    {
        Assert.NotEmpty(way);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => SvgLimits.Check(Bytes(svg), 6000, 6000));
    }

    [Fact]
    public void Svg_with_ordinary_styles_and_references_passes()
    {
        const string svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"800\" height=\"600\"><style>/* theme */ .a{fill:url(#g);font-family:\"A;opacity:1\"} .b{opacity:.5}</style>"
            + "<defs><g id=\"i\"><path class=\"b\" d=\"M0 0h9v9z\"/></g><g id=\"loop\"><use href=\"#loop\"/></g></defs>";
        var file = svg + Many("<use href=\"#i\"/><rect class=\"a\" width=\"9\" height=\"9\"/>", 200) + "</svg>";
        Assert.Null(TestUtil.Within(Limit, () => SvgLimits.Check(Bytes(file), 800, 600)));
    }

    [Fact]
    public void Attributes_of_a_document_are_counted()
    {
        var element = "<w:p " + string.Join(" ", Enumerable.Range(0, 500).Select(i => $"a{i}=\"\"")) + "/>";
        var docx = OfficeFiles.DocxFromDocumentXml(OfficeFiles.DocumentXml(Many(element, 9_000)));
        TestUtil.Throws<ResourceLimitExceededException>(LongLimit, () => Whole.Generate(docx, "attributes.docx"));
    }

    private static string Names(int count, string format) => string.Concat(Enumerable.Range(0, count).Select(i => string.Format(format, i)));

    /// <summary>The sample workbook with another worksheet.</summary>
    private static byte[] WorkbookOf(string sheet)
    {
        using var file = new MemoryStream();
        file.Write(OfficeFiles.Xlsx(), 0, OfficeFiles.Xlsx().Length);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
            using var part = zip.CreateEntry("xl/worksheets/sheet1.xml").Open();
            var data = Encoding.UTF8.GetBytes($"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">{sheet}<sheetData><row r=\"1\"><c r=\"A1\"><v>1</v></c></row></sheetData></worksheet>");
            part.Write(data, 0, data.Length);
        }
        return file.ToArray();
    }

    [Theory]
    [InlineData("xlsx")]
    [InlineData("docx")]
    [InlineData("svg")]
    public void A_tag_of_very_many_attributes_is_refused_before_it_is_read_whole(string format)
    {
        byte[] File(int count)
        {
            var tag = "<x " + Names(count, "a{0}='' ") + "/>";
            return format switch
            {
                "xlsx" => WorkbookOf(tag),
                "docx" => OfficeFiles.DocxFromDocumentXml(OfficeFiles.DocumentXml(tag)),
                _ => Encoding.UTF8.GetBytes($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"9\" height=\"9\">{tag}</svg>"),
            };
        }
        Whole.Generate(File(5_000), "tag." + format);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Whole.Generate(File(210_000), "tag." + format));
    }

    [Fact]
    public void Different_names_of_a_worksheet_are_bounded()
    {
        Whole.Generate(WorkbookOf(Names(5_000, "<a{0}/>")), "names.xlsx");
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Whole.Generate(WorkbookOf(Names(510_000, "<a{0}/>")), "names.xlsx"));
    }

    [Fact]
    public void Tags_of_a_worksheet_that_nest_are_refused() =>
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Whole.Generate(WorkbookOf(Many("<a>", 300) + Many("</a>", 300)), "nested.xlsx"));

    // ---- PDF: ways around the pre-flight ---------------------------------------------------------

    private static readonly string Heavy = Many("0 0 200 200 re f ", 3_000);
    private const string Light = "0 0 200 200 re f ";

    private static byte[] PageWith(string content, string dictionary = "", string trailer = "", params byte[][] more) => SimplePdf(
    [
        Bytes("<< /Type /Catalog /Pages 2 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
        Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >> >>"),
        PdfStreamObj(dictionary, content), .. more,
    ], trailer);

    [Theory]
    [InlineData("/Foo (X) Do ")]
    [InlineData("/Foo <58> Do ")]
    public void PdfPreflight_takes_the_last_operand_as_the_name_drawn(string invocation)
    {
        var form = PdfStreamObj("/Type /XObject /Subtype /Form /BBox [0 0 200 200]", Many(Light, 200));
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(PageWith(Many(invocation, 20), more: form), 1));
    }

    public static IEnumerable<object[]> BadFilters()
    {
        var deflated = Encoding.Latin1.GetString(CraftedImages.Zlib(Bytes(Light)));
        yield return ["a NUL inside ASCII85", "/Filter /ASCII85Decode", "87cUR\0D]i,\"~>"];
        yield return ["an unknown filter before another", "/Filter [/Nothing /ASCIIHexDecode]", "30>"];
        yield return ["row sizes that overflow without a predictor", "/Filter /FlateDecode /DecodeParms << /Colors 99999 /BitsPerComponent 99999 /Columns 9 >>", deflated];
        yield return ["row sizes that overflow with predictor 1", "/Filter /FlateDecode /DecodeParms << /Predictor 1 /Colors 99999 /BitsPerComponent 99999 >>", deflated];
    }

    [Theory]
    [MemberData(nameof(BadFilters))]
    public void PdfPreflight_refuses_a_filter_pdfium_reads_otherwise(string what, string dictionary, string data)
    {
        Assert.NotEmpty(what);
        TestUtil.Throws<InvalidDocumentException>(Limit, () => PdfPreflight.Check(PageWith(data, dictionary), 1));
    }

    [Fact]
    public void PdfPreflight_refuses_run_lengths_at_the_limit_of_pdfium()
    {
        // runs of 128 bytes that make 20 MB exactly
        var runs = new string('\x81', 2 * (20 * 1024 * 1024 / 128));
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(PageWith(runs, "/Filter /RunLengthDecode"), 1));
        Assert.Null(TestUtil.Within(Limit, () => PdfPreflight.Check(PageWith(runs[..2_000], "/Filter /RunLengthDecode"), 1)));
    }

    /// <summary>An /Encrypt dictionary for the empty password, with the streams themselves left unencrypted (/StmF /Identity).</summary>
    private static string Encryption(string entries) => Encryption(entries, out _);

    private static string Encryption(string entries, out byte[] key)
    {
        var padding = new byte[]
        {
            0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
            0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
        };
        static byte[] Rc4(byte[] key, byte[] data)
        {
            var s = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            for (int i = 0, j = 0; i < 256; i++)
            {
                j = (j + s[i] + key[i % key.Length]) & 255;
                (s[i], s[j]) = (s[j], s[i]);
            }
            var output = new byte[data.Length];
            for (int n = 0, i = 0, j = 0; n < data.Length; n++)
            {
                i = (i + 1) & 255;
                j = (j + s[i]) & 255;
                (s[i], s[j]) = (s[j], s[i]);
                output[n] = (byte)(data[n] ^ s[(s[i] + s[j]) & 255]);
            }
            return output;
        }
        static string Hex(byte[] data) => string.Concat(data.Select(b => b.ToString("x2")));
        using var md5 = MD5.Create();
        var owner = new byte[32];
        key = md5.ComputeHash([.. padding, .. owner, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF]);
        for (var i = 0; i < 50; i++) key = md5.ComputeHash(key);
        var user = md5.ComputeHash(padding);
        var secret = key;
        for (var round = 0; round < 20; round++) user = Rc4(secret.Select(b => (byte)(b ^ round)).ToArray(), user);
        return $"/Encrypt << /Filter /Standard /V 4 /R 4 /Length 128 /P 0 /O <{Hex(owner)}> /U <{Hex([.. user, .. new byte[16]])}> /StmF /Identity /StrF /Identity /EncryptMetadata false {entries} >>";
    }

    [Fact]
    public void PdfPreflight_refuses_streams_behind_the_encryption_dictionary_and_metadata_used_as_content()
    {
        // the dictionary itself is fine
        Assert.Null(TestUtil.Within(Limit, () => PdfPreflight.Check(PageWith(Light, trailer: Encryption("")), 1)));
        // PDFium keeps the content as it loads it here, before it has a key
        TestUtil.Throws<InvalidDocumentException>(Limit, () => PdfPreflight.Check(PageWith(Light, trailer: Encryption("/Extra 4 0 R")), 1));
        TestUtil.Throws<InvalidDocumentException>(Limit, () => PdfPreflight.Check(PageWith(Light, trailer: Encryption("") + " /ID [4 0 R]"), 1));

        // never decrypted by PDFium, whatever its /Type
        var pdf = SimplePdf(
        [
            Bytes("<< /Type /Catalog /Pages 2 0 R /Metadata 4 0 R >>"), Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>"), PdfStreamObj("", Light),
        ], Encryption(""));
        TestUtil.Throws<InvalidDocumentException>(Limit, () => PdfPreflight.Check(pdf, 1));
    }

    /// <summary>
    /// A file with two versions of the page content. Each section says where object 4 is: 1 the first, 2 the second, 0 free,
    /// -1 nothing. A table is written with T, a cross-reference stream with S, a table with /XRefStm with H (table, stream).
    /// </summary>
    private static byte[] Sections(string first, string second, params (char Kind, int[] Entries, int[] Hidden)[] sections)
    {
        using var output = new MemoryStream();
        void Write(byte[] data) => output.Write(data, 0, data.Length);
        long Object(int number, byte[] body)
        {
            var at = output.Length;
            Write(Bytes($"{number} 0 obj\n"));
            Write(body);
            Write(Bytes("\nendobj\n"));
            return at;
        }
        Write(Bytes("%PDF-1.7\n"));
        var fixedObjects = new[]
        {
            Object(1, Bytes("<< /Type /Catalog /Pages 2 0 R >>")), Object(2, Bytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>")),
            Object(3, Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>")),
        };
        var places = new[] { 0, Object(4, PdfStreamObj("", first)), Object(4, PdfStreamObj("", second)) };
        long previous = 0;
        for (var i = 0; i < sections.Length; i++)
        {
            var (kind, entries, hidden) = sections[i];
            var oldest = i == 0;
            var link = oldest ? "" : $"/Prev {previous}";
            long Stream(int number, int[] own, string more)
            {
                var data = new StringBuilder();
                var index = new StringBuilder();
                void Entry(int n, long at)
                {
                    index.Append($"{n} 1 ");
                    data.Append((char)(at > 0 ? 1 : 0)).Append((char)(at >> 16 & 255)).Append((char)(at >> 8 & 255)).Append((char)(at & 255));
                }
                if (oldest && kind == 'S') for (var n = 0; n < 3; n++) Entry(n + 1, fixedObjects[n]);
                foreach (var e in own) Entry(4, places[e]);
                return Object(number, PdfStreamObj($"/Type /XRef /Size 40 /Root 1 0 R /W [1 3 0] /Index [{index}] {more}", data.ToString()));
            }
            if (kind == 'S')
            {
                previous = Stream(10 + i, entries, link);
                continue;
            }
            var extra = kind == 'H' ? $"/XRefStm {Stream(20 + i, hidden, "")}" : "";
            var table = output.Length;
            Write(Bytes("xref\n"));
            if (oldest) Write(Bytes("0 4\n0000000000 65535 f \n" + string.Concat(fixedObjects.Select(o => $"{o:D10} 00000 n \n"))));
            foreach (var e in entries) Write(Bytes($"4 1\n{places[e]:D10} 00000 {(e == 0 ? 'f' : 'n')} \n"));
            Write(Bytes($"trailer\n<< /Size 40 /Root 1 0 R {link} {extra} >>\n"));
            previous = table;
        }
        Write(Bytes($"startxref\n{previous}\n%%EOF"));
        return output.ToArray();
    }

    /// <summary>Which version of the content is drawn: the expected values are what the bundled PDFium does with the same file.</summary>
    public static IEnumerable<object[]> Versions()
    {
        int[] none = [];
        yield return ["the newest table", 2, new[] { ('T', [1], none), ('T', new[] { 2 }, none) }];
        yield return ["free in a newer table: the older stays", 1, new[] { ('T', [1], none), ('T', new[] { 0 }, none) }];
        yield return ["a newer stream over a table", 2, new[] { ('T', [1], none), ('S', new[] { 2 }, none) }];
        yield return ["a hybrid stream over an older table", 2, new[] { ('T', [1], none), ('H', none, new[] { 2 }) }];
        yield return ["the table over the stream of its section", 1, new[] { ('T', none, none), ('H', new[] { 1 }, new[] { 2 }) }];
        yield return ["twice in one stream: the last", 2, new[] { ('T', none, none), ('S', new[] { 1, 2 }, none) }];
        yield return ["twice in a hybrid stream: the last", 2, new[] { ('T', none, none), ('H', none, new[] { 1, 2 }) }];
        yield return ["the hybrid stream of the oldest section is not read", 1, new[] { ('H', new[] { 1 }, new[] { 2 }), ('T', none, none) }];
        yield return ["free in a newer stream: nothing", 0, new[] { ('T', [1], none), ('S', new[] { 0 }, none) }];
        yield return ["only in the hybrid stream of the oldest section: nothing", 0, new[] { ('H', none, new[] { 2 }) }];
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void PdfPreflight_measures_the_version_of_an_object_that_pdfium_draws(string what, int drawn, (char, int[], int[])[] sections)
    {
        Assert.NotEmpty(what);
        void Measured(string first, string second, bool heavy)
        {
            var error = TestUtil.Within(Limit, () => PdfPreflight.Check(Sections(first, second, sections), 1));
            if (heavy) Assert.IsType<ResourceLimitExceededException>(error);
            else Assert.Null(error);
        }
        Measured(Heavy, Light, drawn == 1);
        Measured(Light, Heavy, drawn == 2);

        // and PDFium agrees: the first version is red, the second blue
        using var bitmap = Pdfium.RenderPage(Sections("1 0 0 rg " + Light, "0 0 1 rg " + Light, sections), 0, 50, out _, out _, out _);
        var pixel = bitmap.GetPixel(25, 25);
        Assert.Equal(drawn switch { 1 => (255, 0, 0), 2 => (0, 0, 255), _ => (255, 255, 255) }, ((int)pixel.Red, (int)pixel.Green, (int)pixel.Blue));
    }
}
