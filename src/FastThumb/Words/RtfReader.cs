using System.Globalization;
using System.Text;
using FastThumb.Layout;
using SkiaSharp;

namespace FastThumb.Words;

/// <summary>
/// RTF → blocks: groups, control words, \'hh and \u escapes, font and colour tables, character and paragraph
/// formatting, simple tables (\trowd … \cell … \row), page size and margins. Pictures, shapes, headers,
/// footnotes and field instructions are skipped.
/// </summary>
internal static class RtfReader
{
    private sealed class State
    {
        public RunProps Run = new() { Size = 12 };
        public ParaProps Para = new();
        public bool InTable, Hidden;
        public int UnicodeSkip = 1;
        public string Destination = "";   // "" = document text, otherwise the name of the destination being read
        public State Clone() => new() { Run = Run.Clone(), Para = Para.Clone(), InTable = InTable, Hidden = Hidden, UnicodeSkip = UnicodeSkip, Destination = Destination };
    }

    private static readonly HashSet<string> SkippedDestinations = new(StringComparer.Ordinal)
    {
        "stylesheet", "info", "pict", "header", "headerl", "headerr", "headerf", "footer", "footerl", "footerr", "footerf", "footnote", "fldinst",
        "object", "datafield", "themedata", "colorschememapping", "latentstyles", "datastore", "generator", "listtable", "listoverridetable",
        "rsidtbl", "xmlnstbl", "pgdsctbl", "mmathPr", "shp", "shpinst", "shppict", "nonshppict", "bkmkstart", "bkmkend", "comment", "annotation",
        "filetbl", "revtbl", "operator", "author", "title", "subject", "keywords", "doccomm", "private", "panose", "falt", "listtext", "pntext", "wgrffmtfilter",
    };

    private sealed class SeededIntComparer : IEqualityComparer<int>
    {
        private readonly uint _seed = (uint)Guid.NewGuid().GetHashCode() | 1u;
        public bool Equals(int x, int y) => x == y;
        public int GetHashCode(int obj)
        {
            uint h = (uint)obj ^ _seed;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            return (int)h;
        }
    }

    public static IPageSource Read(byte[] data)
    {
        const int MaxBlocks = 50_000;
        const int MaxInlinesPerPara = 8_192;
        const int MaxCellBlocks = 2_000;
        const int MaxRowCells = 256;
        const int MaxFonts = 4_096;
        const int MaxColors = 4_096;

        var text = Encoding.Latin1.GetString(data); // byte-transparent: \'hh bytes are decoded with the document code page
        var codePage = Encoding.GetEncoding(1252);
        var codePages = new Dictionary<int, Encoding?> { [1252] = codePage };
        var badCodePages = 0;
        var fastFonts = new string?[1024];
        var extraFonts = new Dictionary<int, string>(new SeededIntComparer());
        var colors = new List<SKColor?>();
        float paperWidth = 12240, paperHeight = 15840, left = 1800, right = 1800, top = 1440, bottom = 1440;
        var defaultFont = 0;

        void SetFont(int index, string name)
        {
            var clamped = Guard.ClampFontName(name);
            if ((uint)index < (uint)fastFonts.Length) fastFonts[index] = clamped;
            else if (extraFonts.Count < MaxFonts || extraFonts.ContainsKey(index)) extraFonts[index] = clamped;
        }

        string? GetFont(int index)
        {
            if ((uint)index < (uint)fastFonts.Length) return fastFonts[index];
            return extraFonts.TryGetValue(index, out var name) ? name : null;
        }

        var stack = new Stack<State>();
        var state = new State();
        var blocks = new List<Block>();
        var cells = new List<Cell>();
        var cellBlocks = new List<Block>();
        var edges = new List<float>();
        var rowBorders = false;
        var paragraph = new List<Inline>();
        var buffer = new StringBuilder();
        var pendingBytes = new List<byte>();
        var skipChars = 0;
        var fontIndex = -1;
        var fontName = new StringBuilder();
        int red = -1, green = -1, blue = -1;

        void FlushBytes()
        {
            if (pendingBytes.Count == 0) return;
            Append(codePage.GetString(pendingBytes.ToArray()));
            pendingBytes.Clear();
        }
        void Append(string value)
        {
            if (state.Destination == "fonttbl") { if (fontName.Length < Guard.MaxFontNameLength) fontName.Append(value); return; }
            if (state.Destination.Length > 0 || state.Hidden) return;
            buffer.Append(value);
        }
        void FlushText()
        {
            FlushBytes();
            if (buffer.Length == 0) return;
            if (paragraph.Count < MaxInlinesPerPara)
            {
                Guard.ConsumeTextChars(buffer.Length);
                paragraph.Add(new TextInline { Props = state.Run.Clone(), Text = buffer.ToString() });
            }
            buffer.Clear();
        }
        void EndParagraph()
        {
            FlushText();
            if (blocks.Count >= MaxBlocks) { paragraph.Clear(); return; }
            var block = new Paragraph { Props = state.Para.Clone(), MarkProps = state.Run.Clone(), Inlines = [.. paragraph] };
            paragraph.Clear();
            if (state.InTable)
            {
                if (cellBlocks.Count < MaxCellBlocks) cellBlocks.Add(block);
            }
            else { FlushOrphanCells(); blocks.Add(block); }
        }
        void FlushOrphanCells()
        {
            foreach (var cell in cells)
                foreach (var b in cell.Blocks) { if (blocks.Count >= MaxBlocks) break; blocks.Add(b); }
            foreach (var b in cellBlocks) { if (blocks.Count >= MaxBlocks) break; blocks.Add(b); }
            cells.Clear();
            cellBlocks.Clear();
        }

        // each group saves a copy of the state: past this depth groups are flattened into the one that holds them
        const int MaxDepth = 1000;
        var flattened = 0;
        var i = 0;
        var steps = 0;
        while (i < text.Length && blocks.Count < MaxBlocks)
        {
            if ((++steps & 1023) == 0) Guard.Check();
            var c = text[i];
            if (c == '{')
            {
                FlushText();
                if (stack.Count < MaxDepth) stack.Push(state.Clone()); else flattened++;
                i++;
                continue;
            }
            if (c == '}' && flattened > 0) { FlushText(); flattened--; i++; continue; }
            if (c == '}')
            {
                FlushText();
                var closing = state.Destination;
                if (stack.Count > 0) state = stack.Pop();
                if (closing == "fonttbl" && state.Destination != "fonttbl") fontName.Clear();
                i++;
                continue;
            }
            if (c is '\r' or '\n') { i++; continue; }
            if (c != '\\')
            {
                if (skipChars > 0) { skipChars--; i++; continue; }
                FlushBytes();
                if (state.Destination == "fonttbl")
                {
                    if (c == ';') { if (fontIndex >= 0) SetFont(fontIndex, fontName.ToString().Trim()); fontName.Clear(); }
                    else if (fontName.Length < Guard.MaxFontNameLength) fontName.Append(c);
                }
                else if (state.Destination == "colortbl")
                {
                    if (c == ';' && colors.Count < MaxColors) { colors.Add(red < 0 ? null : new SKColor((byte)Math.Clamp(red, 0, 255), (byte)Math.Clamp(green, 0, 255), (byte)Math.Clamp(blue, 0, 255))); red = green = blue = -1; }
                }
                else Append(c.ToString());
                i++;
                continue;
            }

            // control symbol or control word
            i++;
            if (i >= text.Length) break;
            c = text[i];
            if (!char.IsAsciiLetter(c))
            {
                i++;
                switch (c)
                {
                    case '\'':
                        if (i + 2 <= text.Length && byte.TryParse(text.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                        {
                            i += 2;
                            if (skipChars > 0) skipChars--; else pendingBytes.Add(value);
                        }
                        break;
                    case '\\' or '{' or '}': FlushBytes(); Append(c.ToString()); break;
                    case '~': FlushBytes(); Append(" "); break;
                    case '_': FlushBytes(); Append("-"); break;
                    case '*':
                        // {\*\destination ...}: ignorable. Skip the whole group unless it is one we read.
                        var peek = i;
                        if (peek < text.Length && text[peek] == '\\')
                        {
                            var end = peek + 1;
                            while (end < text.Length && char.IsAsciiLetter(text[end])) end++;
                            var word = text[(peek + 1)..end];
                            if (word is not ("fldrslt" or "shptxt")) state.Destination = "skip";
                        }
                        break;
                    case '\r' or '\n': if (state.Destination.Length == 0) EndParagraph(); break; // "\<newline>" is \par
                }
                continue;
            }

            var startWord = i;
            while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
            var name = text[startWord..i];
            var hasParameter = false;
            var parameter = 0;
            var startNumber = i;
            if (i < text.Length && (text[i] == '-' || char.IsAsciiDigit(text[i])))
            {
                i++;
                while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                hasParameter = int.TryParse(text.AsSpan(startNumber, i - startNumber), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out parameter);
            }
            if (i < text.Length && text[i] == ' ') i++;
            var on = !hasParameter || parameter != 0;

            if (state.Destination == "skip") continue;
            if (SkippedDestinations.Contains(name)) { state.Destination = "skip"; continue; }
            if (name is "fonttbl" or "colortbl") { state.Destination = name; continue; }
            if (state.Destination == "fonttbl") { if (name == "f") fontIndex = parameter; continue; }
            if (state.Destination == "colortbl")
            {
                switch (name) { case "red": red = parameter; break; case "green": green = parameter; break; case "blue": blue = parameter; break; }
                continue;
            }

            if (name is not ("u" or "uc")) FlushBytes();
            switch (name)
            {
                // document
                case "ansicpg":
                    if (codePages.TryGetValue(parameter, out var knownCp))
                    {
                        if (knownCp != null) codePage = knownCp;
                    }
                    else if (parameter is >= 37 and <= 65001 && badCodePages < 16 && codePages.Count < 64)
                    {
                        try { codePage = Encoding.GetEncoding(parameter); codePages[parameter] = codePage; }
                        catch (Exception) { codePages[parameter] = null; badCodePages++; }
                    }
                    break;
                case "deff": defaultFont = parameter; break;
                case "paperw": paperWidth = parameter; break;
                case "paperh": paperHeight = parameter; break;
                case "margl": left = parameter; break;
                case "margr": right = parameter; break;
                case "margt": top = parameter; break;
                case "margb": bottom = parameter; break;

                // characters
                case "u":
                    FlushBytes();
                    Append(((char)(ushort)(short)parameter).ToString());
                    skipChars = state.UnicodeSkip;
                    break;
                case "uc": state.UnicodeSkip = Math.Clamp(parameter, 0, 16); break;
                case "plain": FlushText(); state.Run = new RunProps { Size = 12, Font = GetFont(defaultFont) ?? "Times New Roman" }; state.Hidden = false; break;
                case "b": FlushText(); state.Run.Bold = on; break;
                case "i": FlushText(); state.Run.Italic = on; break;
                case "ul": FlushText(); state.Run.Underline = on; break;
                case "ulnone": FlushText(); state.Run.Underline = false; break;
                case "fs": FlushText(); state.Run.Size = Math.Clamp(parameter / 2f, 1f, 1000f); break;
                case "f": FlushText(); if (GetFont(parameter) is { Length: > 0 } family) state.Run.Font = family; break;
                case "cf": FlushText(); state.Run.Color = parameter > 0 && parameter < colors.Count && colors[parameter] is { } color ? color : SKColors.Black; break;
                case "v": FlushText(); state.Hidden = on; break;
                case "tab": FlushText(); if (state.Destination.Length == 0 && paragraph.Count < MaxInlinesPerPara) paragraph.Add(new TabInline { Props = state.Run.Clone() }); break;
                case "line": FlushText(); if (state.Destination.Length == 0 && paragraph.Count < MaxInlinesPerPara) paragraph.Add(new BreakInline { Props = state.Run.Clone() }); break;
                case "page": FlushText(); if (state.Destination.Length == 0 && paragraph.Count < MaxInlinesPerPara) paragraph.Add(new BreakInline { Props = state.Run.Clone(), Page = true }); break;
                case "emdash": Append("—"); break;
                case "endash": Append("–"); break;
                case "lquote": Append("‘"); break;
                case "rquote": Append("’"); break;
                case "ldblquote": Append("“"); break;
                case "rdblquote": Append("”"); break;
                case "bullet": Append("•"); break;

                // paragraphs
                case "par": if (state.Destination.Length == 0) EndParagraph(); break;
                case "pard": state.Para = new ParaProps(); state.InTable = false; break;
                case "qc": state.Para.Align = Align.Center; break;
                case "qr": state.Para.Align = Align.Right; break;
                case "qj": state.Para.Align = Align.Justify; break;
                case "ql": state.Para.Align = Align.Left; break;
                case "li": state.Para.IndentLeft = Math.Clamp(parameter / 20f, -1440f, 1440f); break;
                case "ri": state.Para.IndentRight = Math.Clamp(parameter / 20f, -1440f, 1440f); break;
                case "fi": state.Para.FirstLine = Math.Clamp(parameter / 20f, -1440f, 1440f); break;
                case "sb": state.Para.SpaceBefore = Math.Clamp(parameter / 20f, 0f, 1440f); break;
                case "sa": state.Para.SpaceAfter = Math.Clamp(parameter / 20f, 0f, 1440f); break;
                case "sbauto": state.Para.AutoBefore = on; break;
                case "saauto": state.Para.AutoAfter = on; break;
                case "pagebb": state.Para.PageBreakBefore = on; break;
                case "sl":
                    if (parameter == 0) { state.Para.Line = 240; state.Para.LineRule = "auto"; }
                    else if (parameter < 0)
                    {
                        var abs = parameter == int.MinValue ? 28800 : Math.Clamp(-parameter, 20, 28800);
                        state.Para.Line = abs;
                        state.Para.LineRule = "exact";
                    }
                    else { state.Para.Line = Math.Clamp(parameter, 20, 28800); state.Para.LineRule = "atLeast"; }
                    break;
                case "slmult":
                    if (parameter == 1 && state.Para.Line > 0)
                    {
                        state.Para.LineRule = "auto";
                        state.Para.Line = Math.Clamp(state.Para.Line, 60f, 4800f);
                    }
                    break;

                // tables
                case "intbl": state.InTable = true; break;
                case "trowd": edges.Clear(); rowBorders = false; break;
                case "cellx": if (edges.Count < MaxRowCells) edges.Add(parameter / 20f); break;
                case "brdrs" or "brdrdb" or "brdrth" or "brdrhair" or "brdrdot" or "brdrdash": rowBorders = true; break;
                case "cell":
                    if (state.Destination.Length > 0) break;
                    state.InTable = true;
                    EndParagraph();
                    if (cells.Count < MaxRowCells) cells.Add(new Cell { Blocks = [.. cellBlocks] });
                    cellBlocks.Clear();
                    break;
                case "row":
                    if (state.Destination.Length > 0 || cells.Count == 0) break;
                    var table = new Table();
                    if (rowBorders) table.Borders = new Borders { Top = true, Left = true, Bottom = true, Right = true, InsideH = true, InsideV = true };
                    var row = new Row();
                    row.Cells.AddRange(cells);
                    table.Rows.Add(row);
                    table.Grid = new float[cells.Count];
                    if (edges.Count >= cells.Count)
                    {
                        float previous = 0;
                        for (var k = 0; k < cells.Count; k++) { table.Grid[k] = Math.Max(0, edges[k] - previous); previous = edges[k]; }
                    }
                    blocks.Add(table);
                    cells.Clear();
                    cellBlocks.Clear();
                    break;
            }
        }

        FlushText();
        if (paragraph.Count > 0) EndParagraph();
        FlushOrphanCells();
        return new StaticSource(new PageSetup(paperWidth / 20, paperHeight / 20, top / 20, right / 20, bottom / 20, left / 20), blocks);
    }
}
