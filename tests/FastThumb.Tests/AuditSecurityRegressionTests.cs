using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FastThumb.Scene;
using FastThumb.Tests.Fixtures;

namespace FastThumb.Tests;

/// <summary>
/// Regression tests for hostile inputs identified during the security audit across images, SVG, Office readers,
/// Markdown, RTF, XPS, and PDF pre-flight. Each case must fail cleanly or finish quickly well within limits.
/// </summary>
public partial class AuditSecurityRegressionTests
{
    private static readonly ThumbnailOptions FastOptions = ThumbnailOptions.Default with
    {
        Sizes = [100],
        MaxPages = 1,
        Outputs = ThumbnailOutputs.Images,
    };
    private static readonly ThumbnailGenerator Generator = new(FastOptions);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);

    private static byte[] Gzip(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static byte[] SimplePdf(IReadOnlyList<byte[]> objects, string trailer = "")
    {
        using var output = new MemoryStream();
        void Write(string s) => output.Write(Bytes(s));
        Write("%PDF-1.7\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(output.Length);
            Write($"{i + 1} 0 obj\n");
            output.Write(objects[i]);
            Write("\nendobj\n");
        }
        var xref = output.Length;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) Write($"{o:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R {trailer} >>\nstartxref\n{xref}\n%%EOF");
        return output.ToArray();
    }

    private static byte[] PdfStreamObj(string dict, string data)
    {
        var raw = Bytes(data);
        return Bytes($"<< {dict} /Length {raw.Length} >>\nstream\n").Concat(raw).Concat(Bytes("\nendstream")).ToArray();
    }

    // ---- Phase 0 & Words / Cells / XPS regressions -----------------------------------------------

    [Fact]
    public void Ods_self_parent_style_terminates()
    {
        const string content = """
            <?xml version="1.0" encoding="UTF-8"?>
            <office:document-content
                xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0"
                xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0"
                xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0">
              <office:automatic-styles>
                <style:style style:name="ce1" style:family="table-cell" style:parent-style-name="ce1"/>
              </office:automatic-styles>
              <office:body><office:spreadsheet>
                <table:table table:name="Sheet1">
                  <table:table-row><table:table-cell table:style-name="ce1"><text:p>ok</text:p></table:table-cell></table:table-row>
                </table:table>
              </office:spreadsheet></office:body>
            </office:document-content>
            """;
        var ods = Zip.Build(("mimetype", "application/vnd.oasis.opendocument.spreadsheet"), ("content.xml", content));
        var err = TestUtil.Within(Limit, () => Generator.Generate(ods, "cycle.ods"));
        Assert.Null(err);
    }

    [Fact]
    public void Docx_huge_numbering_level_and_lvltext_terminate()
    {
        var longText = new string('X', 50_000);
        var numbering = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <w:numbering xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:abstractNum w:abstractNumId="1">
                <w:lvl w:ilvl="0"><w:numFmt w:val="decimal"/><w:lvlText w:val="%1.{longText}"/></w:lvl>
              </w:abstractNum>
              <w:num w:numId="1"><w:abstractNumId w:val="1"/></w:num>
            </w:numbering>
            """;
        const string body = """
            <w:p>
              <w:pPr><w:numPr><w:ilvl w:val="2147483647"/><w:numId w:val="1"/></w:numPr></w:pPr>
              <w:r><w:t>Hello</w:t></w:r>
            </w:p>
            """;
        var docx = Zip.Build(
            ("word/document.xml", OfficeFiles.DocumentXml(body)),
            ("word/numbering.xml", numbering));
        var err = TestUtil.Within(Limit, () => Generator.Generate(docx, "num.docx"));
        Assert.Null(err);
    }

    [Fact]
    public void Docx_nested_vml_textboxes_stay_linear()
    {
        // 24 nested VML shapes used to parse 2^24 (~16 million) times
        var open = new StringBuilder();
        var close = new StringBuilder();
        for (var i = 0; i < 24; i++)
        {
            open.Append("<w:p><w:r><w:pict><v:shape xmlns:v=\"urn:schemas-microsoft-com:vml\" style=\"position:absolute;width:100pt;height:100pt\"><v:textbox><w:txbxContent>");
            close.Insert(0, "</w:txbxContent></v:textbox></v:shape></w:pict></w:r></w:p>");
        }
        var xml = OfficeFiles.DocumentXml(open + "<w:p><w:r><w:t>Leaf</w:t></w:r></w:p>" + close);
        var docx = OfficeFiles.DocxFromDocumentXml(xml);
        var err = TestUtil.Within(Limit, () => Generator.Generate(docx, "vml.docx"));
        Assert.Null(err);
    }

    [Fact]
    public void Docx_many_tab_stops_and_tabs_stay_fast()
    {
        var tabs = new StringBuilder("<w:tabs>");
        for (var i = 0; i < 2000; i++) tabs.Append($"<w:tab w:val=\"left\" w:pos=\"{i * 20}\"/>");
        tabs.Append("</w:tabs>");
        var runs = new StringBuilder();
        for (var i = 0; i < 2000; i++) runs.Append("<w:tab/>");
        var body = $"<w:p><w:pPr>{tabs}</w:pPr><w:r>{runs}<w:t>end</w:t></w:r></w:p>";
        var docx = OfficeFiles.DocxFromDocumentXml(OfficeFiles.DocumentXml(body));
        var err = TestUtil.Within(Limit, () => Generator.Generate(docx, "tabs.docx"));
        Assert.Null(err);
    }

    [Fact]
    public void WordMl_inherited_namespaces_do_not_explode()
    {
        var ns = new StringBuilder();
        for (var i = 0; i < 200; i++) ns.Append($" xmlns:p{i}=\"urn:example:{new string('a', 100)}/{i}\"");
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <?mso-application progid="Word.Document"?>
            <w:wordDocument xmlns:w="http://schemas.microsoft.com/office/word/2003/wordml"{ns}>
              <w:styles><w:style w:type="paragraph" w:styleId="Normal"><w:pPr/></w:style></w:styles>
              <w:body><w:p><w:r><w:t>Hello WordML</w:t></w:r></w:p></w:body>
            </w:wordDocument>
            """;
        var err = TestUtil.Within(Limit, () => Generator.Generate(Encoding.UTF8.GetBytes(xml), "doc.xml"));
        Assert.Null(err);
    }

    [Fact]
    public void Xps_negative_font_face_index_does_not_crash()
    {
        const string page = """
            <FixedPage xmlns="http://schemas.microsoft.com/xps/2005/06" Width="200" Height="200">
              <Glyphs OriginX="10" OriginY="50" FontUri="/font.ttf#-1" FontRenderingEmSize="16" Fill="#FF000000" UnicodeString="Hi"/>
              <Glyphs OriginX="10" OriginY="80" FontUri="/font.ttf#-2147483648" FontRenderingEmSize="16" Fill="#FF000000" UnicodeString="Hi"/>
            </FixedPage>
            """;
        var fakeFont = new byte[64];
        fakeFont[1] = 1; // TrueType signature 00 01 00 00
        var xps = Zip.Build(
            ("Documents/1/Pages/1.fpage", Encoding.UTF8.GetBytes(page), CompressionLevel.Optimal),
            ("font.ttf", fakeFont, CompressionLevel.Optimal));
        var err = TestUtil.Within(Limit, () => Generator.Generate(xps, "neg.xps"));
        Assert.Null(err);
    }

    // ---- SVG & Embedded Preview regressions ------------------------------------------------------

    [Fact]
    public void Double_gzipped_svg_is_refused()
    {
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"100\" height=\"100\"><rect width=\"100\" height=\"100\"/></svg>");
        var doubleGz = Gzip(Gzip(svg));
        TestUtil.Throws<InvalidDocumentException>(Limit, () => Generator.Generate(doubleGz, "double.svgz"));
    }

    [Fact]
    public void Svg_comment_viewbox_cannot_bypass_blur_limit()
    {
        const string svg = """
            <svg xmlns="http://www.w3.org/2000/svg" width="1000" height="1000">
              <!-- viewBox="0 0 100000000 100000000" -->
              <defs><filter id="b"><feGaussianBlur stdDeviation="2000"/></filter></defs>
              <rect width="1000" height="1000" filter="url(#b)"/>
            </svg>
            """;
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Generator.Generate(Encoding.UTF8.GetBytes(svg), "blur.svg"));
    }

    [Fact]
    public void Svg_redos_morphology_spaces_terminates_fast()
    {
        var spaces = new string(' ', 50_000);
        var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"100\" height=\"100\"><defs><filter id=\"f\"><feMorphology{spaces}radius=\"1\"/></filter></defs></svg>";
        var err = TestUtil.Within(Limit, () => Generator.Generate(Encoding.UTF8.GetBytes(svg), "morph.svg"));
        if (err != null) Assert.IsAssignableFrom<ThumbnailException>(err);
    }

    [Fact]
    public void Svg_hidden_in_dos_eps_preview_is_blocked()
    {
        var evilSvg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"100\" height=\"100\"><rect width=\"100\" height=\"100\"/></svg>");
        var eps = new byte[30 + evilSvg.Length];
        // DOS EPS binary header: C5 D0 D3 C6, PS offset/len = 0, WMF offset/len = 0, TIFF offset = 30, TIFF len = evilSvg.Length
        eps[0] = 0xC5; eps[1] = 0xD0; eps[2] = 0xD3; eps[3] = 0xC6;
        BinaryPrimitives.WriteUInt32LittleEndian(eps.AsSpan(20), 30);
        BinaryPrimitives.WriteUInt32LittleEndian(eps.AsSpan(24), (uint)evilSvg.Length);
        evilSvg.CopyTo(eps, 30);
        TestUtil.Throws<UnsupportedFormatException>(Limit, () => Generator.Generate(eps, "evil.eps"));
    }

    // ---- Markdown, RTF, ODT, Plain Text, J2K regressions -----------------------------------------

    [Fact]
    public void Markdown_redos_wide_table_nested_links_and_emphasis_stay_fast()
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(' ', 20_000).Append("a\n\n");
        sb.Append("| - ".Repeat(200)).Append("!\n\n");
        // Wide table: 300 columns x 200 rows
        sb.Append('|');
        for (var i = 0; i < 300; i++) sb.Append($"c{i}|");
        sb.Append("\n|");
        for (var i = 0; i < 300; i++) sb.Append("-|");
        sb.Append('\n');
        for (var r = 0; r < 200; r++) sb.Append("|x|\n");
        sb.Append('\n');
        // Nested links & emphasis & unclosed comments
        sb.Append(new string('[', 200)).Append("x").Append(new string(']', 200)).Append("(u)\n\n");
        for (var i = 0; i < 2000; i++) sb.Append("*a ");
        for (var i = 0; i < 2000; i++) sb.Append("a* ");
        sb.Append('\n');
        for (var i = 0; i < 2000; i++) sb.Append("<!-- ");
        var md = Encoding.UTF8.GetBytes(sb.ToString());
        var err = TestUtil.Within(Limit, () => Generator.Generate(md, "hostile.md"));
        if (err != null) Assert.IsAssignableFrom<ThumbnailException>(err);
    }

    [Fact]
    public void Rtf_invalid_ansicpg_and_zero_spacing_stay_fast()
    {
        var sb = new StringBuilder(@"{\rtf1");
        for (var i = 0; i < 3000; i++) sb.Append(@"\ansicpg99999 ");
        sb.Append(@"\sl0\fs0 Hello RTF}");
        var err = TestUtil.Within(Limit, () => Generator.Generate(Encoding.ASCII.GetBytes(sb.ToString()), "bad.rtf"));
        Assert.Null(err);
    }

    [Fact]
    public void Plain_text_half_million_lines_stops_at_page_one()
    {
        var text = Encoding.UTF8.GetBytes(new string('\n', 500_000));
        var err = TestUtil.Within(Limit, () => Generator.Generate(text, "lines.txt"));
        Assert.Null(err);
    }

    [Fact]
    public void Odt_huge_font_name_and_zero_line_height_stay_bounded()
    {
        var longFont = new string('A', 20_000);
        var content = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <office:document-content
                xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0"
                xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0"
                xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0"
                xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0">
              <office:automatic-styles>
                <style:style style:name="P1" style:family="paragraph">
                  <style:paragraph-properties fo:line-height="0%"/>
                  <style:text-properties fo:font-family="'{longFont}'" fo:font-size="0pt"/>
                </style:style>
              </office:automatic-styles>
              <office:body><office:text>
                <text:p text:style-name="P1">Hello</text:p>
                <table:table><table:table-row><table:table-cell table:number-columns-spanned="1000"><text:p>x</text:p></table:table-cell></table:table-row></table:table>
              </office:text></office:body>
            </office:document-content>
            """;
        var odt = Zip.Build(("mimetype", "application/vnd.oasis.opendocument.text"), ("content.xml", content));
        var err = TestUtil.Within(Limit, () => Generator.Generate(odt, "weird.odt"));
        Assert.Null(err);
    }

    [Fact]
    public void Jpeg2000_too_many_components_is_refused()
    {
        // Minimal JP2 codestream SOC + SIZ declaring 500 components (cap is 16)
        var cs = new byte[2 + 2 + 38 + 500 * 3];
        cs[0] = 0xFF; cs[1] = 0x4F; // SOC
        cs[2] = 0xFF; cs[3] = 0x51; // SIZ
        BinaryPrimitives.WriteUInt16BigEndian(cs.AsSpan(4), (ushort)(38 + 500 * 3));
        BinaryPrimitives.WriteUInt32BigEndian(cs.AsSpan(8), 100);   // Xsiz
        BinaryPrimitives.WriteUInt32BigEndian(cs.AsSpan(12), 100);  // Ysiz
        BinaryPrimitives.WriteUInt32BigEndian(cs.AsSpan(24), 100);  // XTsiz
        BinaryPrimitives.WriteUInt32BigEndian(cs.AsSpan(28), 100);  // YTsiz
        BinaryPrimitives.WriteUInt16BigEndian(cs.AsSpan(40), 500);  // Csiz = 500
        TestUtil.Throws<InvalidDocumentException>(Limit, () => Generator.Generate(cs, "many.j2k"));
    }

    // ---- PdfPreflight hardening regressions ------------------------------------------------------

    [Fact]
    public void PdfPreflight_catches_string_operands_and_string_subtypes()
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R >>";
        const string pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
        const string formDict = "/Type /XObject /Subtype (Form) /BBox [0 0 200 200]";

        // "(X) Do" invoking a self-referential form whose /Subtype is written as a string "(Form)"
        var pdf = SimplePdf(
        [
            Bytes(catalog), Bytes(pages),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >> >>"),
            PdfStreamObj("", "(X) Do"),
            PdfStreamObj($"{formDict} /Resources << /XObject << /X 5 0 R >> >>", "(X) Do"),
        ]);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(pdf, 1));
    }

    [Fact]
    public void PdfPreflight_restores_font_on_Q_and_charges_ordinary_giant_text()
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R >>";
        const string pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";

        // Giant 500pt ordinary text repeated 5,000 times
        var giant = SimplePdf(
        [
            Bytes(catalog), Bytes(pages),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F 5 0 R >> >> >>"),
            PdfStreamObj("", "BT /F 500 Tf (" + new string('A', 5_000) + ") Tj ET"),
            Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
        ]);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(giant, 1));

        // q /F2 12 Tf Q must restore /F1 (a Type 3 font)
        var restored = SimplePdf(
        [
            Bytes(catalog), Bytes(pages),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R /F2 7 0 R >> >> >>"),
            PdfStreamObj("", "BT /F1 20 Tf q /F2 12 Tf Q (" + new string('a', 5_000) + ") Tj ET"),
            Bytes("<< /Type /Font /Subtype (Type3) /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 6 0 R >> >>"),
            PdfStreamObj("", "1000 0 d0 " + string.Concat(Enumerable.Repeat("0 0 1 1 re f ", 1_000))),
            Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
        ]);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(restored, 1));
    }

    [Fact]
    public void PdfPreflight_charges_soft_mask_on_every_paint_and_rejects_nested_groups()
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R >>";
        const string pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";

        // Soft mask of 5,000 fills painted 1,000 times = 5,000,000 > MaxPageWork
        var smask = SimplePdf(
        [
            Bytes(catalog), Bytes(pages),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /ExtGState << /G 5 0 R >> >> >>"),
            PdfStreamObj("", "/G gs " + string.Concat(Enumerable.Repeat("0 0 1 1 re f ", 1_000))),
            Bytes("<< /Type /ExtGState /SMask << /Type /Mask /S /Luminosity /G 6 0 R >> >>"),
            PdfStreamObj("/Type /XObject /Subtype /Form /BBox [0 0 200 200] /Group << /S /Transparency >>", string.Concat(Enumerable.Repeat("0 0 1 1 re f ", 5_000))),
        ]);
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(smask, 1));

        // 20 nested transparency groups (> MaxTransparencyGroups = 16)
        var objs = new List<byte[]>
        {
            Bytes(catalog), Bytes(pages),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << /X 5 0 R >> >> >>"),
            PdfStreamObj("", "/X Do"),
        };
        for (var i = 0; i < 20; i++)
        {
            objs.Add(i + 1 < 20
                ? PdfStreamObj($"/Type /XObject /Subtype /Form /BBox [0 0 200 200] /Group << /S /Transparency >> /Resources << /XObject << /X {6 + i} 0 R >> >>", "/X Do")
                : PdfStreamObj("/Type /XObject /Subtype /Form /BBox [0 0 200 200] /Group << /S /Transparency >>", "0 0 1 1 re f"));
        }
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => PdfPreflight.Check(SimplePdf(objs), 1));
    }

    [Fact]
    public void PdfPreflight_rejects_invalid_name_escape_and_signed_startxref()
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R >>";
        const string pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";

        var badName = SimplePdf(
        [
            Bytes(catalog), Bytes(pages),
            Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << /Bad#ZZ 5 0 R >> >> >>"),
            PdfStreamObj("", "0 0 1 1 re f"),
            PdfStreamObj("/Type /XObject /Subtype /Form /BBox [0 0 10 10]", "0 0 1 1 re f"),
        ]);
        TestUtil.Throws<InvalidDocumentException>(Limit, () => PdfPreflight.Check(badName, 1));

        var normal = Encoding.Latin1.GetString(SimplePdf([Bytes(catalog), Bytes(pages), Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>")]));
        var signedStartXref = normal.Replace("startxref\n", "startxref\n+");
        TestUtil.Throws<InvalidDocumentException>(Limit, () => PdfPreflight.Check(Bytes(signedStartXref), 1));
    }
}

file static class StringRepeatExtensions
{
    public static string Repeat(this string text, int count)
        => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();
}
