using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FastThumb.Layout;
using SkiaSharp;

namespace FastThumb.Words;

/// <summary>
/// Markdown: CommonMark and the GitHub (GFM) extensions, simplified for a thumbnail. Blocks follow the spec's two-phase
/// strategy (headings, setext headings, rules, block quotes, nested lists, task items, fenced and indented code, tables,
/// HTML blocks); inline emphasis uses the spec's delimiter algorithm (<c>*</c>, <c>_</c>, <c>~~</c>). Links and
/// autolinks are drawn as link-coloured text, images as their alt text, HTML tags are removed and entities decoded.
/// No dependency beyond the BCL; every scan is linear, and top-level blocks are produced lazily so only page 1 is parsed.
/// </summary>
internal static partial class MarkdownReader
{
    private const string Sans = "Arial", Mono = "Courier New";
    private const int MaxNesting = 12;                     // block quotes / lists deeper than this are read as text
    private const int MaxTableColumns = 64;
    private const int MaxTableCells = 50_000;
    private const int MaxCodeBlockLines = 200;
    private const int MaxLinkDepth = 8;
    private const float BodySize = 11f, ListIndent = 20f;
    private static readonly SKColor Ink = new(0xFF1F2328), Muted = new(0xFF59636E), Link = new(0xFF0969DA),
        Shade = new(0xFFF6F8FA), Rule = new(0xFFD1D9E0);

    public static IPageSource Read(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Split('\n');
        var refs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
            if (RefDef().Match(line) is { Success: true } m) refs.Add(Label(m.Groups[1].Value));
        return new LazySource(new BlockParser(refs).Parse(lines, 0));
    }

    private sealed class LazySource(IEnumerable<Block> blocks) : IPageSource
    {
        public PageSetup Page => PageSetup.Default;
        public IEnumerable<Block> Blocks() => blocks;
        public SKImage? LoadImage(string id) => null;
    }

    // ---- blocks ---------------------------------------------------------------------------------

    private sealed class BlockParser(HashSet<string> refs)
    {
        private static readonly RunProps Body = new() { Font = Sans, Size = BodySize, Color = Ink };

        public IEnumerable<Block> Parse(IReadOnlyList<string> lines, int depth)
        {
            Guard.Deeper();
            var paragraph = new List<string>();
            string? listKey = null;                        // marker kind of the list being continued ("-", "1." ...)
            var listNumber = 0;

            for (var i = 0; i < lines.Count;)
            {
                Guard.ConsumeWork();
                var line = lines[i];
                var indent = Indent(line);
                var t = line.TrimStart(' ');

                if (t.Length == 0)
                {
                    foreach (var b in Flush(paragraph)) yield return b;
                    i++;
                    continue;
                }

                if (paragraph.Count > 0 && indent < 4 && Setext().Match(t) is { Success: true } s)
                {
                    yield return Heading(string.Join('\n', paragraph), s.Groups[1].Value[0] == '=' ? 1 : 2);
                    paragraph.Clear();
                    i++;
                    continue;
                }

                // a continuation (or lazy) line of the open paragraph
                if (paragraph.Count > 0 && (indent >= 4 || !StartsBlock(t, interrupting: true)) && TableStart(lines, i) == null)
                {
                    paragraph.Add(t);
                    i++;
                    if (paragraph.Count >= 2000) foreach (var b in Flush(paragraph)) yield return b;
                    continue;
                }
                foreach (var b in Flush(paragraph)) yield return b;
                if (!IsListItem(t, out _, out _, out _)) listKey = null;

                if (indent >= 4)                           // indented code
                {
                    var code = new List<string>();
                    for (; i < lines.Count && (Indent(lines[i]) >= 4 || lines[i].Trim().Length == 0); i++)
                    {
                        Guard.ConsumeWork();
                        code.Add(lines[i].Length >= 4 ? lines[i][4..] : "");
                        if (code.Count >= MaxCodeBlockLines)
                        {
                            yield return CodeBlock(code);
                            code.Clear();
                        }
                    }
                    while (code.Count > 0 && code[^1].Trim().Length == 0) code.RemoveAt(code.Count - 1);
                    if (code.Count > 0) yield return CodeBlock(code);
                    yield return Spacer();
                    continue;
                }

                if (Fence().Match(t) is { Success: true } fence)
                {
                    var marker = fence.Groups[1].Value;
                    var highlighter = Highlighter.For(t[marker.Length..]);
                    var code = new List<string>();
                    var emitted = false;
                    i++;
                    while (i < lines.Count)
                    {
                        Guard.ConsumeWork();
                        var l = lines[i++];
                        var lt = l.TrimStart(' ');
                        if (Indent(l) < 4 && lt.StartsWith(marker, StringComparison.Ordinal) && lt.TrimEnd().All(c => c == marker[0])) break;
                        code.Add(StripIndent(l, indent));
                        if (code.Count >= MaxCodeBlockLines)
                        {
                            yield return CodeBlock(code, highlighter);
                            code.Clear();
                            emitted = true;
                        }
                    }
                    if (code.Count > 0 || !emitted) yield return CodeBlock(code, highlighter);
                    yield return Spacer();
                    continue;
                }

                if (Atx().Match(t) is { Success: true } atx)
                {
                    var content = StripClosingHashes(atx.Groups[2].Value.Trim());
                    yield return Heading(content, atx.Groups[1].Length);
                    i++;
                    continue;
                }

                if (ThematicBreak().IsMatch(t))
                {
                    yield return new Paragraph
                    {
                        Props = new ParaProps { SpaceBefore = 6, SpaceAfter = 12, BorderBottom = true, BorderColor = Rule },
                        MarkProps = new RunProps { Size = 2 },
                    };
                    i++;
                    continue;
                }

                if (t[0] == '>' && depth < MaxNesting)
                {
                    var quoted = new List<string>();
                    while (i < lines.Count)
                    {
                        Guard.ConsumeWork();
                        var l = lines[i];
                        var lt = l.TrimStart(' ');
                        if (Indent(l) < 4 && lt.StartsWith('>')) quoted.Add(lt.Length > 1 && lt[1] == ' ' ? lt[2..] : lt[1..]);
                        else if (lt.Length > 0 && quoted.Count > 0 && quoted[^1].Trim().Length > 0 && !StartsBlock(lt, interrupting: true)) quoted.Add(lt);
                        else break;
                        i++;
                    }
                    foreach (var b in Parse(quoted, depth + 1))
                    {
                        ShiftOne(b, 14, recolor: Muted);
                        yield return b;
                    }
                    continue;
                }

                if (depth < MaxNesting && IsListItem(t, out var key, out var number, out var markerWidth))
                {
                    var contentIndent = indent + markerWidth;
                    var item = new List<string> { t.Length > markerWidth ? t[markerWidth..] : "" };
                    i++;
                    var pendingBlanks = 0;
                    var hadInternalBlank = false;
                    while (i < lines.Count)
                    {
                        Guard.ConsumeWork();
                        var l = lines[i];
                        if (l.Trim().Length == 0) { pendingBlanks++; i++; continue; }
                        if (Indent(l) >= contentIndent)
                        {
                            if (pendingBlanks > 0) { hadInternalBlank = true; item.Add(""); pendingBlanks = 0; }
                            item.Add(l[contentIndent..]);
                            i++;
                            continue;
                        }
                        var lt = l.TrimStart(' ');
                        if (pendingBlanks == 0 && !StartsBlock(lt, interrupting: false)) { item.Add(lt); i++; continue; }  // lazy line; any marker starts a sibling
                        break;
                    }
                    var loose = pendingBlanks > 0 || hadInternalBlank;

                    if (key != listKey) { listKey = key; listNumber = number; } else listNumber++;
                    foreach (var b in ListItem(item, key, listNumber, loose, depth)) yield return b;
                    continue;
                }

                if (TableStart(lines, i) is { } columns)
                {
                    i += 2;
                    var rows = new List<List<string>>();
                    var maxRows = Math.Max(1, MaxTableCells / Math.Max(1, columns.Count));
                    while (i < lines.Count && lines[i].Trim().Length > 0 && !StartsBlock(lines[i].TrimStart(' '), interrupting: true))
                    {
                        Guard.ConsumeWork();
                        if (rows.Count < maxRows)
                        {
                            if (!Guard.TryConsumeCells(columns.Count)) throw new ResourceLimitExceededException($"The document contains more than {Guard.MaxTotalCells:N0} table cells.");
                            rows.Add(SplitRow(lines[i], columns.Count));
                        }
                        i++;
                    }
                    yield return BuildTable(columns, rows);
                    yield return Spacer();
                    continue;
                }

                if (HtmlBlock().Match(t) is { Success: true } html)
                {
                    var tag = html.Groups[1].Value.ToLowerInvariant();
                    var collected = new List<string>();
                    string? end = tag == "!--" ? "-->" : tag is "script" or "style" or "pre" or "textarea" ? "</" + tag : null;
                    while (i < lines.Count)
                    {
                        var l = lines[i++];
                        if (end == null && l.Trim().Length == 0) break;
                        collected.Add(l);
                        if (end != null && l.Contains(end, StringComparison.OrdinalIgnoreCase)) break;
                    }
                    if (tag is "!--" or "script" or "style") continue;
                    var centered = AlignCenter().IsMatch(collected[0]);
                    foreach (var b in Flush(collected.Select(l => l.Trim()).ToList(), centered ? Align.Center : Align.Left)) yield return b;
                    continue;
                }

                if (RefDef().IsMatch(line)) { i++; continue; }

                paragraph.Add(t);
                i++;
            }
            foreach (var b in Flush(paragraph)) yield return b;
        }

        private IEnumerable<Block> Flush(List<string> lines, Align align = Align.Left)
        {
            if (lines.Count == 0) yield break;
            var p = new Paragraph { Props = new ParaProps { SpaceAfter = 9, Line = 276, Align = align }, MarkProps = Body };
            new InlineParser(refs).Parse(string.Join('\n', lines).Trim(), Body, p.Inlines);
            lines.Clear();
            if (p.Inlines.Any(i => i is not BreakInline && (i is not TextInline t || !string.IsNullOrWhiteSpace(t.Text)))) yield return p;
        }

        private Paragraph Heading(string text, int level)
        {
            var run = new RunProps
            {
                Font = Sans,
                Bold = true,
                Color = level == 6 ? Muted : Ink,
                Size = level switch { 1 => 21, 2 => 16.5f, 3 => 13.5f, 4 => 11.5f, 5 => 10.5f, _ => 10 },
            };
            var p = new Paragraph
            {
                Props = new ParaProps { SpaceBefore = 14, SpaceAfter = level <= 2 ? 10 : 6, BorderBottom = level <= 2, BorderColor = Rule },
                MarkProps = run,
            };
            new InlineParser(refs).Parse(text.Trim(), run, p.Inlines);
            return p;
        }

        /// <summary>Tables carry no spacing of their own: this gap follows code blocks and tables.</summary>
        private static Paragraph Spacer() => new() { Props = new ParaProps { SpaceAfter = 9 }, MarkProps = new RunProps { Size = 1 } };

        /// <summary>GitHub's light-theme syntax colours, by <see cref="Highlighter.Kind"/>.</summary>
        private static readonly SKColor[] SyntaxColors =
        [
            Ink, new(0xFFCF222E), new(0xFF0A3069), new(0xFF6E7781), new(0xFF0550AE),   // plain, keyword, string, comment, number
            new(0xFF8250DF), new(0xFF116329), new(0xFF0550AE), new(0xFF953800),         // entity, tag, attribute, variable
        ];

        private static Table CodeBlock(List<string> code, Highlighter? highlighter = null)
        {
            var run = new RunProps { Font = Mono, Size = 9.5f, Color = Ink };
            var runs = new RunProps[SyntaxColors.Length];
            var cell = new Cell { Fill = Shade };
            foreach (var line in code)
            {
                var p = new Paragraph { Props = new ParaProps(), MarkProps = run };
                if (highlighter == null) { if (line.Length > 0) p.Inlines.Add(new TextInline { Props = run, Text = line }); }
                else
                    foreach (var (text, kind) in highlighter.Line(line))
                    {
                        var props = runs[(int)kind] ??= run.Clone();
                        props.Color = SyntaxColors[(int)kind];
                        p.Inlines.Add(new TextInline { Props = props, Text = text });
                    }
                cell.Blocks.Add(p);
            }
            if (cell.Blocks.Count == 0) cell.Blocks.Add(new Paragraph { Props = new ParaProps(), MarkProps = run });
            var table = new Table { Grid = [0], PadLeft = 9, PadRight = 9, PadTop = 7, PadBottom = 7 };
            table.Rows.Add(new Row { Cells = { cell } });
            return table;
        }

        private IEnumerable<Block> ListItem(List<string> lines, string key, int number, bool loose, int depth)
        {
            var task = TaskBox().Match(lines[0]);
            if (task.Success) lines[0] = lines[0][task.Length..];
            var bullet = task.Success
                ? (task.Groups[1].Value == " " ? "□" : "■")   // WGL4 glyphs: present in Arial and Liberation Sans
                : key.Length == 1 ? (depth % 2 == 0 ? "•" : "◦") : number + key[^1..];

            var firstEmitted = false;
            foreach (var block in Parse(lines, depth + 1))
            {
                if (!firstEmitted)
                {
                    firstEmitted = true;
                    if (block is Paragraph { Props.Bullet: null } first)
                    {
                        if (!loose) first.Props.SpaceAfter = Math.Min(first.Props.SpaceAfter, 3);
                        ShiftOne(first, ListIndent, recolor: null);
                        first.Props.FirstLine = -ListIndent;
                        first.Props.Bullet = bullet;
                        first.Props.BulletProps = Body;
                        yield return first;
                        continue;
                    }
                    var synth = new Paragraph
                    {
                        Props = new ParaProps { IndentLeft = ListIndent, FirstLine = -ListIndent, Bullet = bullet, BulletProps = Body, SpaceAfter = loose ? 0 : 0 },
                        MarkProps = Body,
                    };
                    synth.Inlines.Add(new TextInline { Props = Body, Text = " " });
                    yield return synth;
                }
                if (!loose && block is Paragraph p) p.Props.SpaceAfter = Math.Min(p.Props.SpaceAfter, 3);
                ShiftOne(block, ListIndent, recolor: null);
                yield return block;
            }
            if (!firstEmitted)
            {
                var synth = new Paragraph
                {
                    Props = new ParaProps { IndentLeft = ListIndent, FirstLine = -ListIndent, Bullet = bullet, BulletProps = Body },
                    MarkProps = Body,
                };
                synth.Inlines.Add(new TextInline { Props = Body, Text = " " });
                yield return synth;
            }
        }

        private Table BuildTable(List<(string Text, Align Align)> header, List<List<string>> rows)
        {
            var table = new Table
            {
                Grid = new float[header.Count],
                Borders = new Borders { Top = true, Left = true, Bottom = true, Right = true, InsideH = true, InsideV = true },
                PadTop = 3,
                PadBottom = 3,
            };
            var bold = Body.Clone();
            bold.Bold = true;
            table.Rows.Add(Row(header.Select(h => h.Text).ToList(), bold, Shade));
            foreach (var row in rows) table.Rows.Add(Row(row, Body, null));
            return table;

            Row Row(List<string> cells, RunProps run, SKColor? fill)
            {
                var result = new Row();
                for (var c = 0; c < header.Count; c++)
                {
                    var p = new Paragraph { Props = new ParaProps { Align = header[c].Align }, MarkProps = run };
                    if (c < cells.Count) new InlineParser(refs).Parse(cells[c], run, p.Inlines);
                    result.Cells.Add(new Cell { Fill = fill, Blocks = { p } });
                }
                return result;
            }
        }

        /// <summary>The header columns if lines[i] is a table header followed by a matching delimiter row.</summary>
        private static List<(string, Align)>? TableStart(IReadOnlyList<string> lines, int i)
        {
            if (i + 1 >= lines.Count || !lines[i].Contains('|') || !IsDelimiterRow(lines[i + 1].AsSpan())) return null;
            var header = SplitRow(lines[i], MaxTableColumns + 1);
            var delimiters = SplitRow(lines[i + 1], MaxTableColumns + 1);
            if (header.Count != delimiters.Count) return null;
            var count = Math.Min(header.Count, MaxTableColumns);
            var result = new List<(string, Align)>(count);
            for (var c = 0; c < count; c++)
            {
                var d = delimiters[c];
                var align = d.StartsWith(':') && d.EndsWith(':') ? Align.Center : d.EndsWith(':') ? Align.Right : Align.Left;
                result.Add((header[c], align));
            }
            return result;
        }

        private static List<string> SplitRow(string line, int maxCells = MaxTableColumns)
        {
            var t = line.Trim();
            if (t.StartsWith('|')) t = t[1..];
            if (t.EndsWith('|') && !t.EndsWith("\\|", StringComparison.Ordinal)) t = t[..^1];
            var cells = new List<string>();
            var cell = new StringBuilder();
            var code = false;
            for (var k = 0; k < t.Length; k++)
            {
                var c = t[k];
                if (c == '\\' && k + 1 < t.Length && t[k + 1] == '|') { cell.Append('|'); k++; }
                else if (c == '`') { code = !code; cell.Append(c); }
                else if (c == '|' && !code)
                {
                    cells.Add(cell.ToString().Trim());
                    cell.Clear();
                    if (cells.Count >= maxCells) return cells;
                }
                else cell.Append(c);
            }
            cells.Add(cell.ToString().Trim());
            return cells;
        }

        /// <summary>Indents one block (quote or list content) and optionally greys its text.</summary>
        private static void ShiftOne(Block block, float amount, SKColor? recolor)
        {
            if (block is Table table) { table.Indent += amount; return; }
            if (block is not Paragraph p) return;
            p.Props.IndentLeft += amount;
            if (recolor is not { } color) return;
            foreach (var inline in p.Inlines)
                if (inline.Props.Color == Ink) { inline.Props = inline.Props.Clone(); inline.Props.Color = color; }
        }
    }

    // ---- block helpers --------------------------------------------------------------------------

    /// <summary>Linear-time replacement for stripping ATX closing hashes (avoids regex backtracking on runs of spaces).</summary>
    private static string StripClosingHashes(string s)
    {
        var end = s.Length;
        while (end > 0 && s[end - 1] == ' ') end--;
        var hashEnd = end;
        while (end > 0 && s[end - 1] == '#') end--;
        if (end == hashEnd) return s.Trim();
        if (end == 0) return "";
        if (s[end - 1] == ' ')
        {
            while (end > 0 && s[end - 1] == ' ') end--;
            return s[..end];
        }
        return s.Trim();
    }

    /// <summary>Linear-time check for GFM table delimiter rows: optional |, cells of :?-+:? separated by |, optional |.</summary>
    private static bool IsDelimiterRow(ReadOnlySpan<char> line)
    {
        var i = 0;
        var len = line.Length;
        if (len == 0) return false;
        if (line[i] == '|') i++;
        var cells = 0;
        while (i < len)
        {
            while (i < len && line[i] == ' ') i++;
            if (i == len) break;
            if (line[i] == ':') i++;
            var dashes = 0;
            while (i < len && line[i] == '-') { i++; dashes++; }
            if (dashes == 0) return false;
            if (i < len && line[i] == ':') i++;
            while (i < len && line[i] == ' ') i++;
            cells++;
            if (i == len) break;
            if (line[i] != '|') return false;
            i++;
            while (i < len && line[i] == ' ') i++;
            if (i == len) break;
        }
        return cells > 0;
    }

    private static int Indent(string line)
    {
        var n = 0;
        while (n < line.Length && line[n] == ' ') n++;
        return n;
    }

    private static string StripIndent(string line, int count)
    {
        var n = Math.Min(count, Indent(line));
        return line[n..];
    }

    /// <summary>Whether a (left-trimmed) line opens a block that may interrupt a paragraph.</summary>
    private static bool StartsBlock(string t, bool interrupting)
    {
        if (t.Length == 0) return false;
        if (t[0] == '>' || Atx().IsMatch(t) || Fence().IsMatch(t) || ThematicBreak().IsMatch(t)) return true;
        if (t[0] == '<' && HtmlBlock().IsMatch(t)) return true;
        if (!IsListItem(t, out var key, out var number, out var width) || width >= t.Length) return false;
        return !interrupting || key.Length == 1 || number == 1;  // an ordered list interrupts a paragraph only at 1
    }

    private static bool IsListItem(string t, out string key, out int number, out int width)
    {
        key = ""; number = 0; width = 0;
        var m = ListMarker().Match(t);
        if (!m.Success) return false;
        var marker = m.Groups[1].Value;
        var spaces = m.Groups[2].Length;
        if (marker.Length > 1) { number = int.Parse(marker[..^1]); key = "1" + marker[^1]; } else key = marker;
        width = marker.Length + (spaces is 0 or > 4 ? 1 : spaces);
        return true;
    }

    private static string Label(string label) => Regex.Replace(label.Trim(), @"\s+", " ").ToUpperInvariant();

    private const string RefDefPattern = @"^ {0,3}\[((?:[^\]\\]|\\.){1,999})\]:\s*\S";
    private const string AtxPattern = @"^(#{1,6})(?:[ ]+(.*))?$";
    private const string SetextPattern = @"^(=+|-+)[ ]*$";
    private const string ThematicBreakPattern = @"^(?:(?:\*[ ]*){3,}|(?:-[ ]*){3,}|(?:_[ ]*){3,})$";
    private const string FencePattern = @"^(`{3,}(?=[^`]*$)|~{3,})";
    private const string ListMarkerPattern = @"^([-+*]|[0-9]{1,9}[.)])(?:( +)|$)";
    private const string TaskBoxPattern = @"^\[([ xX])\](?:[ ]+|$)";
    private const string HtmlBlockPattern = @"^<(!--|/?[a-zA-Z][a-zA-Z0-9-]*)(?=[\s/>]|$)";
    private const string AlignCenterPattern = @"align\s*=\s*[""']?center";
#if NET7_0_OR_GREATER
    [GeneratedRegex(RefDefPattern)] private static partial Regex RefDef();
    [GeneratedRegex(AtxPattern)] private static partial Regex Atx();
    [GeneratedRegex(SetextPattern)] private static partial Regex Setext();
    [GeneratedRegex(ThematicBreakPattern)] private static partial Regex ThematicBreak();
    [GeneratedRegex(FencePattern)] private static partial Regex Fence();
    [GeneratedRegex(ListMarkerPattern)] private static partial Regex ListMarker();
    [GeneratedRegex(TaskBoxPattern)] private static partial Regex TaskBox();
    [GeneratedRegex(HtmlBlockPattern)] private static partial Regex HtmlBlock();
    [GeneratedRegex(AlignCenterPattern, RegexOptions.IgnoreCase)] private static partial Regex AlignCenter();
#else
    // the regex source generator needs .NET 7: older targets compile each pattern once, on first use
    private static Regex Compiled(string pattern, RegexOptions options = RegexOptions.None) => new(pattern, options | RegexOptions.Compiled);
    private static Regex? s_refDef;
    private static Regex RefDef() => s_refDef ??= Compiled(RefDefPattern);
    private static Regex? s_atx;
    private static Regex Atx() => s_atx ??= Compiled(AtxPattern);
    private static Regex? s_setext;
    private static Regex Setext() => s_setext ??= Compiled(SetextPattern);
    private static Regex? s_thematicBreak;
    private static Regex ThematicBreak() => s_thematicBreak ??= Compiled(ThematicBreakPattern);
    private static Regex? s_fence;
    private static Regex Fence() => s_fence ??= Compiled(FencePattern);
    private static Regex? s_listMarker;
    private static Regex ListMarker() => s_listMarker ??= Compiled(ListMarkerPattern);
    private static Regex? s_taskBox;
    private static Regex TaskBox() => s_taskBox ??= Compiled(TaskBoxPattern);
    private static Regex? s_htmlBlock;
    private static Regex HtmlBlock() => s_htmlBlock ??= Compiled(HtmlBlockPattern);
    private static Regex? s_alignCenter;
    private static Regex AlignCenter() => s_alignCenter ??= Compiled(AlignCenterPattern, RegexOptions.IgnoreCase);
#endif

    // ---- inlines --------------------------------------------------------------------------------

    [Flags]
    private enum Style { None = 0, Bold = 1, Italic = 2, Strike = 4, Code = 8, Link = 16, Image = 32 }

    private sealed class Token
    {
        public string Text = "";
        public char Delim;                                 // '*', '_' or '~' for a delimiter run, else 0
        public int Count, Original;
        public bool Open, Close, Break;
        public Style Style;
    }

    private sealed class InlineParser(HashSet<string> refs)
    {
        private string _source = "";
        private Dictionary<int, int> _brackets = null!;
        private Dictionary<int, int> _parens = null!;
        private Dictionary<int, List<int>> _backtickRuns = null!;
        private int _lastCommentClose;

        public void Parse(string text, RunProps baseRun, List<Inline> output)
        {
            if (text.Length == 0) return;
            _source = text;
            _brackets = Matching(text, '[', ']');
            _parens = Matching(text, '(', ')');
            _backtickRuns = new Dictionary<int, List<int>>();
            for (var k = 0; k < text.Length;)
            {
                if (text[k] != '`') { k++; continue; }
                var start = k;
                while (k < text.Length && text[k] == '`') k++;
                if (start > 0 && text[start - 1] == '\\') continue;
                if (!_backtickRuns.TryGetValue(k - start, out var list)) _backtickRuns[k - start] = list = [];
                list.Add(start);
            }
            _lastCommentClose = text.LastIndexOf("-->", StringComparison.Ordinal);

            var tokens = Tokens(0, text.Length, Style.None, 0);
            var cache = new Dictionary<Style, RunProps>();
            var pending = new StringBuilder();
            var pendingStyle = Style.None;

            foreach (var token in tokens)
            {
                if (token.Break)
                {
                    Emit();
                    output.Add(new BreakInline { Props = baseRun });
                    continue;
                }
                var value = token.Delim != 0 ? new string(token.Delim, token.Count) : token.Text;
                if (value.Length == 0) continue;
                if (token.Style != pendingStyle) Emit();
                pendingStyle = token.Style;
                pending.Append(value);
            }
            Emit();

            void Emit()
            {
                if (pending.Length == 0) return;
                output.Add(new TextInline { Props = Props(pendingStyle), Text = pending.ToString() });
                pending.Clear();
            }

            RunProps Props(Style style)
            {
                if (style == Style.None) return baseRun;
                if (cache.TryGetValue(style, out var cached)) return cached;
                var run = baseRun.Clone();
                if (style.HasFlag(Style.Bold)) run.Bold = true;
                if (style.HasFlag(Style.Italic) || style.HasFlag(Style.Image)) run.Italic = true;
                if (style.HasFlag(Style.Strike)) run.Strike = true;
                if (style.HasFlag(Style.Code)) { run.Font = Mono; run.Size = baseRun.Size * 0.92f; }
                if (style.HasFlag(Style.Image)) run.Color = Muted;
                if (style.HasFlag(Style.Link)) run.Color = Link;
                return cache[style] = run;
            }
        }

        private int FindClosingBackticks(int length, int afterIndex, int endLimit)
        {
            if (!_backtickRuns.TryGetValue(length, out var positions)) return -1;
            int lo = 0, hi = positions.Count - 1, ans = -1;
            while (lo <= hi)
            {
                var mid = (lo + hi) >> 1;
                if (positions[mid] > afterIndex) { ans = positions[mid]; hi = mid - 1; }
                else lo = mid + 1;
            }
            return ans >= 0 && ans + length <= endLimit ? ans : -1;
        }

        /// <summary>Scans a slice of <see cref="_source"/> into tokens and resolves emphasis; links recurse on indices without copying.</summary>
        private List<Token> Tokens(int start, int end, Style style, int depth)
        {
            Guard.Deeper();
            var text = _source;
            var tokens = new List<Token>();
            var buffer = new StringBuilder();

            void Literal() { if (buffer.Length > 0) tokens.Add(new Token { Text = buffer.ToString(), Style = style }); buffer.Clear(); }
            void Add(Token token) { Literal(); Guard.ConsumeWork(); tokens.Add(token); }

            var i = start;
            while (i < end)
            {
                if (((i - start) & 1023) == 0) Guard.Check();
                var c = text[i];
                switch (c)
                {
                    case '\\' when i + 1 < end && text[i + 1] == '\n':
                        Add(new Token { Break = true });
                        i += 2;
                        continue;
                    case '\\' when i + 1 < end && text[i + 1] < 128 && IsPunctuation(text[i + 1]):
                        buffer.Append(text[i + 1]);
                        i += 2;
                        continue;

                    case '`':
                        {
                            var n = 0;
                            while (i + n < end && text[i + n] == '`') n++;
                            var close = FindClosingBackticks(n, i, end);
                            if (close < 0) { buffer.Append('`', n); i += n; continue; }
                            var code = text[(i + n)..close].Replace('\n', ' ');
                            if (code.Length > 1 && code[0] == ' ' && code[^1] == ' ' && code.Trim().Length > 0) code = code[1..^1];
                            Add(new Token { Text = code, Style = style | Style.Code });
                            i = close + n;
                            continue;
                        }

                    case '*' or '_' or '~':
                        {
                            var n = 0;
                            while (i + n < end && text[i + n] == c) n++;
                            var before = i == start ? ' ' : text[i - 1];
                            var after = i + n >= end ? ' ' : text[i + n];
                            var left = !char.IsWhiteSpace(after) && (!IsPunctuation(after) || char.IsWhiteSpace(before) || IsPunctuation(before));
                            var right = !char.IsWhiteSpace(before) && (!IsPunctuation(before) || char.IsWhiteSpace(after) || IsPunctuation(after));
                            var token = new Token { Delim = c, Count = n, Original = n, Style = style };
                            if (c == '_') { token.Open = left && (!right || IsPunctuation(before)); token.Close = right && (!left || IsPunctuation(after)); }
                            else { token.Open = left; token.Close = right; }
                            if (c == '~' && n > 2) token.Open = token.Close = false;
                            Add(token);
                            i += n;
                            continue;
                        }

                    case '!' when depth < MaxLinkDepth && i + 1 < end && text[i + 1] == '[' && TryLink(i + 1, image: true):
                    case '[' when depth < MaxLinkDepth && TryLink(i, image: false):
                        continue;

                    case '<':
                        {
                            // handle HTML comments in linear time (O(1) rejection when no closing "-->" exists ahead)
                            if (i + 3 < end && text[i + 1] == '!' && text[i + 2] == '-' && text[i + 3] == '-')
                            {
                                if (i + 4 <= _lastCommentClose)
                                {
                                    var searchLen = Math.Min(4096, end - (i + 4));
                                    var commentEnd = searchLen >= 3 ? text.IndexOf("-->", i + 4, searchLen, StringComparison.Ordinal) : -1;
                                    if (commentEnd >= 0) { i = commentEnd + 3; continue; }
                                }
                                break;
                            }
                            var auto = Autolink().Match(text, i);
                            if (auto.Success && auto.Index == i && i + auto.Length <= end)
                            {
                                Add(new Token { Text = auto.Groups[1].Value, Style = style | Style.Link });
                                i += auto.Length;
                                continue;
                            }
                            var tag = InlineTag().Match(text, i);
                            if (tag.Success && tag.Index == i && i + tag.Length <= end)
                            {
                                if (tag.Groups[1].Value.Equals("br", StringComparison.OrdinalIgnoreCase)) Add(new Token { Break = true });
                                i += tag.Length;
                                continue;
                            }
                            break;
                        }

                    case '&':
                        {
                            var entity = Entity().Match(text, i);
                            if (entity.Success && entity.Index == i && i + entity.Length <= end)
                            {
                                buffer.Append(WebUtility.HtmlDecode(entity.Value));
                                i += entity.Length;
                                continue;
                            }
                            break;
                        }

                    case 'h' or 'w' when (i == start || char.IsWhiteSpace(text[i - 1]) || text[i - 1] is '(' or '*' or '_' or '~'):
                        {
                            var bare = BareLink().Match(text, i);
                            if (bare.Success && bare.Index == i)
                            {
                                var maxLen = Math.Min(bare.Length, end - i);
                                var url = text.Substring(i, maxLen).TrimEnd('?', '!', '.', ',', ':', '*', '_', '~', '\'', '"');
                                int openParens = 0, closeParens = 0;
                                foreach (var ch in url) { if (ch == '(') openParens++; else if (ch == ')') closeParens++; }
                                var endLen = url.Length;
                                while (endLen > 0 && url[endLen - 1] == ')' && closeParens > openParens) { endLen--; closeParens--; }
                                if (endLen != url.Length) url = url[..endLen];
                                if (url.Length > 0)
                                {
                                    Add(new Token { Text = url, Style = style | Style.Link });
                                    i += url.Length;
                                    continue;
                                }
                            }
                            break;
                        }

                    case '\n':
                        {
                            var spaces = 0;
                            while (buffer.Length > 0 && buffer[^1] == ' ') { buffer.Length--; spaces++; }
                            if (spaces >= 2) Add(new Token { Break = true }); else buffer.Append(' ');
                            i++;
                            while (i < end && text[i] == ' ') i++;
                            continue;
                        }
                }
                buffer.Append(c);
                i++;
            }
            Literal();
            Emphasis(tokens);
            return tokens;

            // [text](dest "title"), [text][label], [text][], [text]; with image: ![alt](...)
            bool TryLink(int open, bool image)
            {
                var close = _brackets.GetValueOrDefault(open, -1);
                if (close < 0 || close >= end) return false;
                var linkEnd = -1;
                if (close + 1 < end && text[close + 1] == '(' && _parens.GetValueOrDefault(close + 1, -1) is var p and >= 0 && p < end)
                    linkEnd = p + 1;
                else if (refs.Count > 0 && close + 1 < end && text[close + 1] == '[' && _brackets.GetValueOrDefault(close + 1, -1) is var b and >= 0 && b < end)
                {
                    var labelLen = b - (close + 2);
                    var rawLen = labelLen == 0 ? close - (open + 1) : labelLen;
                    if (rawLen <= 1000)
                    {
                        var raw = labelLen == 0 ? text[(open + 1)..close] : text[(close + 2)..b];
                        if (refs.Contains(Label(raw))) linkEnd = b + 1;
                    }
                }
                else if (refs.Count > 0 && close - (open + 1) <= 1000 && refs.Contains(Label(text[(open + 1)..close])))
                    linkEnd = close + 1;
                if (linkEnd < 0) return false;

                Literal();
                var flags = style | (image ? Style.Image : Style.Link);
                foreach (var t in Tokens(open + 1, close, flags, depth + 1))
                {
                    if (image && t.Delim != 0) continue;   // alt text is plain: emphasis markers are dropped
                    if (image && !t.Break) t.Style = flags;
                    t.Open = t.Close = false;              // resolved inside the link: never matched outside it
                    tokens.Add(t);
                }
                i = linkEnd;
                return true;
            }
        }

        /// <summary>Linear-time "process emphasis" over delimiter runs using a linked active-delimiter list and style diff arrays.</summary>
        private static void Emphasis(List<Token> tokens)
        {
            var n = tokens.Count;
            if (n < 2) return;
            var prev = new int[n];
            var next = new int[n];
            int head = -1, tail = -1;
            for (var k = 0; k < n; k++)
            {
                if (tokens[k].Delim == 0) { prev[k] = next[k] = -1; continue; }
                prev[k] = tail;
                next[k] = -1;
                if (tail >= 0) next[tail] = k; else head = k;
                tail = k;
            }
            if (head < 0) return;

            void Unlink(int idx)
            {
                var p = prev[idx];
                var nx = next[idx];
                if (p >= 0) next[p] = nx; else head = nx;
                if (nx >= 0) prev[nx] = p; else tail = p;
                prev[idx] = next[idx] = -1;
            }

            var boldDiff = new int[n + 1];
            var italicDiff = new int[n + 1];
            var strikeDiff = new int[n + 1];
            var bottoms = new int[18];
            Array.Fill(bottoms, -1);

            var steps = 0;
            for (var c = head; c >= 0;)
            {
                if ((++steps & 1023) == 0) Guard.Check();
                var closer = tokens[c];
                if (!closer.Close || closer.Count == 0) { c = next[c]; continue; }
                var delimIdx = closer.Delim == '*' ? 0 : closer.Delim == '_' ? 1 : 2;
                var botKey = delimIdx * 6 + (closer.Original % 3) * 2 + (closer.Open ? 1 : 0);
                var bot = bottoms[botKey];
                var found = -1;
                for (var o = prev[c]; o > bot; o = prev[o])
                {
                    var opener = tokens[o];
                    if (opener.Delim != closer.Delim || !opener.Open || opener.Count == 0) continue;
                    if (closer.Delim == '~' ? opener.Count != closer.Count
                        : (opener.Close || closer.Open) && (opener.Original + closer.Original) % 3 == 0 && (opener.Original % 3 != 0 || closer.Original % 3 != 0))
                        continue;
                    found = o;
                    break;
                }
                if (found < 0)
                {
                    bottoms[botKey] = c;
                    var nextC = next[c];
                    if (!closer.Open) { closer.Close = false; Unlink(c); }
                    c = nextC;
                    continue;
                }

                var start = tokens[found];
                var use = closer.Delim == '~' ? closer.Count : start.Count >= 2 && closer.Count >= 2 ? 2 : 1;
                if (closer.Delim == '~') { strikeDiff[found + 1]++; strikeDiff[c]--; }
                else if (use == 2) { boldDiff[found + 1]++; boldDiff[c]--; }
                else { italicDiff[found + 1]++; italicDiff[c]--; }

                // unlink every delimiter strictly inside the matched pair (each visited at most once)
                for (var k = next[found]; k >= 0 && k < c;)
                {
                    var nx = next[k];
                    tokens[k].Open = tokens[k].Close = false;
                    Unlink(k);
                    k = nx;
                }
                start.Count -= use;
                closer.Count -= use;
                if (start.Count == 0) Unlink(found);
                if (closer.Count == 0)
                {
                    var nextC = next[c];
                    Unlink(c);
                    c = nextC;
                }
            }

            int b = 0, it = 0, st = 0;
            for (var k = 0; k < n; k++)
            {
                b += boldDiff[k];
                it += italicDiff[k];
                st += strikeDiff[k];
                if (b > 0) tokens[k].Style |= Style.Bold;
                if (it > 0) tokens[k].Style |= Style.Italic;
                if (st > 0) tokens[k].Style |= Style.Strike;
            }
        }

        /// <summary>Position of the matching close for every open bracket (backslash-escaped ones are skipped); O(n).</summary>
        private static Dictionary<int, int> Matching(string text, char open, char close)
        {
            var result = new Dictionary<int, int>();
            var stack = new Stack<int>();
            for (var k = 0; k < text.Length; k++)
            {
                if (text[k] == '\\') { k++; continue; }
                if (text[k] == open) stack.Push(k);
                else if (text[k] == close && stack.Count > 0) result[stack.Pop()] = k;
            }
            return result;
        }

        private static bool IsPunctuation(char c) => char.IsPunctuation(c) || char.IsSymbol(c);
    }

    private const string AutolinkPattern = @"\G<([a-zA-Z][a-zA-Z0-9+.\-]{1,31}:[^\s<>]*|[a-zA-Z0-9.!#$%&'*+/=?^_`{|}~\-]+@[a-zA-Z0-9](?:[a-zA-Z0-9\-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9\-]{0,61}[a-zA-Z0-9])?)*)>";
    private const string InlineTagPattern = @"\G</?([a-zA-Z][a-zA-Z0-9-]*)(?:\s[^<>]*)?/?>";
    private const string EntityPattern = @"\G&(?:#[0-9]{1,7}|#[xX][0-9a-fA-F]{1,6}|[a-zA-Z][a-zA-Z0-9]{1,31});";
    private const string BareLinkPattern = @"\G(?:https?://|www\.)[^\s<]+";
#if NET7_0_OR_GREATER
    [GeneratedRegex(AutolinkPattern)] private static partial Regex Autolink();
    [GeneratedRegex(InlineTagPattern)] private static partial Regex InlineTag();
    [GeneratedRegex(EntityPattern)] private static partial Regex Entity();
    [GeneratedRegex(BareLinkPattern)] private static partial Regex BareLink();
#else
    private static Regex? s_autolink;
    private static Regex Autolink() => s_autolink ??= Compiled(AutolinkPattern);
    private static Regex? s_inlineTag;
    private static Regex InlineTag() => s_inlineTag ??= Compiled(InlineTagPattern);
    private static Regex? s_entity;
    private static Regex Entity() => s_entity ??= Compiled(EntityPattern);
    private static Regex? s_bareLink;
    private static Regex BareLink() => s_bareLink ??= Compiled(BareLinkPattern);
#endif
}
