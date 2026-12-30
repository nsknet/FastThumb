using System.Collections;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace FastThumb.Scene;

/// <summary>
/// Measures the pages of a PDF before PDFium is given the file. PDFium expands nested content streams (form XObjects,
/// tiling patterns, soft-mask groups, Type 3 glyph procedures, annotation appearances) without a work limit: a few
/// kilobytes of forms that each draw the next one twice take gigabytes and then overflow the native stack, which ends
/// the process and cannot be caught. A page whose work cannot be bounded here is refused instead.
/// </summary>
/// <remarks>
/// The reader is a small PDF parser of its own and follows what PDFium does with a damaged or ambiguous file (the
/// cross-reference table rebuilt by scanning, a wrong stream length, an unknown filter, where an inline image ends),
/// because a file that this reader and PDFium understand differently would be a way around the check. Where PDFium's
/// behaviour is not known for certain, the costlier reading is taken.
/// </remarks>
internal static class PdfPreflight
{
    /// <summary>Most drawing operators one page may run, nested content streams counted every time they run.</summary>
    private const long MaxPageWork = 2_000_000;

    /// <summary>
    /// Work charged for painting the whole page once (a fill, a stroke, an image or a shading that covers it), and that
    /// share of it for a smaller area. PDFium draws a form, a pattern cell or a glyph procedure in one go, without the
    /// pauses that let a call stop: a page that paints its whole area tens of thousands of times inside one form kept
    /// it busy for minutes whatever the time limit, while the same number of small fills took under a second. The
    /// operators alone do not tell those apart; the area does.
    /// </summary>
    private const long PaintWorkPerPage = 1_000;

    /// <summary>Most operators read while measuring one page: the work of a page is found without running it, but not for free.</summary>
    private const long MaxScannedOperators = MaxPageWork;

    /// <summary>Largest content, object or cross-reference stream once decoded.</summary>
    private const int MaxStreamBytes = 64 << 20;

    /// <summary>Most decoded bytes held at one time (content streams nest), and most read for one page (opening the document counts for the first).</summary>
    private const long MaxLiveBytes = 256L << 20, MaxReadBytes = 1L << 30;

    /// <summary>Deepest nesting of content streams. PDFium stops following forms at 40, but not patterns and glyphs.</summary>
    private const int MaxNesting = 64;

    /// <summary>Deepest nesting of arrays and dictionaries in one object; PDFium gives up on an object at 64.</summary>
    private const int MaxObjectDepth = 64;

    /// <summary>PDFium ignores object numbers above this.</summary>
    private const int MaxObjectNumber = 4 << 20;

    /// <summary>
    /// Most cells of a tiling pattern over the page, and most when the cells overlap so much that PDFium draws the
    /// pattern anew for each one. Measured: PDFium spends 0.6 µs on a copied cell and far more on a drawn one, in a
    /// loop that neither cancellation nor a deadline can interrupt. Over the page these add up by the share of it that
    /// each path covers, as the time does (measured: 58 ms for a hatch over a whole page, 0.05 ms for one over a small shape;
    /// a drawing has thousands of those), and the cells around the shapes themselves have a limit of their own.
    /// </summary>
    private const double MaxPatternCells = 50e6, MaxDrawnPatternCells = 50e3, MaxShapePatternCells = 500e3;

    /// <summary>
    /// Memory for the bitmaps of transparent forms that are drawn inside one another: PDFium keeps one of the size of the
    /// page for each level (measured: 7 bytes a pixel), so a page nested this deep is drawn with fewer pixels.
    /// </summary>
    private const long MaxLayerBytes = 1L << 30;

    /// <summary>Most pixels to draw a page with whose transparent forms nest <paramref name="layers"/> deep, as <see cref="Check"/> returns it.</summary>
    public static long PixelsFor(int layers, long maxPixels) => layers <= 1 ? maxPixels : Math.Min(maxPixels, MaxLayerBytes / (8L * layers));

    /// <summary>Refuses a PDF whose first <paramref name="maxPages"/> pages cannot be shown to stay within the limits.</summary>
    /// <returns>how many page-sized bitmaps PDFium may hold at one time for forms drawn inside one another</returns>
    /// <exception cref="ResourceLimitExceededException">A page takes too much work, or draws itself.</exception>
    /// <exception cref="UnsupportedFormatException">The PDF needs a password.</exception>
    /// <exception cref="InvalidDocumentException">The PDF cannot be read.</exception>
    public static int Check(byte[] pdf, int maxPages)
    {
        if (maxPages <= 0) return 0;
        var layers = 0;
        // Fail-closed: every triggered reading must succeed (a decoy reading must never rescue a failed primary reading).
        var first = new Reading();
        var failure = Attempt(pdf, maxPages, first, ref layers);
        if (first.ScanDiffers)
        {
            var second = new Reading { ByBytes = true };
            var f2 = Attempt(pdf, maxPages, second, ref layers);
            failure ??= f2;
            if (second.Conflicts) failure ??= Attempt(pdf, maxPages, new Reading { ByBytes = true, DirectWins = true }, ref layers);
        }
        if (first.Conflicts) failure ??= Attempt(pdf, maxPages, new Reading { DirectWins = true }, ref layers);
        if (failure != null) throw failure;
        return layers;
    }

    /// <summary>One way of reading a file whose table is rebuilt, and what was found out about the others while doing so.</summary>
    private sealed class Reading
    {
        /// <summary>Objects are looked for byte by byte, not word by word.</summary>
        public bool ByBytes;
        /// <summary>Of an object defined on its own and inside an object stream, the first is taken.</summary>
        public bool DirectWins;
        /// <summary>Out: looking byte by byte finds other objects than looking word by word.</summary>
        public bool ScanDiffers;
        /// <summary>Out: an object is defined both on its own and inside an object stream.</summary>
        public bool Conflicts;
    }

    /// <summary>Measures the pages in one reading; returns null, or why the file cannot be read that way.</summary>
    private static InvalidDocumentException? Attempt(byte[] pdf, int maxPages, Reading reading, ref int layers)
    {
        try
        {
            var scan = new Scan(new Document(pdf, reading));
            scan.Pages(maxPages);
            layers = Math.Max(layers, scan.Layers);
            return null;
        }
        // the limits (and cancellation) are final; a password is too when PDFium's own way of reading asks for it
        catch (InvalidDocumentException e) when (e.GetType() == typeof(InvalidDocumentException)) { return e; }
        catch (UnsupportedFormatException e) when (reading.ByBytes || reading.DirectWins) { return new InvalidDocumentException(e.Message, e); }
        // a damaged file surfaces as whatever the broken field tripped over
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or FormatException or ArithmeticException
            or InvalidDataException or IOException or KeyNotFoundException or InvalidCastException or NullReferenceException
            or InvalidOperationException or NotSupportedException or CryptographicException)
        {
            return new InvalidDocumentException("The PDF cannot be read.", e);
        }
    }

    private static InvalidDocumentException Unreadable() => new("The PDF cannot be read.");

    private static ResourceLimitExceededException TooMuch() => new("The PDF page takes too many drawing operations.");

    private static ResourceLimitExceededException TooLarge() => new("The PDF holds a stream that is too large once decompressed.");

    // ---- syntax ------------------------------------------------------------------------------------------------

    private const byte Regular = 0, White = 1, Delimiter = 2;

    /// <summary>Character classes as PDFium has them: besides the six of the specification, 0x80 and 0xFF separate tokens.</summary>
    private static readonly byte[] Class = Classes();

    private static byte[] Classes()
    {
        var classes = new byte[256];
        foreach (var b in new byte[] { 0, 9, 10, 12, 13, 32, 0x80, 0xFF }) classes[b] = White;
        foreach (var c in "()<>[]{}/%") classes[c] = Delimiter;
        return classes;
    }

    private static bool IsDigit(byte b) => (uint)(b - '0') <= 9;

    private static bool IsNumeric(byte b) => IsDigit(b) || b is (byte)'+' or (byte)'-' or (byte)'.';

    private static int Hex(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };

    /// <summary>The number written at <paramref name="start"/>: sign, digits, fraction. PDF has no exponents.</summary>
    private static double Number(byte[] data, int start, int end)
    {
        var i = start;
        var negative = false;
        if (i < end && data[i] is (byte)'+' or (byte)'-') negative = data[i++] == '-';
        double value = 0;
        for (; i < end && IsDigit(data[i]); i++) value = value * 10 + (data[i] - '0');
        if (i < end && data[i] == '.')
        {
            var unit = 0.1;
            for (i++; i < end && IsDigit(data[i]); i++, unit *= 0.1) value += (data[i] - '0') * unit;
        }
        return negative ? -value : value;
    }

    /// <summary>A name as text, one character per byte, with its #xx escapes decoded; rejects invalid # escapes or >254-byte names.</summary>
    private static string NameText(byte[] data, int start, int end)
    {
        var length = end - start;
        if (length > 254) throw Unreadable();
        Span<char> text = length <= 128 ? stackalloc char[length] : new char[length];
        var n = 0;
        for (var i = start; i < end; i++)
        {
            var b = data[i];
            if (b == '#')
            {
                if (i + 2 >= end || Hex(data[i + 1]) < 0 || Hex(data[i + 2]) < 0) throw Unreadable();
                b = (byte)(Hex(data[i + 1]) << 4 | Hex(data[i + 2]));
                i += 2;
            }
            text[n++] = (char)b;
        }
        return text.Slice(0, n).ToString();
    }

    /// <summary>Skips a literal string that starts at <paramref name="position"/>; returns how many bytes it holds.</summary>
    private static int SkipLiteral(byte[] data, ref int position, int end, List<byte>? into = null, int maxInto = int.MaxValue)
    {
        var count = 0;
        var depth = 1;
        var i = position + 1;
        while (i < end)
        {
            var b = data[i++];
            if (b == '(') depth++;
            else if (b == ')')
            {
                if (--depth == 0) break;
            }
            else if (b == '\\' && i < end)
            {
                b = data[i++];
                switch (b)
                {
                    case (byte)'n': b = 10; break;
                    case (byte)'r': b = 13; break;
                    case (byte)'t': b = 9; break;
                    case (byte)'b': b = 8; break;
                    case (byte)'f': b = 12; break;
                    case 13:   // a line continued: no byte
                        if (i < end && data[i] == 10) i++;
                        continue;
                    case 10: continue;
                    case >= (byte)'0' and <= (byte)'7':
                        var code = b - '0';
                        for (var digits = 1; digits < 3 && i < end && data[i] is >= (byte)'0' and <= (byte)'7'; digits++) code = code * 8 + (data[i++] - '0');
                        b = (byte)code;
                        break;
                }
            }
            count++;
            if (into != null && into.Count < maxInto) into.Add(b);
        }
        position = i;
        return count;
    }

    /// <summary>Skips a hexadecimal string that starts at <paramref name="position"/>; returns how many bytes it holds.</summary>
    private static int SkipHex(byte[] data, ref int position, int end, List<byte>? into = null, int maxInto = int.MaxValue)
    {
        var digits = 0;
        var high = 0;
        var i = position + 1;
        while (i < end)
        {
            var b = data[i++];
            if (b == '>') break;
            var value = Hex(b);
            if (value < 0) continue;
            if ((digits++ & 1) == 0) high = value;
            else if (into != null && into.Count < maxInto) into.Add((byte)(high << 4 | value));
        }
        if ((digits & 1) != 0 && into != null && into.Count < maxInto) into.Add((byte)(high << 4));
        position = i;
        return (digits + 1) / 2;
    }

    private sealed class Dict : Dictionary<string, object?>
    {
        public object? Get(string key) => TryGetValue(key, out var value) ? value : null;
    }

    private sealed class Ref(int number)
    {
        public readonly int Number = number;
    }

    /// <summary>A stream object: its dictionary and where its data lies in the file, still encoded.</summary>
    private sealed class PdfStream(Dict dict, int number, int generation, int start, int length)
    {
        public readonly Dict Dict = dict;
        public readonly int Number = number, Generation = generation, Start = start, Length = length;
    }

    /// <summary>
    /// Reads objects: null (null), bool, double, name (string), string (byte[]), array (List), dictionary (Dict), reference (Ref).
    /// </summary>
    private sealed class Parser(byte[] data, int position, int end)
    {
        public int Position = position;

        public void SkipWhite()
        {
            while (Position < end)
            {
                var b = data[Position];
                if (Class[b] == White) Position++;
                else if (b == '%')
                {
                    while (Position < end && data[Position] is not (10 or 13)) Position++;
                }
                else break;
            }
            Furthest = Math.Max(Furthest, Position);
        }

        /// <summary>An unsigned integer at the position, ended by something that is not part of a word.</summary>
        public bool Integer(out long value)
        {
            value = 0;
            var i = Position;
            for (; i < end && IsDigit(data[i]); i++)
            {
                if (value < long.MaxValue / 20) value = value * 10 + (data[i] - '0');
            }
            if (i == Position || (i < end && Class[data[i]] == Regular)) return false;
            Position = i;
            return true;
        }

        /// <summary>The furthest byte read, also one that was only looked at.</summary>
        public int Furthest { get; private set; } = position;

        /// <summary>A number in front of "obj" as PDFium reads it: any word of digits, signs and dots, by the digits it starts with.</summary>
        /// <param name="odd">whether the word is anything but digits</param>
        public bool HeaderNumber(out long value, out bool odd)
        {
            value = 0;
            odd = IsSignedOrDottedNumeric();
            if (!odd) return Integer(out value);
            var negative = data[Position] == '-';
            if (data[Position] is (byte)'+' or (byte)'-') Position++;
            for (; Position < end && IsDigit(data[Position]); Position++) value = Math.Min(value * 10 + (data[Position] - '0'), int.MaxValue);
            while (Position < end && Class[data[Position]] == Regular) Position++;
            if (negative) value = -value;
            return true;
        }

        /// <summary>True when the token at the current position is a numeric word with a sign or decimal point.</summary>
        public bool IsSignedOrDottedNumeric()
        {
            var i = Position;
            if (i >= end) return false;
            var hasSpecial = false;
            for (; i < end && Class[data[i]] == Regular; i++)
            {
                if (!IsNumeric(data[i])) return false;
                hasSpecial |= !IsDigit(data[i]);
            }
            return hasSpecial;   // also a sign or a dot alone, which PDFium reads as 0
        }

        private void SkipDeepContainer(bool isArray)
        {
            var depth = 1;
            var steps = 0;
            while (Position < end && depth > 0)
            {
                if ((++steps & 4095) == 0) Guard.Check();
                var b = data[Position];
                if (b == '%') { while (Position < end && data[Position] is not (10 or 13)) Position++; continue; }
                if (b == '(') { SkipLiteral(data, ref Position, end); continue; }
                if (b == '<' && Position + 1 < end && data[Position + 1] == '<') { Position += 2; if (!isArray) depth++; continue; }
                if (b == '<') { SkipHex(data, ref Position, end); continue; }
                if (b == '>' && Position + 1 < end && data[Position + 1] == '>') { Position += 2; if (!isArray) depth--; continue; }
                if (b == '[') { Position++; if (isArray) depth++; continue; }
                if (b == ']') { Position++; if (isArray) depth--; continue; }
                Position++;
            }
        }

        public bool Keyword(ReadOnlySpan<byte> word)
        {
            if (!data.AsSpan(Position, end - Position).StartsWith(word)) return false;
            var after = Position + word.Length;
            if (after < end && Class[data[after]] == Regular) return false;
            Position = after;
            return true;
        }

        private struct Frame
        {
            public List<object?>? Array;
            public Dict? Dict;
            public string? Key;
        }

        /// <summary>
        /// The object at the position. Arrays and dictionaries are kept on a stack of their own, not the call stack:
        /// a file can nest them hundreds of thousands deep. Past <see cref="MaxObjectDepth"/> the object reads as null.
        /// </summary>
        public object? Object()
        {
            List<Frame>? stack = null;
            for (var read = 1; ; read++)
            {
                if ((read & 4095) == 0) Guard.Check();
                SkipWhite();
                if (Position >= end) return Unwind(stack);
                object? value;
                var b = data[Position];
                var next = Position + 1 < end ? data[Position + 1] : (byte)0;
                var isJunk = false;
                switch (b)
                {
                    case (byte)'<' when next == '<':
                    case (byte)'[':
                        Position += b == '[' ? 1 : 2;
                        stack ??= [];
                        // where a dictionary expects a key, PDFium passes over whatever is not a name
                        if (stack.Count > 0 && stack[stack.Count - 1] is { Dict: not null, Key: null }) continue;
                        if (stack.Count >= MaxObjectDepth)
                        {
                            // drop only the nested part (like PDFium), keeping the enclosing object intact
                            SkipDeepContainer(b == '[');
                            value = null;
                            break;
                        }
                        stack.Add(b == '[' ? new Frame { Array = [] } : new Frame { Dict = [] });
                        continue;
                    case (byte)'>':
                    case (byte)']':
                        Position += b == '>' && next == '>' ? 2 : 1;
                        if (stack == null || stack.Count == 0) return null;
                        var top = stack[stack.Count - 1];
                        if (b == ']' ? top.Array == null : top.Dict == null || next != '>')
                        {
                            // not what is open: junk; but ">>" also closes the dictionary around an array that it ends
                            if (b == '>' && next == '>') Position -= 2;
                            isJunk = true;
                            value = null;
                            break;
                        }
                        stack.RemoveAt(stack.Count - 1);
                        value = b == ']' ? top.Array : top.Dict;
                        break;
                    case (byte)'/':
                        var start = ++Position;
                        while (Position < end && Class[data[Position]] == Regular) Position++;
                        value = NameText(data, start, Position);
                        break;
                    case (byte)'(':
                    case (byte)'<':
                        var bytes = new List<byte>();
                        if (b == '(') SkipLiteral(data, ref Position, end, bytes);
                        else SkipHex(data, ref Position, end, bytes);
                        value = bytes.ToArray();
                        break;
                    case (byte)')':
                    case (byte)'{':
                    case (byte)'}':
                        Position++;
                        if (stack == null || stack.Count == 0) return null;
                        value = null;
                        isJunk = true;
                        break;
                    default:
                        var word = Position;
                        var numeric = true;
                        for (; Position < end && Class[data[Position]] == Regular; Position++) numeric &= IsNumeric(data[Position]);
                        if (numeric) value = Reference(word) ?? (object)Number(data, word, Position);
                        else
                        {
                            var text = data.AsSpan(word, Position - word);
                            if (text.SequenceEqual("true"u8)) value = true;
                            else if (text.SequenceEqual("false"u8)) value = false;
                            else if (text.SequenceEqual("null"u8)) value = null;
                            else if (stack == null || stack.Count == 0 || text.SequenceEqual("endobj"u8) || text.SequenceEqual("stream"u8)
                                || text.SequenceEqual("endstream"u8) || text.SequenceEqual("obj"u8) || text.SequenceEqual("xref"u8) || text.SequenceEqual("trailer"u8))
                            {
                                // the object ended without its brackets being closed: what was read of it is the object
                                Position = word;
                                return Unwind(stack);
                            }
                            else { value = null; isJunk = true; }
                        }
                        break;
                }
                if (stack == null || stack.Count == 0) return value;
                Guard.ConsumeWork();
                var open = stack[stack.Count - 1];
                if (isJunk && open.Array != null)
                {
                    // PDFium ends an array at the first thing that is no object (tried on the bundled build)
                    stack.RemoveAt(stack.Count - 1);
                    value = open.Array;
                    if (stack.Count == 0) return value;
                    open = stack[stack.Count - 1];
                    isJunk = false;
                }
                if (open.Array != null) open.Array.Add(value);
                else if (open.Key == null)
                {
                    if (value is string key)
                    {
                        open.Key = key;
                        stack[stack.Count - 1] = open;
                    }
                }
                else
                {
                    // junk in the place of a value: the key is dropped, and an earlier value of it stays
                    if (!isJunk) open.Dict![open.Key] = value;
                    open.Key = null;
                    stack[stack.Count - 1] = open;
                }
            }
        }

        private static object? Unwind(List<Frame>? stack)
        {
            if (stack == null || stack.Count == 0) return null;
            for (var i = stack.Count - 1; i > 0; i--)
            {
                var value = (object?)stack[i].Array ?? stack[i].Dict;
                var parent = stack[i - 1];
                if (parent.Array != null) parent.Array.Add(value);
                else if (parent.Key != null) parent.Dict![parent.Key] = value;
            }
            return (object?)stack[0].Array ?? stack[0].Dict;
        }

        /// <summary>"12 0 R" where the word that starts at <paramref name="word"/> is the 12; supports comments, signs and dots as PDFium does.</summary>
        private Ref? Reference(int word)
        {
            // any two words of digits, signs and dots before the R; the number is what the first starts with ("4.9" is 4)
            var i = word;
            if (i < Position && data[i] is (byte)'+' or (byte)'-') i++;
            long number = 0;
            for (; i < Position && IsDigit(data[i]); i++) number = Math.Min(number * 10 + (data[i] - '0'), int.MaxValue);
            if (data[word] == '-') number = 0;
            if (number > MaxObjectNumber) number = 0;   // no such object: null, as for PDFium
            i = Position;
            SkipWhiteAndComments(ref i);
            var generation = i;
            while (i < end && IsNumeric(data[i])) i++;
            if (i == generation || (i < end && Class[data[i]] == Regular)) return null;
            var gap = i;
            SkipWhiteAndComments(ref i);
            if (i == gap || i >= end || data[i] != 'R' || (i + 1 < end && Class[data[i + 1]] == Regular)) return null;
            Position = i + 1;
            return new Ref((int)number);
        }

        private void SkipWhiteAndComments(ref int i)
        {
            while (i < end)
            {
                var b = data[i];
                if (Class[b] == White) i++;
                else if (b == '%') { while (i < end && data[i] is not (10 or 13)) i++; }
                else break;
            }
            Furthest = Math.Max(Furthest, i);
        }
    }

    // ---- document ----------------------------------------------------------------------------------------------

    /// <summary>The objects of a PDF: cross-reference table, object streams, decryption and stream filters.</summary>
    private sealed class Document
    {
        private const long Free = -1, Unusable = long.MinValue;

        private readonly byte[] _data;
        /// <summary>Where the header is: PDFium counts every offset in the file from there.</summary>
        private readonly int _base;
        /// <summary>Object number to offset in the file, to -2 - (object stream &lt;&lt; 32 | index), or to <see cref="Free"/>.</summary>
        private readonly Dictionary<int, long> _xref = [];
        private readonly Dictionary<int, int> _xrefGen = [];
        private readonly Dictionary<int, object?> _objects = [];
        private readonly HashSet<int> _loading = [];
        private readonly Dictionary<int, ObjectStream?> _objectStreams = [];
        private readonly Dict _trailer = [];
        private readonly Dictionary<PdfStream, ArraySegment<byte>> _decoded = [];
        private long _decodedBytes, _objectStreamBytes, _readBytes, _bytesParsed, _objectStreamEntries;
        private bool _rebuilt;
        private bool _cycleBlocked;
        private int _lastEndStreamStart = -1, _lastEndStreamPos = -1;
        private int _lastEndObjStart = -1, _lastEndObjPos = -1;
        private readonly Reading _reading;
        private Crypt? _crypt;

        public readonly Dict Root;
        public bool HadDamagedDeflate;

        public Document(byte[] data, Reading reading)
        {
            _data = data;
            _reading = reading;
            _base = data.AsSpan(0, Math.Min(data.Length, 1024 + 4)).IndexOf("%PDF"u8);   // all that PDFium asks of a header
            if (_base < 0) throw Unreadable();
            bool read;
            try { read = ReadXref() && _trailer.Get("Root") is Ref; }
            catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or InvalidCastException or ArithmeticException) { read = false; }
            // the other readings are of the rebuilt table; what the damaged one says is still wanted (see Rebuild)
            if (reading.ByBytes || reading.DirectWins) read = false;
            if (read) Encryption();
            else Rebuild();
            var root = AsDict(_trailer.Get("Root"));
            // PDFium scans the file for objects as well when the table gives it a document without pages
            if (!_rebuilt && (root == null || !HasPages(root)))
            {
                Rebuild();
                root = AsDict(_trailer.Get("Root"));
            }
            // a trailer that is gone or names something else: the last object that says it is the catalogue
            if (root == null || (_rebuilt && !HasPages(root))) root = Catalog() ?? root;
            Root = root ?? throw Unreadable();
            // PDFium goes by the object number alone, whatever the stream says it is
            if (_crypt is { EncryptMetadata: false } && Root.Get("Metadata") is Ref metadata) _crypt.Plain = metadata.Number;
        }

        /// <summary>Whether PDFium counts any page in the tree: by /Count, or by a leaf that it reaches.</summary>
        private bool HasPages(Dict root)
        {
            if (AsDict(root.Get("Pages")) is not { } pages) return false;
            if (!pages.ContainsKey("Kids")) return true;
            var visited = new HashSet<Dict>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<Dict>();
            stack.Push(pages);
            var steps = 0;
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (!visited.Add(node)) continue;
                // a /Count that PDFium believes; it looks at the kids only without one
                if (AsNumber(node.Get("Count")) is >= 1 and < 0xFFFFF) return true;
                if (Resolve(node.Get("Kids")) is not List<object?> kids) continue;
                for (var i = kids.Count - 1; i >= 0; i--)
                {
                    if ((++steps & 1023) == 0) Guard.Check();
                    if (steps > 1_000_000) throw new ResourceLimitExceededException("The PDF page tree is too large.");
                    if (AsDict(kids[i]) is not { } kid) continue;
                    if (!kid.ContainsKey("Kids")) return true;
                    stack.Push(kid);
                }
            }
            return false;
        }

        // ---- objects ----

        public object? Resolve(object? value)
        {
            if (value is Ref reference)
            {
                value = Load(reference.Number);
                if (value is Ref) return null; // PDFium does not chain indirect references to indirect references
            }
            return value;
        }

        /// <summary>The dictionary a value stands for; of a stream, its dictionary (as PDFium has it).</summary>
        public Dict? AsDict(object? value) => Resolve(value) switch
        {
            Dict dict => dict,
            PdfStream stream => stream.Dict,
            _ => null,
        };

        public double? AsNumber(object? value) => Resolve(value) as double?;

        public string? AsName(object? value) => Resolve(value) as string;

        public string? AsNameOrString(object? value) => Resolve(value) switch
        {
            string s => s,
            byte[] b => System.Text.Encoding.Latin1.GetString(b),
            _ => null,
        };

        private const int MaxCachedObjects = 65_536;
        private const long MaxObjectStreamEntries = 2L * MaxObjectNumber;

        private object? Load(int number)
        {
            if (_objects.TryGetValue(number, out var known)) return known;
            if (!_xref.TryGetValue(number, out var entry) || entry == Free) return null;
            // an object can need another to be read (a stream its /Length); a chain of those is not followed far
            if (_loading.Count >= 16 || !_loading.Add(number))
            {
                _cycleBlocked = true;
                return null;
            }
            var prevBlocked = _cycleBlocked;
            _cycleBlocked = false;
            object? value;
            bool blocked;
            try
            {
                if (entry >= 0) value = entry < _data.Length ? Indirect(number, (int)entry) : null;
                else
                {
                    var packed = -(entry + 2);
                    value = FromObjectStream(number, (int)(packed >> 32), (int)(packed & 0x7FFFFFFF));
                }
                blocked = _cycleBlocked;
            }
            finally
            {
                _loading.Remove(number);
                _cycleBlocked = prevBlocked || _cycleBlocked;
            }
            if (!blocked)
            {
                if (_objects.Count >= MaxCachedObjects) _objects.Clear();
                _objects[number] = value;
            }
            return value;
        }

        /// <summary>The object "number generation obj ..." at an offset; null when another object is there, as for PDFium.</summary>
        private object? Indirect(int number, int offset) => Indirect(number, offset, out _);

        private object? Indirect(int number, int offset, out int end)
        {
            var parser = new Parser(_data, offset, _data.Length);
            end = offset;
            parser.SkipWhite();
            if (!parser.HeaderNumber(out var found, out var odd) || found != number) return null;
            parser.SkipWhite();
            if (!parser.HeaderNumber(out var generation, out var oddGeneration)) return null;
            parser.SkipWhite();
            if (!parser.Keyword("obj"u8)) return null;
            // an object for PDFium, though no one writes them like this
            if (odd || oddGeneration || generation > 65535) throw Unreadable();
            var value = parser.Object();
            end = parser.Position;
            _bytesParsed += parser.Furthest - offset;
            if (value is not Dict dict) return value;
            parser.SkipWhite();
            _bytesParsed += parser.Furthest - end;
            if (!parser.Keyword("stream"u8)) return value;
            var stream = Stream(dict, number, (int)generation, parser.Position);
            end = stream.Start + stream.Length;
            return stream;
        }

        private bool IsWholeKeywordAt(int pos, ReadOnlySpan<byte> word)
        {
            if (pos < 0 || pos + word.Length > _data.Length) return false;
            if (pos > 0 && Class[_data[pos - 1]] == Regular) return false;
            var after = pos + word.Length;
            if (after < _data.Length && Class[_data[after]] == Regular) return false;
            return true;
        }

        private int FindWholeKeyword(int start, ReadOnlySpan<byte> word, ref int cachedStart, ref int cachedPos)
        {
            if (cachedStart >= 0 && start >= cachedStart && (cachedPos < 0 || start <= cachedPos))
                return cachedPos;
            var search = start;
            var found = -1;
            while (search < _data.Length)
            {
                var rel = _data.AsSpan(search).IndexOf(word);
                if (rel < 0) break;
                var pos = search + rel;
                if (IsWholeKeywordAt(pos, word)) { found = pos; break; }
                search = pos + 1;
            }
            cachedStart = start;
            cachedPos = found;
            return found;
        }

        private PdfStream Stream(Dict dict, int number, int generation, int start)
        {
            // PDFium reads on to the end of the line; anything but blanks there is refused
            while (start < _data.Length && _data[start] is 9 or 32) start++;
            if (start < _data.Length)
            {
                if (_data[start] == 13)
                {
                    start++;
                    if (start < _data.Length && _data[start] == 10) start++;
                }
                else if (_data[start] == 10) start++;
                else throw Unreadable(); // non-EOL byte immediately after "stream" keyword
            }
            var length = -1;
            if (AsNumber(dict.Get("Length")) is { } declared && declared >= 0 && start + declared <= _data.Length)
            {
                var after = start + (int)declared;
                var skipped = 0;
                while (after < _data.Length && Class[_data[after]] == White && skipped < 16) { after++; skipped++; }
                if (after < _data.Length && _data.AsSpan(after).StartsWith("endstream"u8) && IsWholeKeywordAt(after, "endstream"u8))
                    length = (int)declared;
            }
            if (length < 0)
            {
                // no length, or not the right one: the data ends at the next whole "endstream" or "endobj"
                var esPos = FindWholeKeyword(start, "endstream"u8, ref _lastEndStreamStart, ref _lastEndStreamPos);
                var eoPos = FindWholeKeyword(start, "endobj"u8, ref _lastEndObjStart, ref _lastEndObjPos);
                var endPos = esPos >= 0 && eoPos >= 0 ? Math.Min(esPos, eoPos) : esPos >= 0 ? esPos : eoPos >= 0 ? eoPos : _data.Length;
                length = Math.Max(0, endPos - start);
                if (length > 0 && _data[start + length - 1] == 10) length--;
                if (length > 0 && _data[start + length - 1] == 13) length--;
            }
            return new PdfStream(dict, number, generation, start, length);
        }

        private sealed class ObjectStream(PdfStream source, int first, int[] numbers, int[] offsets)
        {
            public readonly PdfStream Source = source;
            public readonly int First = first;
            public readonly int[] Numbers = numbers, Offsets = offsets;
            public byte[]? Data;
        }

        private object? FromObjectStream(int number, int container, int index)
        {
            if (ObjectStreamOf(container) is not { } stream) return null;
            if ((uint)index >= (uint)stream.Numbers.Length || stream.Numbers[index] != number) throw Unreadable();
            var data = stream.Data;
            if (data == null)
            {
                var decoded = Decode(stream.Source);
                data = stream.Data = decoded.AsSpan().ToArray();
                Keep(data.Length);
            }
            var offset = (long)stream.First + stream.Offsets[index];
            if (offset < 0 || offset >= data.Length) return null;
            var parser = new Parser(data, (int)offset, data.Length);
            var obj = parser.Object();
            if (obj is Dict)
            {
                parser.SkipWhite();
                if (parser.Keyword("stream"u8)) throw Unreadable(); // streams are forbidden inside object streams
            }
            return obj;
        }

        /// <summary>Decoded object streams are kept while they are few: a document can hold thousands of them.</summary>
        private void Keep(int bytes)
        {
            _objectStreamBytes += bytes;
            if (_objectStreamBytes <= MaxStreamBytes) return;
            foreach (var stream in _objectStreams.Values)
            {
                if (stream != null) stream.Data = null;
            }
            _objectStreamBytes = 0;
        }

        private ObjectStream? ObjectStreamOf(int number)
        {
            if (_objectStreams.TryGetValue(number, out var known)) return known;
            ObjectStream? result = null;
            var prevBlocked = _cycleBlocked;
            _cycleBlocked = false;
            bool blocked;
            try
            {
                // an object stream lies in the file itself, never in another object stream
                if (_xref.TryGetValue(number, out var entry) && entry >= 0 && Load(number) is PdfStream source)
                {
                    if (source.Dict.Get("Type") as string != "ObjStm") throw Unreadable();
                    if (source.Dict.Get("N") is not double n || source.Dict.Get("First") is not double first
                        || n < 0 || first < 0 || n != Math.Truncate(n) || first != Math.Truncate(first))
                        throw Unreadable();
                    var data = Decode(source).AsSpan().ToArray();
                    if (first > data.Length) throw Unreadable();
                    var head = new Parser(data, 0, (int)first);
                    var count = (int)Math.Min(n, data.Length / 2 + 1);
                    if (count < (long)n) throw Unreadable();
                    // the tables stay in memory: a stream of digits deflated a thousandfold must not fill it
                    if ((_objectStreamEntries += count) > MaxObjectStreamEntries) throw TooLarge();
                    var numbers = new List<int>(Math.Min(count, 4096));
                    var offsets = new List<int>(Math.Min(count, 4096));
                    for (var i = 0; i < count; i++)
                    {
                        if ((i & 1023) == 0) Guard.Check();
                        head.SkipWhite();
                        if (!head.Integer(out var objectNumber) || objectNumber <= 0 || objectNumber > MaxObjectNumber) throw Unreadable();
                        head.SkipWhite();
                        if (!head.Integer(out var offset) || offset < 0 || (long)first + offset >= data.Length) throw Unreadable();
                        numbers.Add((int)objectNumber);
                        offsets.Add((int)offset);
                    }
                    result = new ObjectStream(source, (int)first, [.. numbers], [.. offsets]) { Data = data };
                    Keep(data.Length);
                }
                blocked = _cycleBlocked;
            }
            finally { _cycleBlocked = prevBlocked || _cycleBlocked; }
            if (!blocked) _objectStreams[number] = result;
            return result;
        }

        // ---- cross-reference ----

        /// <summary>
        /// Reads the cross-reference sections the way PDFium does, so that both end up with the same object for a
        /// number: tables or cross-reference streams (including mixed /Prev chains). Partial entries from a damaged
        /// table are preserved for <see cref="Rebuild"/>.
        /// </summary>
        private bool ReadXref()
        {
            var tailStart = Math.Max(0, _data.Length - 4096 - 9);
            var at = _data.AsSpan(tailStart).LastIndexOf("startxref"u8);
            if (at < 0) return false;
            var parser = new Parser(_data, tailStart + at + 9, _data.Length);
            parser.SkipWhite();
            if (parser.IsSignedOrDottedNumeric()) throw Unreadable(); // startxref with +/-/. causes parser differential with PDFium
            if (!parser.Integer(out var offset) || offset <= 0) return false;
            if (offset + _base >= _data.Length) return false;
            var probe = new Parser(_data, (int)(offset + _base), _data.Length);
            probe.SkipWhite();
            if (probe.Keyword("xref"u8)) return Tables(offset);
            return Streams(offset);
        }

        private static readonly string[] TrailerKeys = ["Root", "Encrypt", "ID"];

        private void Remember(Dict trailer)
        {
            foreach (var key in TrailerKeys)
            {
                if (!_trailer.ContainsKey(key) && trailer.TryGetValue(key, out var value)) _trailer[key] = value;
            }
        }

        /// <summary>
        /// A chain of cross-reference tables (with optional hybrid /XRefStm or mixed /Prev cross-reference streams), applied from
        /// the oldest to the newest as PDFium does (tried on the bundled build): what a stream says of an object replaces what
        /// was known, also when it says the object is free; a table replaces it only by an object in use; in a section that
        /// has both, the table has the last word; the /XRefStm of the oldest section is not read.
        /// </summary>
        private bool Tables(long offset)
        {
            var sections = new List<(int Pos, Dict Trailer, bool IsStream)>();
            var seen = new HashSet<long>();
            while (offset > 0)
            {
                Guard.Check();
                if (!seen.Add(offset) || seen.Count > 8192 || offset + _base >= _data.Length) return false;
                var pos = (int)(offset + _base);
                if (Table(pos, null) is { } trailer)
                {
                    sections.Add((pos, trailer, false));
                    Remember(trailer);
                    offset = (long)(AsNumber(trailer.Get("Prev")) ?? 0);
                }
                else if (XrefStream(pos, apply: false) is { } streamTrailer)
                {
                    sections.Add((pos, streamTrailer, true));
                    Remember(streamTrailer);
                    var prev = AsNumber(streamTrailer.Get("Prev")) ?? 0;
                    if (prev < 0) return false;
                    offset = (long)prev;
                }
                else return false;
            }
            var entries = new List<(int Number, long Entry, int Generation)>();
            for (var i = sections.Count - 1; i >= 0; i--)
            {
                if (sections[i].IsStream)
                {
                    if (XrefStream(sections[i].Pos, apply: true, replace: true) == null) return false;
                    continue;
                }
                if (i < sections.Count - 1 && AsNumber(sections[i].Trailer.Get("XRefStm")) is > 0 and var hybrid
                    && (hybrid + _base >= _data.Length || XrefStream((int)(hybrid + _base), apply: true, replace: true) == null))
                    return false;
                entries.Clear();
                if (Table(sections[i].Pos, entries) == null) return false;
                foreach (var (number, entry, generation) in entries)
                {
                    // a newer free entry does not hide an older live object in PDFium
                    if (entry == Free)
                    {
                        if (!_xref.ContainsKey(number)) _xref[number] = Free;
                        continue;
                    }
                    if (_xrefGen.TryGetValue(number, out var prevGen) && generation < prevGen) throw Unreadable();
                    _xref[number] = entry == Unusable ? Free : entry;
                    _xrefGen[number] = generation;
                }
                // PDFium checks that the first object of the oldest table is where the table says
                if (i == sections.Count - 1 && !Verified()) return false;
            }
            return sections.Count > 0;
        }

        private bool Verified()
        {
            var lowest = int.MaxValue;
            foreach (var entry in _xref)
            {
                if (entry.Value > 0 && entry.Key < lowest) lowest = entry.Key;
            }
            if (lowest == int.MaxValue) return true;
            var parser = new Parser(_data, (int)Math.Min(_xref[lowest], _data.Length), _data.Length);
            parser.SkipWhite();
            return parser.Integer(out var number) && number == lowest;
        }

        /// <summary>
        /// A cross-reference table: sections of entries that are exactly 20 bytes ("0000000017 00000 n" and an end of
        /// line), then the trailer dictionary. PDFium reads the entries by position, not by what they look like: the
        /// 18th byte says free or not and the offset is whatever digits the entry starts with. So does this.
        /// </summary>
        private Dict? Table(int position, List<(int Number, long Entry, int Generation)>? entries)
        {
            var parser = new Parser(_data, position, _data.Length);
            parser.SkipWhite();
            if (!parser.Keyword("xref"u8)) return null;
            while (true)
            {
                Guard.Check();
                parser.SkipWhite();
                if (parser.IsSignedOrDottedNumeric()) throw Unreadable();   // a number for PDFium
                if (!parser.Integer(out var first)) break;
                if (first >= MaxObjectNumber) return null;
                parser.SkipWhite();
                if (parser.IsSignedOrDottedNumeric()) throw Unreadable();
                if (!parser.Integer(out var count)) count = 0;
                parser.SkipWhite();
                var start = parser.Position;
                if (count > (_data.Length - start) / 20) return null;
                parser.Position = start + (int)count * 20;
                if (entries == null) continue;
                for (var i = 0; i < count; i++)
                {
                    if ((i & 1023) == 1023) Guard.Check();
                    var entry = start + i * 20;
                    var number = first + i;
                    if (number > MaxObjectNumber) break;
                    if (_data[entry + 17] == 'f')
                    {
                        entries.Add(((int)number, Free, 0));
                        continue;
                    }
                    long offset = 0;
                    var digits = 0;
                    for (; digits < 20 && IsDigit(_data[entry + digits]); digits++) offset = offset * 10 + (_data[entry + digits] - '0');
                    if (offset == 0 && digits < 10) return null;
                    // an offset of nothing, or outside the file: the object cannot be loaded, and hides an older one
                    entries.Add(((int)number, offset > 0 && offset + _base < _data.Length ? offset + _base : Unusable, (int)Number(_data, entry + 11, entry + 16)));
                }
            }
            parser.SkipWhite();
            return parser.Keyword("trailer"u8) ? parser.Object() as Dict : null;
        }

        /// <summary>A chain of cross-reference streams, from the newest to the oldest (or mixed into a table).</summary>
        private bool Streams(long offset)
        {
            var seen = new HashSet<long>();
            var free = new List<int>();   // free in a table: an older section may still have the object
            while (true)
            {
                Guard.Check();
                if (offset + _base >= _data.Length || !seen.Add(offset) || seen.Count > 8192) return false;
                var pos = (int)(offset + _base);
                Dict? trailer = XrefStream(pos, apply: true);
                if (trailer == null)
                {
                    // handle mixed stream -> table /Prev chain
                    var entries = new List<(int Number, long Entry, int Generation)>();
                    trailer = Table(pos, entries);
                    if (trailer == null) return false;
                    foreach (var (number, entry, generation) in entries)
                    {
                        if (_xref.ContainsKey(number)) continue;
                        if (entry == Free)
                        {
                            free.Add(number);
                            continue;
                        }
                        _xref[number] = entry == Unusable ? Free : entry;
                        _xrefGen[number] = generation;
                    }
                }
                Remember(trailer);
                var previous = AsNumber(trailer.Get("Prev")) ?? 0;
                if (previous < 0) return false;
                if (previous == 0) break;
                offset = (long)previous;
            }
            foreach (var number in free)
            {
                if (!_xref.ContainsKey(number)) _xref[number] = Free;
            }
            return true;
        }

        /// <summary>
        /// A cross-reference stream: binary entries of the widths in /W; its dictionary is the trailer.
        /// Rejects malformed /Index arrays and >32-bit offsets. An entry given twice counts as the last says.
        /// With <paramref name="replace"/> the entries replace those known (an older section); otherwise the known ones stay (a newer one).
        /// </summary>
        private Dict? XrefStream(int position, bool apply = true, bool replace = false)
        {
            var parser = new Parser(_data, position, _data.Length);
            parser.SkipWhite();
            if (!parser.HeaderNumber(out var number, out var odd)) return null;
            parser.SkipWhite();
            if (!parser.HeaderNumber(out var generation, out var oddGeneration)) return null;
            parser.SkipWhite();
            if (!parser.Keyword("obj"u8)) return null;
            if (odd || oddGeneration || generation > 65535) throw Unreadable();
            if (parser.Object() is not Dict dict) return null;
            parser.SkipWhite();
            if (!parser.Keyword("stream"u8)) return null;
            if (Resolve(dict.Get("W")) is not List<object?> { Count: >= 3 } widths) return null;
            // a row is as long as all widths together, also those past the three that mean something
            if (widths.Count > 16) throw Unreadable();
            var w = new int[widths.Count];
            for (var i = 0; i < w.Length; i++)
            {
                if (widths[i] is not double width || width < 0) return null;
                if (width > 8 || width != Math.Truncate(width)) throw Unreadable();   // PDFium reads those too
                w[i] = (int)width;
            }
            var length = w.Sum();
            if (length == 0) return null;
            if (!apply) return dict;
            var stream = Stream(dict, (int)Math.Min(number, int.MaxValue), (int)generation, parser.Position);
            var data = Decode(stream, encrypted: false);
            var ranges = new List<long>();
            if (dict.ContainsKey("Index"))
            {
                if (Resolve(dict.Get("Index")) is not List<object?> index || index.Count == 0 || (index.Count & 1) != 0) throw Unreadable();
                foreach (var value in index)
                {
                    if (value is not double d || d < 0 || d != Math.Truncate(d) || d > MaxObjectNumber) throw Unreadable();
                    ranges.Add((long)d);
                }
            }
            else
            {
                ranges.Add(0);
                ranges.Add(AsNumber(dict.Get("Size")) is { } size && size > 0 ? (long)size : 0);
            }
            var bytes = data.Array!;
            var at = data.Offset;
            var end = data.Offset + data.Count;
            var pending = new List<(int Number, long Entry)>();
            for (var range = 0; range + 1 < ranges.Count; range += 2)
            {
                // a range with more rows than there is data is passed over whole, and takes none of the data
                if (ranges[range + 1] > (end - at) / length) continue;
                for (long i = 0; i < ranges[range + 1]; i++, at += length)
                {
                    if ((i & 1023) == 1023) Guard.Check();
                    var objectNumber = ranges[range] + i;
                    if (objectNumber <= 0 || objectNumber > MaxObjectNumber) continue;
                    var type = w[0] == 0 ? 1 : Field(bytes, at, w[0]);
                    var second = Field(bytes, at + w[0], w[1]);
                    var third = Field(bytes, at + w[0] + w[1], w[2]);
                    // PDFium keeps the low 32 bits of a field; the types past 2 mean nothing
                    if (type > 2 || second > uint.MaxValue || third > uint.MaxValue) throw Unreadable();
                    if (type == 1)
                    {
                        if (second > int.MaxValue) throw Unreadable();
                        pending.Add(((int)objectNumber, second > 0 && second + _base < _data.Length ? second + _base : Free));
                    }
                    else if (type == 2 && second > 0 && second <= MaxObjectNumber) pending.Add(((int)objectNumber, -2 - (second << 32 | (third & 0x7FFFFFFF))));
                    else if (type == 0) pending.Add(((int)objectNumber, Free));
                }
            }
            var own = replace ? null : new HashSet<int>();
            foreach (var (objNum, entry) in pending)
            {
                if (own != null && _xref.ContainsKey(objNum) && !own.Contains(objNum)) continue;
                own?.Add(objNum);
                _xref[objNum] = entry;
            }
            return dict;
        }

        private static long Field(byte[] data, int at, int width)
        {
            long value = 0;
            for (var i = 0; i < width; i++) value = value << 8 | data[at + i];
            return value & long.MaxValue;
        }

        /// <summary>The objects that a look through the file finds: where the last of each number stands.</summary>
        private sealed class Found
        {
            public readonly Dictionary<int, int> Offsets = [], Generations = [];
            public readonly List<int> Containers = [];
            public readonly Dict Trailer = [];

            public void Add(int number, int generation, int offset, object? value)
            {
                if (number <= 0 || number > MaxObjectNumber || (Generations.TryGetValue(number, out var known) && known > generation)) return;
                Offsets[number] = offset;
                Generations[number] = generation;
                if (value is not PdfStream stream) return;
                var type = stream.Dict.Get("Type") as string;
                if (type == "XRef") Merge(stream.Dict);
                else if (type == "ObjStm") Containers.Add(number);
            }

            public void Merge(Dict trailer)
            {
                foreach (var key in TrailerKeys)
                {
                    if (trailer.TryGetValue(key, out var value) && value != null) Trailer[key] = value;
                }
            }

            public bool Same(Found other) =>
                Offsets.Count == other.Offsets.Count && Offsets.All(entry => other.Offsets.TryGetValue(entry.Key, out var offset) && offset == entry.Value)
                && TrailerKeys.All(key => Trailer.Get(key) is var mine && other.Trailer.Get(key) is var theirs
                    && (mine is Ref a ? theirs is Ref b && a.Number == b.Number : (mine == null) == (theirs == null)));
        }

        /// <summary>
        /// The object table from the file itself, when the cross-reference table cannot be used: every "number
        /// generation obj" is an object and the last of a number stands, the objects of object streams are added, and
        /// the trailers and cross-reference streams met on the way say where the catalogue is.
        /// </summary>
        /// <remarks>
        /// PDFium has done this in two ways over the years, and a file can be made (or damaged) so that they find
        /// different objects: reading word by word, where what stands in a string or a comment is not seen and an
        /// object whose end is damaged hides what follows it, and looking at the bytes, where every "obj" outside
        /// the data of a stream counts. When the two differ, or an object exists both on its own and inside an
        /// object stream, <see cref="Check"/> measures the pages in each reading.
        /// </remarks>
        private void Rebuild()
        {
            _rebuilt = true;
            _crypt = null;
            // PDFium lays what it finds over what it had read of the damaged table: an object or a trailer entry that
            // the look through the file does not come across stays as the table had it
            var before = new Dictionary<int, long>(_xref);
            _xref.Clear();
            _objects.Clear();
            _objectStreams.Clear();
            var found = _reading.ByBytes ? FindByBytes() : FindByWords();
            if (!_reading.ByBytes && !_reading.DirectWins && !found.Same(FindByBytes())) _reading.ScanDiffers = true;
            foreach (var entry in before) _xref[entry.Key] = entry.Value;
            foreach (var entry in found.Offsets) _xref[entry.Key] = entry.Value;
            foreach (var entry in found.Trailer) _trailer[entry.Key] = entry.Value;
            if (found.Offsets.Count == 0) throw Unreadable();
            Encryption();
            // The objects inside object streams. PDFium takes such an object over one that stands on its own in the
            // file (unless that one has a generation), wherever the two are.
            var containers = new HashSet<int>(found.Containers);
            foreach (var container in found.Containers)
            {
                Guard.Check();
                if (!(_xref.TryGetValue(container, out var where) && where >= 0) || ObjectStreamOf(container) is not { } stream) continue;
                for (var i = 0; i < stream.Numbers.Length; i++)
                {
                    var number = stream.Numbers[i];
                    if (number <= 0 || number > MaxObjectNumber || containers.Contains(number)) continue;
                    if (_xref.TryGetValue(number, out var entry) && entry >= 0)
                    {
                        _reading.Conflicts = true;
                        if (_reading.DirectWins || (found.Generations.TryGetValue(number, out var generation) && generation > 0)) continue;
                    }
                    _xref[number] = -2 - ((long)container << 32 | (uint)i);
                    _objects.Remove(number);
                }
            }
        }

        /// <summary>Word by word, as PDFium's parser reads: strings, names and comments are passed over, and so is each object found.</summary>
        private Found FindByWords()
        {
            var found = new Found();
            var data = _data;
            // the last two numbers read, and where the first of them stands
            long first = -1, second = -1;
            int firstAt = 0, secondAt = 0, words = 0;
            bool firstSpecial = false, secondSpecial = false;
            for (var position = _base; ;)
            {
                if ((++words & 1023) == 0) Guard.Check();
                while (position < data.Length && Class[data[position]] == White) position++;
                if (position >= data.Length) break;
                var b = data[position];
                if (b == '%')
                {
                    while (position < data.Length && data[position] is not (10 or 13)) position++;
                    continue;
                }
                var word = position;
                if (Class[b] == Delimiter)
                {
                    var twice = position + 1 < data.Length && data[position + 1] == b;
                    if (b == '(') SkipLiteral(data, ref position, data.Length);
                    else if (b == '<' && !twice) SkipHex(data, ref position, data.Length);
                    else if (b == '/')
                    {
                        position++;
                        while (position < data.Length && Class[data[position]] == Regular) position++;
                    }
                    else position += b is (byte)'<' or (byte)'>' && twice ? 2 : 1;
                    first = second = -1;
                    continue;
                }
                var numeric = true;
                var hasSignOrDot = false;
                for (; position < data.Length && Class[data[position]] == Regular; position++)
                {
                    var ch = data[position];
                    numeric &= IsNumeric(ch);
                    if (ch is (byte)'+' or (byte)'-' or (byte)'.') hasSignOrDot = true;
                }
                if (numeric)
                {
                    (first, firstAt, firstSpecial) = (second, secondAt, secondSpecial);
                    (second, secondAt, secondSpecial) = ((long)Math.Min(Math.Abs(Number(data, word, position)), int.MaxValue), word, hasSignOrDot);
                    continue;
                }
                var text = data.AsSpan(word, position - word);
                if (text.SequenceEqual("trailer"u8))
                {
                    var parser = new Parser(data, position, data.Length);
                    if (parser.Object() is Dict trailer) found.Merge(trailer);
                    position = Math.Max(position, parser.Position);
                }
                else if (text.SequenceEqual("obj"u8) && first >= 0 && second >= 0)
                {
                    if (firstSpecial || secondSpecial) throw Unreadable(); // signed/dotted object header differential with PDFium
                    var value = Indirect((int)first, firstAt, out var end);
                    position = Math.Max(position, end);
                    found.Add((int)first, (int)second, firstAt, value);
                }
                first = second = -1;
                firstSpecial = secondSpecial = false;
            }
            return found;
        }

        /// <summary>Byte by byte: every "number generation obj" outside the data of a stream.</summary>
        private Found FindByBytes()
        {
            var found = new Found();
            var data = _data.AsSpan();
            int from = _base, nextObject = -2, nextTrailer = -2, seen = 0;
            long scannedBytes = 0;
            var maxScannedBytes = Math.Max((long)_data.Length * 8, 8L << 20);
            while (true)
            {
                if ((++seen & 31) == 0) Guard.Check();
                if (nextObject != -1 && nextObject < from) nextObject = IndexOf(data, "obj"u8, from);
                if (nextTrailer != -1 && nextTrailer < from) nextTrailer = IndexOf(data, "trailer"u8, from);
                if (nextObject < 0 && nextTrailer < 0) break;
                if (nextTrailer >= 0 && (nextObject < 0 || nextTrailer < nextObject))
                {
                    from = nextTrailer + 7;
                    var trailerParser = new Parser(_data, from, _data.Length);
                    if (trailerParser.Object() is Dict trailer) found.Merge(trailer);
                    scannedBytes += Math.Max(trailerParser.Furthest, trailerParser.Position) - from;
                    if (scannedBytes > maxScannedBytes) throw TooMuch();
                    continue;
                }
                var at = nextObject;
                from = at + 3;
                if (from < data.Length && Class[data[from]] == Regular) continue;
                // backwards: the generation and the number before the keyword
                var i = at - 1;
                while (i >= 0 && Class[data[i]] == White) i--;
                var generationEnd = i;
                while (i >= 0 && IsDigit(data[i])) i--;
                if (i == generationEnd || i < 0 || Class[data[i]] != White) continue;
                var generationStart = i + 1;
                while (i >= 0 && Class[data[i]] == White) i--;
                var numberEnd = i;
                while (i >= 0 && IsDigit(data[i])) i--;
                if (i == numberEnd || numberEnd - i > 9 || generationEnd - generationStart > 8) continue;   // whatever stands before the number
                var number = (int)Number(_data, i + 1, numberEnd + 1);
                var parsedBefore = _bytesParsed;
                var value = Indirect(number, i + 1, out var objEnd);
                scannedBytes += Math.Max(Math.Max(0, objEnd - (i + 1)), _bytesParsed - parsedBefore);
                if (scannedBytes > maxScannedBytes) throw TooMuch();
                found.Add(number, (int)Number(_data, generationStart, generationEnd + 1), i + 1, value);
                // what lies inside a stream is data, whatever it looks like
                if (value is PdfStream stream) from = Math.Max(from, stream.Start + stream.Length);
            }
            return found;
        }

        private static int IndexOf(ReadOnlySpan<byte> data, ReadOnlySpan<byte> word, int from)
        {
            var at = from >= data.Length ? -1 : data.Slice(from).IndexOf(word);
            return at < 0 ? -1 : at + from;
        }

        /// <summary>The catalogue of a file whose trailer is gone: the last object that says it is one.</summary>
        private Dict? Catalog()
        {
            Dict? catalog = null;
            var best = -1;
            var checkedObjects = 0;
            foreach (var number in _xref.Keys.ToArray())
            {
                if ((++checkedObjects & 255) == 0) Guard.Check();
                if (number > best && AsDict(Load(number)) is { } dict && dict.Get("Type") as string == "Catalog" && dict.ContainsKey("Pages"))
                {
                    catalog = dict;
                    best = number;
                }
            }
            return catalog;
        }

        // ---- encryption ----

        private sealed class Crypt(byte[] key, int method, bool encryptMetadata)
        {
            public readonly byte[] Key = key;
            /// <summary>0 none, 1 RC4, 2 AES-128 (AESV2), 3 AES-256 (AESV3).</summary>
            public readonly int Method = method;
            public readonly bool EncryptMetadata = encryptMetadata;
            /// <summary>The metadata stream, when it is left unencrypted.</summary>
            public int Plain = -1;
        }

        private static UnsupportedFormatException Protected() => new("The PDF is protected by a password.");

        private static readonly byte[] Padding =
        [
            0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
            0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
        ];

        /// <summary>
        /// The Standard security handler with the empty user password, which is what PDFium opens without asking.
        /// Any other protection is refused here: PDFium could not open the file either.
        /// </summary>
        private void Encryption()
        {
            _crypt = null;
            var rawEncryptRef = _trailer.Get("Encrypt");
            if (rawEncryptRef is Ref encRef && _xref.TryGetValue(encRef.Number, out var encEntry) && encEntry < Free)
                throw Unreadable(); // /Encrypt cannot live inside an object stream
            var encryptObj = Resolve(rawEncryptRef);
            if (encryptObj is PdfStream) throw Unreadable(); // /Encrypt as a stream causes a parser differential with PDFium
            if (encryptObj is not Dict encrypt) return;
            RefuseStreams(encrypt);
            RefuseStreams(Resolve(_trailer.Get("ID")));
            if (AsName(encrypt.Get("Filter")) != "Standard") throw Protected();
            var version = (int)(AsNumber(encrypt.Get("V")) ?? 0);
            var revision = (int)(AsNumber(encrypt.Get("R")) ?? 0);
            var o = Resolve(encrypt.Get("O")) as byte[] ?? [];
            var u = Resolve(encrypt.Get("U")) as byte[] ?? [];
            var permissions = unchecked((uint)(long)(AsNumber(encrypt.Get("P")) ?? 0));
            var rawMeta = encrypt.Get("EncryptMetadata");
            if (rawMeta is Ref) throw Unreadable(); // indirect /EncryptMetadata causes a differential with PDFium
            var encryptMetadata = rawMeta as bool? ?? true;
            var id = Resolve(_trailer.Get("ID")) is List<object?> { Count: > 0 } ids ? Resolve(ids[0]) as byte[] ?? [] : [];

            // what the streams are encrypted with
            var method = 1;
            var bits = (int)(AsNumber(encrypt.Get("Length")) ?? 40);
            if (version >= 4)
            {
                var stmFVal = Resolve(encrypt.Get("StmF"));
                if (stmFVal is not (null or string)) throw Unreadable(); // anything but a name causes a differential with PDFium
                var filter = stmFVal as string ?? "Identity";
                var filters = AsDict(encrypt.Get("CF"));
                if (filter == "Identity") method = 0;
                else if (filters != null && AsDict(filters.Get(filter)) is { } crypt)
                {
                    var cfmVal = Resolve(crypt.Get("CFM"));
                    if (cfmVal is byte[]) throw Unreadable();
                    method = (cfmVal as string) switch { "V2" => 1, "AESV2" => 2, "AESV3" => 3, _ => throw Unreadable() };
                    var own = (int)(AsNumber(crypt.Get("Length")) ?? 0);
                    if (version == 4) bits = own != 0 ? own : (int)(AsNumber(encrypt.Get("Length")) ?? 128);
                }
                else throw Protected();
            }
            if (bits is > 0 and < 40) bits *= 8;
            var keyLength = Math.Min(Math.Max(bits / 8, 5), 16);

            byte[]? key;
            if (revision is >= 2 and <= 4)
            {
                if (version is < 1 or > 4 || method == 3) throw Unreadable();
                key = UserKey([], o, u, permissions, id, revision, keyLength, encryptMetadata);
                // no user password that opens it: the owner password may be the empty one
                if (key == null && o.Length >= 32) key = UserKey(OwnerToUser(o, revision, keyLength), o, u, permissions, id, revision, keyLength, encryptMetadata);
            }
            else if (revision is 5 or 6)
            {
                if (version != 5 || (method != 0 && method != 3)) throw Unreadable();
                // PDFium takes the length of the key from here, whatever the cipher: anything but 256 bits is another cipher
                if (encrypt.ContainsKey("Length") && AsNumber(encrypt.Get("Length")) is not (32 or 256)) throw Unreadable();
                var ue = Resolve(encrypt.Get("UE")) as byte[] ?? [];
                var oe = Resolve(encrypt.Get("OE")) as byte[] ?? [];
                if (u.Length < 48 || o.Length < 48) throw Protected();
                key = null;
                if (ue.Length >= 32 && Hash(revision, [], u.AsSpan(32, 8), default).AsSpan().SequenceEqual(u.AsSpan(0, 32)))
                    key = AesCbc(Hash(revision, [], u.AsSpan(40, 8), default), new byte[16], ue, 0, 32, decrypt: true);
                else if (oe.Length >= 32 && Hash(revision, [], o.AsSpan(32, 8), u.AsSpan(0, 48)).AsSpan().SequenceEqual(o.AsSpan(0, 32)))
                    key = AesCbc(Hash(revision, [], o.AsSpan(40, 8), u.AsSpan(0, 48)), new byte[16], oe, 0, 32, decrypt: true);
                if (key != null && method == 3 && key.Length != 32) throw Unreadable();
            }
            else throw Protected();
            if (key == null) throw Protected();
            _crypt = new Crypt(key, method, encryptMetadata);
            // discard anything loaded before the encryption key was established
            _objects.Clear();
            _objectStreams.Clear();
            _decoded.Clear();
            _decodedBytes = 0;
        }

        /// <summary>
        /// Refuses a stream among the values the key is made from. PDFium keeps what it loads here, before there is a key, and
        /// so would later run that stream as it stands in the file, not decrypted.
        /// </summary>
        private void RefuseStreams(object? value, int depth = 0)
        {
            if (depth > 8) throw Unreadable();
            var parts = value switch { Dict dict => dict.Values, List<object?> list => list, _ => (IEnumerable<object?>)[] };
            foreach (var part in parts)
            {
                var resolved = Resolve(part);
                if (resolved is PdfStream) throw Unreadable();
                RefuseStreams(resolved, depth + 1);
            }
        }

        /// <summary>The file key of revisions 2 to 4 for a user password, or null when that is not the password.</summary>
        private static byte[]? UserKey(byte[] password, byte[] o, byte[] u, uint permissions, byte[] id, int revision, int keyLength, bool encryptMetadata)
        {
            using var md5 = MD5.Create();
            var input = new List<byte>();
            input.AddRange(Padded(password));
            input.AddRange(o);
            for (var i = 0; i < 4; i++) input.Add((byte)(permissions >> (8 * i)));
            input.AddRange(id);
            if (revision >= 4 && !encryptMetadata) input.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
            var digest = md5.ComputeHash(input.ToArray());
            if (revision >= 3)
            {
                for (var i = 0; i < 50; i++) digest = md5.ComputeHash(digest, 0, keyLength);
            }
            var key = digest.AsSpan(0, keyLength).ToArray();
            // a damaged /U is compared as far as PDFium compares it: all 32 bytes in revision 2, the first 16 after
            if (u.Length < (revision == 2 ? 32 : 16)) return null;
            if (revision == 2) return Rc4(key, Padding).AsSpan().SequenceEqual(u.AsSpan(0, 32)) ? key : null;
            var check = md5.ComputeHash([.. Padding, .. id]);
            for (var round = 0; round < 20; round++)
            {
                var roundKey = new byte[key.Length];
                for (var i = 0; i < key.Length; i++) roundKey[i] = (byte)(key[i] ^ round);
                check = Rc4(roundKey, check);
            }
            return check.AsSpan(0, 16).SequenceEqual(u.AsSpan(0, 16)) ? key : null;
        }

        /// <summary>The user password that /O holds, taken out with the empty owner password.</summary>
        private static byte[] OwnerToUser(byte[] o, int revision, int keyLength)
        {
            using var md5 = MD5.Create();
            var digest = md5.ComputeHash(Padding);
            if (revision >= 3)
            {
                for (var i = 0; i < 50; i++) digest = md5.ComputeHash(digest);
            }
            var key = digest.AsSpan(0, keyLength).ToArray();
            var user = o.AsSpan(0, 32).ToArray();
            if (revision == 2) user = Rc4(key, user);
            else
            {
                for (var round = 19; round >= 0; round--)
                {
                    var roundKey = new byte[key.Length];
                    for (var i = 0; i < key.Length; i++) roundKey[i] = (byte)(key[i] ^ round);
                    user = Rc4(roundKey, user);
                }
            }
            // the password is what stands before the padding
            var length = 32;
            while (length > 0 && user[length - 1] == Padding[length - 1]) length--;
            return user.AsSpan(0, length).ToArray();
        }

        private static byte[] Padded(byte[] password)
        {
            var padded = new byte[32];
            var length = Math.Min(password.Length, 32);
            Array.Copy(password, padded, length);
            Array.Copy(Padding, 0, padded, length, 32 - length);
            return padded;
        }

        /// <summary>The password hash of revision 5 (SHA-256) and 6 (ISO 32000-2, algorithm 2.B).</summary>
        private static byte[] Hash(int revision, byte[] password, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> user)
        {
            using var sha256 = SHA256.Create();
            var k = sha256.ComputeHash([.. password, .. salt, .. user]);
            if (revision < 6) return k;
            using var sha384 = SHA384.Create();
            using var sha512 = SHA512.Create();
            var extra = user.ToArray();
            for (var round = 0; ; round++)
            {
                var once = new byte[password.Length + k.Length + extra.Length];
                password.CopyTo(once, 0);
                k.CopyTo(once, password.Length);
                extra.CopyTo(once, password.Length + k.Length);
                var k1 = new byte[once.Length * 64];
                for (var i = 0; i < 64; i++) once.CopyTo(k1, i * once.Length);
                var e = AesCbc(k.AsSpan(0, 16).ToArray(), k.AsSpan(16, 16).ToArray(), k1, 0, k1.Length, decrypt: false);
                var sum = 0;
                for (var i = 0; i < 16; i++) sum += e[i];
                k = (sum % 3) switch { 0 => sha256.ComputeHash(e), 1 => sha384.ComputeHash(e), _ => sha512.ComputeHash(e) };
                if (round >= 63 && e[e.Length - 1] <= round - 31) break;
            }
            return k.AsSpan(0, 32).ToArray();
        }

        private static byte[] AesCbc(byte[] key, byte[] iv, byte[] data, int offset, int count, bool decrypt)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            using var transform = decrypt ? aes.CreateDecryptor(key, iv) : aes.CreateEncryptor(key, iv);
            return transform.TransformFinalBlock(data, offset, count);
        }

        private static byte[] Rc4(byte[] key, ReadOnlySpan<byte> data)
        {
            var s = new byte[256];
            for (var i = 0; i < 256; i++) s[i] = (byte)i;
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

        private byte[] Decrypt(PdfStream stream, Crypt crypt)
        {
            var data = _data.AsSpan(stream.Start, stream.Length);
            var key = crypt.Key;
            if (crypt.Method != 3)
            {
                // the key of one object: the file key, the object's number and generation, and for AES four more bytes
                using var md5 = MD5.Create();
                var n = stream.Number;
                var g = stream.Generation;
                var salt = crypt.Method == 2 ? "sAlT"u8 : default;
                byte[] input = [.. key, (byte)n, (byte)(n >> 8), (byte)(n >> 16), (byte)g, (byte)(g >> 8), .. salt];
                key = md5.ComputeHash(input).AsSpan(0, Math.Min(key.Length + 5, 16)).ToArray();
            }
            if (crypt.Method == 1) return Rc4(key, data);
            // AES in CBC mode: the first block is the initialisation vector. Padding is taken off as PDFium does it, not as
            // PKCS#7 has it: only when the data ends with a block, by its last byte alone, and from 16 on the block goes
            var blocks = (data.Length - 16) / 16 * 16;
            if (blocks <= 0) return [];
            var plain = AesCbc(key, data.Slice(0, 16).ToArray(), _data, stream.Start + 16, blocks, decrypt: true);
            if ((data.Length - 16) % 16 == 0)
            {
                return plain.AsSpan(0, plain.Length - Math.Min((int)plain[plain.Length - 1], 16)).ToArray();
            }
            return plain;
        }

        // ---- filters ----

        /// <summary>A new page starts: what may be read is counted for each page, a document can have thousands.</summary>
        public void NextPage() => _readBytes = 0;

        /// <summary>Counts bytes handed out for reading: the time a page may take is bounded by them.</summary>
        public void Charge(long bytes)
        {
            _readBytes += bytes;
            if (_readBytes > MaxReadBytes) throw TooLarge();
            Guard.Check();
        }

        /// <summary>What the filters of a stream read and wrote on the way to its data: PDFium runs them each time it draws a form.</summary>
        public long Effort(PdfStream stream) => _effort.TryGetValue(stream, out var bytes) ? bytes : 0;

        private readonly Dictionary<PdfStream, long> _effort = new(ReferenceEqualityComparer.Instance);

        /// <summary>The decoded data of a content stream; small ones are remembered, a form is often drawn many times.</summary>
        public ArraySegment<byte> Content(PdfStream stream)
        {
            if (_decoded.TryGetValue(stream, out var known))
            {
                Charge(known.Count);
                return known;
            }
            var data = Decode(stream);
            if (data.Count <= 1 << 20)
            {
                if (data.Array != null && data.Array.Length > Math.Max(data.Count * 2, 4096))
                    data = new ArraySegment<byte>(data.AsSpan().ToArray());
                var retained = data.Array?.Length ?? data.Count;
                if (_decodedBytes + retained > 32 << 20)
                {
                    _decoded.Clear();
                    _decodedBytes = 0;
                }
                _decoded[stream] = data;
                _decodedBytes += retained;
            }
            return data;
        }

        /// <summary>
        /// The data of a stream with its filters undone, as PDFium hands it to its content parser.
        /// Fails closed on ambiguous /Filter or /DecodeParms combinations where pre-flight and PDFium could disagree.
        /// </summary>
        public ArraySegment<byte> Decode(PdfStream stream, bool encrypted = true)
        {
            var raw = new ArraySegment<byte>(_data, stream.Start, stream.Length);
            // the metadata, left unencrypted, used as content as well
            if (encrypted && _crypt is { Plain: >= 0 } plain && stream.Number == plain.Plain) throw Unreadable();
            if (encrypted && _crypt is { Method: not 0 } crypt)
                raw = new ArraySegment<byte>(Decrypt(stream, crypt));
            var data = raw;
            long effort = raw.Count;
            var filter = Resolve(stream.Dict.Get("Filter"));
            var parameters = Resolve(stream.Dict.Get("DecodeParms"));
            if (filter is string single) Apply(single, AsDict(parameters), ref data);
            else if (filter is List<object?> filters)
            {
                if (filters.Count > 32) throw TooMuch();
                if (parameters is Dict) throw Unreadable(); // dict /DecodeParms on array /Filter causes differential with PDFium
                var each = parameters as List<object?>;
                for (var i = 0; i < filters.Count; i++)
                {
                    var name = AsName(filters[i]) ?? throw Unreadable();
                    var own = each != null && i < each.Count ? AsDict(each[i]) : null;
                    var applied = Apply(name, own, ref data);
                    effort += data.Count;
                    if (applied) continue;
                    // PDFium refuses the whole list when a filter it does not know is not the last, and reads the data as it is
                    if (i < filters.Count - 1) throw Unreadable();
                }
            }
            _effort[stream] = effort;
            if (data.Count == 0) data = raw;
            Charge(data.Count);
            return data;
        }

        private bool Apply(string? filter, Dict? parameters, ref ArraySegment<byte> data)
        {
            Guard.Check();
            switch (filter)
            {
                case "FlateDecode" or "Fl":
                    data = Predicted(Inflate(data), parameters);
                    return true;
                case "LZWDecode" or "LZW":
                    var earlyChange = true;
                    if (parameters != null && parameters.ContainsKey("EarlyChange"))
                    {
                        var ecVal = Resolve(parameters.Get("EarlyChange"));   // null counts as 0 in PDFium, not as absent
                        if (ecVal is not double ecNum || ecNum is not (0 or 1)) throw Unreadable();
                        earlyChange = ecNum != 0;
                    }
                    data = Predicted(Lzw(data, earlyChange), parameters);
                    return true;
                case "ASCII85Decode" or "A85":
                    data = Ascii85(data);
                    return true;
                case "ASCIIHexDecode" or "AHx":
                    data = AsciiHex(data);
                    return true;
                case "RunLengthDecode" or "RL":
                    data = RunLength(data);
                    return true;
                case "Crypt":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Output of a decoder, refused once it passes <see cref="MaxStreamBytes"/>: a small stream can inflate to gigabytes.</summary>
        private sealed class Sink(int capacity)
        {
            private byte[] _buffer = new byte[Math.Max(Math.Min(capacity, 1 << 20), 256)];
            public int Length;

            public byte[] Buffer => _buffer;

            public void Reserve(int more)
            {
                if (Length + (long)more > MaxStreamBytes) throw TooLarge();
                if (Length + more > _buffer.Length) Array.Resize(ref _buffer, (int)Math.Min(Math.Max(_buffer.Length * 2L, Length + more), MaxStreamBytes));
            }

            public void Add(byte value)
            {
                if (Length == _buffer.Length) Reserve(1);
                _buffer[Length++] = value;
            }

            public ArraySegment<byte> Segment => new(_buffer, 0, Length);
        }

        private ArraySegment<byte> Inflate(ArraySegment<byte> input)
        {
            // zlib's two-byte header, which DeflateStream does not read; zlib (and so PDFium) decodes nothing without a valid one
            if (input.Count < 2) return default;
            int cmf = input.Array![input.Offset], flags = input.Array[input.Offset + 1];
            if ((cmf & 0x0F) != 8 || cmf >> 4 > 7 || (cmf << 8 | flags) % 31 != 0 || (flags & 0x20) != 0) return default;
            var sink = new Sink(input.Count * 4);
            var failedAt = Pump(input, sink, int.MaxValue);
            if (failedAt >= 0)
            {
                HadDamagedDeflate = true;
                // Damaged data: trickle-decode so any bomb before the damage still surfaces as ResourceLimitExceededException;
                // if no limit is hit, Scan.Pages fails closed because DeflateStream may lose symbols in the last byte before damage.
                sink.Length = 0;
                Pump(input, sink, Math.Max(0, failedAt - (1 << 16)));
            }
            return sink.Segment;
        }

        /// <summary>
        /// Inflates into the sink; the compressed bytes from <paramref name="slowFrom"/> on are fed one at a time.
        /// Returns -1, or how much of the input had been taken when the data turned out to be damaged.
        /// </summary>
        private static int Pump(ArraySegment<byte> input, Sink sink, int slowFrom)
        {
            using var source = new Trickle(new MemoryStream(input.Array!, input.Offset + 2, input.Count - 2, false), slowFrom);
            using var inflater = new DeflateStream(source, CompressionMode.Decompress);
            try
            {
                while (true)
                {
                    Guard.Check();
                    if (sink.Length == sink.Buffer.Length) sink.Reserve(1);
                    var read = inflater.Read(sink.Buffer, sink.Length, sink.Buffer.Length - sink.Length);
                    if (read <= 0) return -1;
                    sink.Length += read;
                }
            }
            catch (InvalidDataException) { return (int)source.Position; }
        }

        /// <summary>A stream that hands out its bytes one by one from a position on.</summary>
        private sealed class Trickle(MemoryStream inner, int slowFrom) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count) =>
                inner.Read(buffer, offset, inner.Position < slowFrom ? (int)Math.Min(count, slowFrom - inner.Position) : Math.Min(count, 1));

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>Undoes the PNG (10 to 15) or TIFF (2) predictor that /DecodeParms names; rejects invalid parameters.</summary>
        private ArraySegment<byte> Predicted(ArraySegment<byte> input, Dict? parameters)
        {
            if (parameters == null || input.Count == 0) return input;
            var predictor = 1;
            if (parameters.ContainsKey("Predictor"))
            {
                if (AsNumber(parameters.Get("Predictor")) is not { } predNum || predNum != Math.Truncate(predNum)) throw Unreadable();
                predictor = (int)predNum;
            }
            if (predictor is not ((>= 0 and <= 2) or (>= 10 and <= 15))) throw Unreadable();

            long IntParam(string key, long fallback, long min, long max)
            {
                if (!parameters.ContainsKey(key)) return fallback;
                if (AsNumber(parameters.Get(key)) is not { } d || d != Math.Truncate(d) || d < min || d > max) throw Unreadable();
                return (long)d;
            }
            // PDFium checks these also without a predictor, and reads the data undecoded when it does not like them
            if (predictor is 0 or 1)
            {
                var size = (double)IntParam("Colors", 1, 0, int.MaxValue) * IntParam("BitsPerComponent", 8, 0, int.MaxValue) * IntParam("Columns", 1, 0, int.MaxValue);
                if (size > int.MaxValue - 7) throw Unreadable();
                return input;
            }
            var colours = IntParam("Colors", 1, 1, 1 << 16);
            var bits = IntParam("BitsPerComponent", 8, 1, 16);
            if (bits is not (1 or 2 or 4 or 8 or 16)) throw Unreadable();
            var columns = IntParam("Columns", 1, 1, 1 << 28);
            var rowBits = (double)colours * bits * columns;
            if (rowBits > (double)MaxStreamBytes * 8) throw TooLarge();
            var rowBytes = (colours * bits * columns + 7) / 8;
            if (rowBytes > MaxStreamBytes) throw TooLarge();
            var row = (int)rowBytes;
            var pixel = (int)Math.Max(1, (colours * bits + 7) / 8);
            var data = input.Array!;
            if (predictor == 2)
            {
                if (bits != 8) throw Unreadable();
                var output = input.AsSpan().ToArray();
                for (var start = 0; start < output.Length; start += row)
                {
                    Guard.Check();
                    for (int i = start + pixel, end = Math.Min(start + row, output.Length); i < end; i++) output[i] += output[i - pixel];
                }
                return new ArraySegment<byte>(output);
            }
            var rows = (input.Count + row) / (row + 1);
            if ((long)rows * row > MaxStreamBytes) throw TooLarge();
            var result = new byte[(long)rows * row];
            var written = 0;
            for (int at = input.Offset, end = input.Offset + input.Count, line = 0; at < end; line++)
            {
                if ((line & 255) == 0) Guard.Check();
                var tag = data[at++];
                var count = Math.Min(row, end - at);
                var current = line * row;
                var above = current - row;
                for (var i = 0; i < count; i++)
                {
                    int left = i >= pixel ? result[current + i - pixel] : 0;
                    int up = line > 0 ? result[above + i] : 0;
                    int upLeft = line > 0 && i >= pixel ? result[above + i - pixel] : 0;
                    var value = data[at + i];
                    result[current + i] = tag switch
                    {
                        1 => (byte)(value + left),
                        2 => (byte)(value + up),
                        3 => (byte)(value + (left + up) / 2),
                        4 => (byte)(value + Paeth(left, up, upLeft)),
                        _ => value,
                    };
                }
                at += count;
                written = current + count;
            }
            return new ArraySegment<byte>(result, 0, written);
        }

        private static int Paeth(int left, int up, int upLeft)
        {
            var estimate = left + up - upLeft;
            int a = Math.Abs(estimate - left), b = Math.Abs(estimate - up), c = Math.Abs(estimate - upLeft);
            return a <= b && a <= c ? left : b <= c ? up : upLeft;
        }

        private static ArraySegment<byte> Lzw(ArraySegment<byte> input, bool earlyChange)
        {
            var sink = new Sink(input.Count * 4);
            var prefix = new short[4096];
            var suffix = new byte[4096];
            var word = new byte[4097];
            var data = input.Array!;
            int at = input.Offset, end = input.Offset + input.Count;
            int buffer = 0, held = 0, width = 9, next = 258, previous = -1;
            var early = earlyChange ? 1 : 0;
            while (true)
            {
                while (held < width && at < end)
                {
                    buffer = buffer << 8 | data[at++];
                    held += 8;
                }
                if (held < width) break;
                var code = buffer >> (held - width) & ((1 << width) - 1);
                held -= width;
                buffer &= (1 << held) - 1;
                if (code == 257) break;
                if (code == 256)
                {
                    width = 9;
                    next = 258;
                    previous = -1;
                    continue;
                }
                if (code > next || (code == next && previous < 0) || (code >= 258 && previous < 0)) throw Unreadable();   // damaged LZW code
                // the bytes of a code, last one first
                var length = 0;
                var walk = code == next ? previous : code;
                while (walk >= 258 && length < 4096)
                {
                    word[length++] = suffix[walk];
                    walk = prefix[walk];
                }
                var firstByte = (byte)walk;
                word[length++] = firstByte;
                sink.Reserve(length + 1);
                for (var i = length - 1; i >= 0; i--) sink.Buffer[sink.Length++] = word[i];
                if (code == next) sink.Buffer[sink.Length++] = firstByte;
                if (previous >= 0 && next < 4096)
                {
                    prefix[next] = (short)previous;
                    suffix[next] = firstByte;
                    next++;
                }
                previous = code;
                if (next + early >= 1 << width && width < 12) width++;
                if ((sink.Length & 0xFFFF) < length + 1) Guard.Check();
            }
            return sink.Segment;
        }

        private static ArraySegment<byte> Ascii85(ArraySegment<byte> input)
        {
            var sink = new Sink(input.Count);
            var data = input.Array!;
            uint group = 0;
            var count = 0;
            for (int i = input.Offset, end = input.Offset + input.Count; i < end; i++)
            {
                if ((i & 4095) == 0) Guard.Check();
                var b = data[i];
                if (b == '~')
                {
                    if (i + 1 >= end || data[i + 1] != '>') throw Unreadable();
                    break;
                }
                if (b is 9 or 10 or 13 or 32) continue;   // not the other separators: PDFium stops at them
                if (b == 'z')
                {
                    if (count != 0) throw Unreadable();
                    sink.Reserve(4);
                    for (var n = 0; n < 4; n++) sink.Add(0);
                    continue;
                }
                if (b < '!' || b > 'u') throw Unreadable();
                group = group * 85 + (uint)(b - '!');
                if (++count < 5) continue;
                for (var n = 0; n < 4; n++) sink.Add((byte)(group >> (24 - 8 * n)));
                group = 0;
                count = 0;
            }
            if (count == 1) throw Unreadable();
            if (count > 1)
            {
                for (var n = count; n < 5; n++) group = group * 85 + 84;
                for (var n = 0; n < count - 1; n++) sink.Add((byte)(group >> (24 - 8 * n)));
            }
            return sink.Segment;
        }

        private static ArraySegment<byte> AsciiHex(ArraySegment<byte> input)
        {
            var bytes = new List<byte>(input.Count / 2 + 1);
            var position = input.Offset - 1;
            SkipHex(input.Array!, ref position, input.Offset + input.Count, bytes);
            return new ArraySegment<byte>(bytes.ToArray());
        }

        private const int MaxRunLengthBytes = 20 << 20; // PDFium rejects RunLengthDecode output of 20 MB or more

        private static ArraySegment<byte> RunLength(ArraySegment<byte> input)
        {
            var sink = new Sink(input.Count * 2);
            var data = input.Array!;
            for (int i = input.Offset, end = input.Offset + input.Count; i < end;)
            {
                if ((i & 4095) == 0) Guard.Check();
                var length = data[i++];
                if (length == 128) break;
                if (length < 128)
                {
                    var count = Math.Min(length + 1, end - i);
                    if (sink.Length + length + 1 >= MaxRunLengthBytes) throw TooLarge();   // the length it names, also when cut short
                    sink.Reserve(count);
                    Array.Copy(data, i, sink.Buffer, sink.Length, count);
                    sink.Length += count;
                    i += count;
                }
                else if (i < end)
                {
                    var count = 257 - length;
                    if (sink.Length + count >= MaxRunLengthBytes) throw TooLarge();
                    sink.Reserve(count);
                    sink.Buffer.AsSpan(sink.Length, count).Fill(data[i++]);
                    sink.Length += count;
                }
            }
            return sink.Segment;
        }
    }

    // ---- the work of a page ------------------------------------------------------------------------------------

    /// <summary>The linear part of a transformation matrix; where things are moved to does not change how large they are.</summary>
    private readonly struct Matrix(double a, double b, double c, double d)
    {
        public readonly double A = a, B = b, C = c, D = d;

        public static readonly Matrix Identity = new(1, 0, 0, 1);

        public Matrix Then(Matrix next) => new(A * next.A + B * next.C, A * next.B + B * next.D, C * next.A + D * next.C, C * next.B + D * next.D);

        /// <summary>The factor by which the matrix scales lengths at least (its smaller singular value).</summary>
        public double Shrink
        {
            get
            {
                var sum = A * A + B * B + C * C + D * D;
                var difference = A * A + B * B - C * C - D * D;
                var cross = A * C + B * D;
                return Math.Sqrt(Math.Max(0, (sum - Math.Sqrt(difference * difference + 4 * cross * cross)) / 2));
            }
        }

        /// <summary>The factor by which it scales lengths at most.</summary>
        public double Stretch
        {
            get
            {
                var sum = A * A + B * B + C * C + D * D;
                var difference = A * A + B * B - C * C - D * D;
                var cross = A * C + B * D;
                return Math.Sqrt((sum + Math.Sqrt(difference * difference + 4 * cross * cross)) / 2);
            }
        }
    }

    /// <summary>Cells of tiling patterns: copied, drawn around the shapes themselves, and drawn by their share of the page.</summary>
    private readonly struct Cells(double copied, double shape, double drawn)
    {
        public readonly double Copied = copied, Shape = shape, Drawn = drawn;
        public bool Any => Copied > 0;
        public Cells Minus(Cells other) => new(Copied - other.Copied, Shape - other.Shape, Drawn - other.Drawn);
        public Cells Times(double count) => new(Copied * count, Shape * count, Drawn * count);
        public Cells Max(Cells other) => new(Math.Max(Copied, other.Copied), Math.Max(Shape, other.Shape), Math.Max(Drawn, other.Drawn));
    }

    /// <summary>What a content stream costs: the operators it runs, and whether a tiling pattern is painted somewhere in it.</summary>
    private readonly struct Cost(long work, bool tiling, double scale, double stretch = 0, Cells cells = default, int height = 0)
    {
        /// <summary>The cells of patterns it paints, which count against the page each time it is drawn.</summary>
        public readonly Cells Cells = cells;
        /// <summary>How many content streams are drawn inside one another, this one included.</summary>
        public readonly int Height = height;
        public readonly long Work = work;
        public readonly bool Tiling = tiling;
        /// <summary>The scale the stream was measured at; a pattern repeats more often the smaller it is drawn.</summary>
        public readonly double Scale = scale;
        /// <summary>The largest scale its painted area was measured at; it paints more of the page the larger it is drawn.</summary>
        public readonly double Stretch = stretch;

        /// <summary>Whether this measure still holds for the stream drawn at these scales.</summary>
        public bool Holds(double scale, double stretch) => (!Tiling || scale >= Scale) && stretch <= Stretch * (1 + 1e-9);
    }

    /// <summary>A stream or font together with the resources it draws with: the same form is cheap with one set and enormous with another.</summary>
    private readonly struct Measured(object item, object? resources) : IEquatable<Measured>
    {
        private readonly object _item = item;
        private readonly object? _resources = resources;

        public bool Equals(Measured other) => ReferenceEquals(_item, other._item) && ReferenceEquals(_resources, other._resources);

        public override bool Equals(object? other) => other is Measured measured && Equals(measured);

        public override int GetHashCode() => RuntimeHelpers.GetHashCode(_item) * 31 + (_resources == null ? 0 : RuntimeHelpers.GetHashCode(_resources));
    }

    /// <summary>
    /// The cost model: the work of a page is the operators it runs, and every nested content stream counts each time it
    /// runs. A stream is measured once for each set of resources it is drawn with.
    /// </summary>
    private sealed class Scan(Document source)
    {
        private const int MaxTransparencyGroups = 16;
        private readonly Document _document = source;
        private readonly Dictionary<Measured, Cost> _memo = [];
        private readonly Dictionary<Dict, long> _maxType3Glyph = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<object> _visiting = new(ReferenceEqualityComparer.Instance);
        private long _scanned, _live;
        private int _measured, _groupDepth;
        private double _pagePatternCells, _pageDrawnPatternCells, _shapePatternCells;
        private bool _transparent;
        private int _highest;
        private Dict? _pageResources;
        private double _pageWidth, _pageHeight;

        /// <summary>Page-sized bitmaps that may be held at one time: as deep as forms nest, once anything on a page is transparent.</summary>
        public int Layers { get; private set; }

        private static ResourceLimitExceededException Cycle() => new("The PDF contains a content stream that draws itself.");

        // ---- pages ----

        /// <summary>
        /// Checks the first pages in the order of the page tree, as PDFium walks it: a kid without /Kids is a page
        /// whatever its /Type, a kid whose /Kids is not an array is skipped (matching PDFium), /Count is not used,
        /// and a tree that leads back into itself is followed until it is 1024 levels deep.
        /// </summary>
        public void Pages(int maxPages)
        {
            var pages = _document.AsDict(_document.Root.Get("Pages")) ?? throw Unreadable();
            if (_document.Resolve(pages.Get("Kids")) is not List<object?> rootKids)
            {
                Page(pages, null);
                if (_document.HadDamagedDeflate) throw Unreadable();
                return;
            }
            var stack = new List<(Dict Node, List<object?> Kids, int Next, Dict? Resources)> { (pages, rootKids, 0, _document.AsDict(pages.Get("Resources"))) };
            for (int done = 0, steps = 0; stack.Count > 0 && done < maxPages;)
            {
                // a tree whose nodes are shared between branches has more branches than anyone can walk
                if (++steps > 1_000_000) throw new ResourceLimitExceededException("The PDF page tree is too large.");
                if ((steps & 63) == 0) Guard.Check();
                var top = stack[stack.Count - 1];
                if (top.Next >= top.Kids.Count)
                {
                    stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                stack[stack.Count - 1] = (top.Node, top.Kids, top.Next + 1, top.Resources);
                var kid = _document.AsDict(top.Kids[top.Next]);
                if (kid == null)
                {
                    done++;
                    continue;
                }
                if (ReferenceEquals(kid, top.Node)) continue;
                if (kid.ContainsKey("Kids"))
                {
                    if (_document.Resolve(kid.Get("Kids")) is not List<object?> kids) continue; // non-array /Kids is skipped by PDFium
                    if (stack.Count >= 1024) break;
                    stack.Add((kid, kids, 0, _document.AsDict(kid.Get("Resources")) ?? top.Resources));
                }
                else
                {
                    Page(kid, top.Resources);
                    done++;
                }
            }
            if (_document.HadDamagedDeflate) throw Unreadable();
        }

        /// <summary>An attribute of a page that its ancestors can supply, found along /Parent as PDFium does.</summary>
        private object? Inherited(Dict page, string key)
        {
            var seen = new HashSet<Dict>(ReferenceEqualityComparer.Instance);
            for (var node = page; node != null && seen.Add(node) && seen.Count <= 1024; node = _document.AsDict(node.Get("Parent")))
            {
                if (_document.Resolve(node.Get(key)) is { } value) return value;
            }
            return null;
        }

        private void Page(Dict page, Dict? resourcesOfTheTree)
        {
            // the page is where the two boxes overlap (measured); they may have only a corner in common
            var media = Rectangle(Inherited(page, "MediaBox")) ?? (0, 0, 612, 792);
            var crop = Rectangle(Inherited(page, "CropBox")) ?? media;
            _pageWidth = Math.Min(media.Right, crop.Right) - Math.Max(media.Left, crop.Left);
            _pageHeight = Math.Min(media.Top, crop.Top) - Math.Max(media.Bottom, crop.Bottom);
            // nothing in common: a page without a size, which is not drawn
            if (!(_pageWidth > 0 && _pageHeight > 0)) (_pageWidth, _pageHeight) = (media.Right - media.Left, media.Top - media.Bottom);
            var resources = Inherited(page, "Resources") switch { Dict dict => dict, PdfStream stream => stream.Dict, _ => null };
            var own = _document.AsDict(page.Get("Resources"));
            Measure(page, resources);
            // PDFium takes inherited resources from /Parent; a page reached from one node and naming another as its
            // parent is measured with the resources of both
            if (own == null && resourcesOfTheTree != null && !ReferenceEquals(resourcesOfTheTree, resources)) Measure(page, resourcesOfTheTree);
        }

        private (double Left, double Bottom, double Right, double Top)? Rectangle(object? value)
        {
            if (value is not List<object?> { Count: 4 } box) return null;
            double a = _document.AsNumber(box[0]) ?? 0, b = _document.AsNumber(box[1]) ?? 0, c = _document.AsNumber(box[2]) ?? 0, d = _document.AsNumber(box[3]) ?? 0;
            var (left, bottom, right, top) = (Math.Min(a, c), Math.Min(b, d), Math.Max(a, c), Math.Max(b, d));
            return right > left && top > bottom ? (left, bottom, right, top) : null;
        }

        private void Measure(Dict page, Dict? resources)
        {
            _transparent = false;
            _highest = 0;
            MeasureAll(page, resources);
            if (_transparent) Layers = Math.Max(Layers, _highest);
        }

        private void MeasureAll(Dict page, Dict? resources)
        {
            _memo.Clear();
            _maxType3Glyph.Clear();
            _scanned = 0;
            _pagePatternCells = 0;
            _pageDrawnPatternCells = 0;
            _shapePatternCells = 0;
            if (_measured++ > 0) _document.NextPage();
            _pageResources = resources;
            long work = 0;
            // the content: one stream, or several that are read as one
            var contents = _document.Resolve(page.Get("Contents"));
            if (contents is PdfStream single)
            {
                var data = _document.Decode(single);
                work = new Content(this, data.Array!, data.Offset, data.Offset + data.Count, resources, 1, 1).Run();
            }
            else if (contents is List<object?> parts)
            {
                var joined = new MemoryStream();
                foreach (var part in parts)
                {
                    Guard.Check();
                    if (_document.Resolve(part) is not PdfStream stream) continue;
                    var data = _document.Decode(stream);
                    if (joined.Length + data.Count + 1 > MaxStreamBytes) throw TooLarge();
                    joined.Write(data.Array!, data.Offset, data.Count);
                    joined.WriteByte((byte)' ');
                }
                work = new Content(this, joined.GetBuffer(), 0, (int)joined.Length, resources, 1, 1).Run();
            }
            // the appearance streams of the annotations (and annotations PDFium synthesises appearances for)
            if (_document.Resolve(page.Get("Annots")) is not List<object?> annotations) return;
            if (annotations.Count > 10_000) throw TooMuch();
            foreach (var entry in annotations)
            {
                Guard.Check();
                if (_document.AsDict(entry) is not { } annotation) continue;
                if (_document.AsDict(annotation.Get("AP")) is { } appearance)
                {
                    // the normal appearance is one stream, or one stream per state: measure /AS first, then remaining states
                    var normal = _document.Resolve(appearance.Get("N"));
                    if (normal is PdfStream stream) work += Appearance(stream, annotation, resources);
                    else if (normal is Dict states)
                    {
                        var activeKey = _document.AsNameOrString(annotation.Get("AS"));
                        if (activeKey != null && states.TryGetValue(activeKey, out var activeVal) && _document.Resolve(activeVal) is PdfStream activeStream)
                        {
                            work += Appearance(activeStream, annotation, resources);
                            if (work > MaxPageWork) throw TooMuch();
                        }
                        var checkedStates = 0;
                        foreach (var kv in states)
                        {
                            if (kv.Key == activeKey) continue;
                            if (++checkedStates > 256) throw TooMuch();
                            if (_document.Resolve(kv.Value) is PdfStream one) work += Appearance(one, annotation, resources);
                            if (work > MaxPageWork) throw TooMuch();
                        }
                    }
                }
                else
                {
                    // PDFium synthesises an appearance for annotations without /AP (e.g. Squiggly/Ink/Polygon)
                    work += SyntheticAnnotationWork(annotation);
                }
                if (work > MaxPageWork) throw TooMuch();
            }
        }

        private long SyntheticAnnotationWork(Dict annotation)
        {
            long cost = 100;
            var subtype = _document.AsNameOrString(annotation.Get("Subtype"));
            if (_document.Resolve(annotation.Get("QuadPoints")) is List<object?> quads)
            {
                cost += (long)quads.Count * 10;
                if (subtype == "Squiggly")
                {
                    for (var i = 0; i + 7 < quads.Count; i += 8)
                    {
                        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity, minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
                        for (var k = 0; k < 8; k += 2)
                        {
                            var qx = _document.AsNumber(quads[i + k]) ?? 0;
                            var qy = _document.AsNumber(quads[i + k + 1]) ?? 0;
                            if (qx < minX) minX = qx;
                            if (qx > maxX) maxX = qx;
                            if (qy < minY) minY = qy;
                            if (qy > maxY) maxY = qy;
                        }
                        var span = Math.Max(0, maxX - minX);
                        var height = Math.Max(1, maxY - minY);
                        // Squiggly generates ~span / (height * 0.25) wave segments; huge quads stall PDFium
                        var waves = span / Math.Max(0.25, height * 0.25);
                        if (!double.IsFinite(waves) || waves > MaxPageWork || span > 1e5) return MaxPageWork + 1;
                        cost += (long)Math.Ceiling(waves * 10);
                        if (cost > MaxPageWork) return cost;
                    }
                }
            }
            if (_document.Resolve(annotation.Get("InkList")) is List<object?> ink)
            {
                foreach (var stroke in ink)
                {
                    if (_document.Resolve(stroke) is List<object?> pts) cost += (long)pts.Count * 10;
                    if (cost > MaxPageWork) return cost;
                }
            }
            if (_document.Resolve(annotation.Get("Vertices")) is List<object?> verts) cost += (long)verts.Count * 10;
            return cost;
        }

        private long Appearance(PdfStream stream, Dict annotation, Dict? resources)
        {
            // the appearance is fitted into the rectangle of the annotation: min scale bounds tiling, max scale bounds area
            double minScale = 1.0, maxScale = 1.0;
            if (Box(annotation.Get("Rect")) is { } rectangle && Box(stream.Dict.Get("BBox")) is { } box)
            {
                var mat = MatrixOf(stream.Dict.Get("Matrix"));
                var stretch = Math.Max(mat.Stretch, 1e-300);
                var shrink = Math.Max(mat.Shrink, 1e-300);
                var sxMin = rectangle.Width / (box.Width * stretch);
                var syMin = rectangle.Height / (box.Height * stretch);
                var sxMax = rectangle.Width / (box.Width * shrink);
                var syMax = rectangle.Height / (box.Height * shrink);
                minScale = Math.Min(sxMin, syMin);
                maxScale = Math.Max(sxMax, syMax);
                if (!double.IsFinite(maxScale)) maxScale = 1e6;
            }
            return Stream(stream, resources, minScale, Math.Max(maxScale, 1e-300)).Work;
        }

        private (double Width, double Height)? Box(object? value)
        {
            if (_document.Resolve(value) is not List<object?> { Count: 4 } box) return null;
            var width = Math.Abs((_document.AsNumber(box[2]) ?? 0) - (_document.AsNumber(box[0]) ?? 0));
            var height = Math.Abs((_document.AsNumber(box[3]) ?? 0) - (_document.AsNumber(box[1]) ?? 0));
            return width > 0 && height > 0 ? (width, height) : null;
        }

        private Matrix MatrixOf(object? value, double unit = 1)
        {
            if (_document.Resolve(value) is not List<object?> { Count: 6 } m) return new Matrix(unit, 0, 0, unit);
            return new Matrix(_document.AsNumber(m[0]) ?? 0, _document.AsNumber(m[1]) ?? 0, _document.AsNumber(m[2]) ?? 0, _document.AsNumber(m[3]) ?? 0);
        }

        // ---- nested content ----

        private Cells Painted => new(_pagePatternCells, _shapePatternCells, _pageDrawnPatternCells);

        /// <summary>Counts pattern cells against the page.</summary>
        private void Charge(Cells cells)
        {
            _pagePatternCells += cells.Copied;
            _shapePatternCells += cells.Shape;
            _pageDrawnPatternCells += cells.Drawn;
            if (!(_pagePatternCells <= MaxPatternCells) || !(_pageDrawnPatternCells <= MaxDrawnPatternCells)
                || !(_shapePatternCells <= MaxShapePatternCells))
                throw TooManyCells();
        }

        /// <param name="draws">whether it is drawn now, not only selected: what was measured before then paints its patterns again</param>
        /// <summary>Work of a content stream that is an object of its own, drawn at <paramref name="scale"/> times its own size.</summary>
        private Cost Stream(PdfStream stream, Dict? parent, double scale, double stretch, bool draws = true)
        {
            if (!_visiting.Add(stream)) throw Cycle();
            var hasGroup = _document.AsDict(stream.Dict.Get("Group")) != null;
            _transparent |= hasGroup;
            if (hasGroup && ++_groupDepth > MaxTransparencyGroups)
                throw new ResourceLimitExceededException("The PDF nests transparency groups too deeply.");
            try
            {
                if (_visiting.Count > MaxNesting) throw new ResourceLimitExceededException("The PDF nests content streams too deeply.");
                Guard.Deeper();
                // A stream without resources of its own draws with those of whoever draws it
                var resources = _document.AsDict(stream.Dict.Get("Resources")) ?? parent;
                var key = new Measured(stream, resources);
                // measured before, and not at a larger scale than now: a pattern in it repeats no more often than it did then
                if (_memo.TryGetValue(key, out var known) && known.Holds(scale, stretch))
                {
                    if (draws && known.Cells.Any) Charge(known.Cells);
                    return known;
                }
                var before = Painted;
                var data = _document.Content(stream);
                _live += data.Count;
                if (_live > MaxLiveBytes) throw TooLarge();
                Cost result;
                try
                {
                    var content = new Content(this, data.Array!, data.Offset, data.Offset + data.Count, resources, scale, stretch);
                    // charge stream byte length so a 64 MB stream of spaces cannot be re-entered thousands of times
                    // (and what its filters went through on the way there, which is faster)
                    var byteCost = (data.Count >> 4) + (_document.Effort(stream) >> 8);
                    var memoScale = scale > 0 ? scale : double.PositiveInfinity;
                    result = new Cost(1 + byteCost + content.Run(), content.Tiling, memoScale, stretch, Painted.Minus(before), content.Highest + 1);
                    _highest = Math.Max(_highest, result.Height);
                }
                finally { _live -= data.Count; }
                if (scale > 0) _memo[key] = result;
                return result;
            }
            finally
            {
                if (hasGroup) _groupDepth--;
                _visiting.Remove(stream);
            }
        }

        /// <summary>
        /// Work of one glyph of a font: the longest glyph procedure of a Type 3 font, nothing for any other font.
        /// The procedures draw with the font's resources; without, PDFium gives them the page's (and caches the first use).
        /// </summary>
        private Cost Glyph(Dict font, Dict? caller, double scale, double stretch)
        {
            if (_document.AsNameOrString(font.Get("Subtype")) != "Type3") return default;
            if (!_visiting.Add(font)) throw new ResourceLimitExceededException("The PDF contains a font whose glyphs draw themselves.");
            try
            {
                if (_visiting.Count > MaxNesting) throw new ResourceLimitExceededException("The PDF nests content streams too deeply.");
                Guard.Deeper();
                var own = _document.AsDict(font.Get("Resources"));
                var key = new Measured(font, own ?? caller);
                // PDFium defaults missing /FontMatrix on Type 3 fonts to identity (1.0), not 0.001
                var fontMatrix = MatrixOf(font.Get("FontMatrix"), 1.0);
                scale *= fontMatrix.Shrink;
                stretch *= fontMatrix.Stretch;
                if (_memo.TryGetValue(key, out var known) && known.Holds(scale, stretch))
                {
                    var bestKnown = _maxType3Glyph.TryGetValue(font, out var prevMax) ? Math.Max(known.Work, prevMax) : known.Work;
                    return new Cost(bestKnown, known.Tiling, known.Scale, known.Stretch, known.Cells, known.Height);
                }
                long longest = 0;
                var tiling = false;
                Cells cells = default;
                var height = 0;
                if (_document.AsDict(font.Get("CharProcs")) is { } procedures)
                {
                    foreach (var entry in procedures.Values)
                    {
                        Guard.Check();
                        if (_document.Resolve(entry) is not PdfStream procedure) continue;
                        var glyph = Stream(procedure, own ?? caller, scale, stretch, draws: false);
                        if (own == null && !ReferenceEquals(caller, _pageResources))
                        {
                            var onPage = Stream(procedure, _pageResources, scale, stretch, draws: false);
                            glyph = new Cost(Math.Max(glyph.Work, onPage.Work), glyph.Tiling | onPage.Tiling, scale, stretch, glyph.Cells.Max(onPage.Cells), Math.Max(glyph.Height, onPage.Height));
                        }
                        longest = Math.Max(longest, glyph.Work);
                        tiling |= glyph.Tiling;
                        cells = cells.Max(glyph.Cells);
                        height = Math.Max(height, glyph.Height);
                    }
                }
                if (_maxType3Glyph.TryGetValue(font, out var maxSeen) && maxSeen > longest) longest = maxSeen;
                _maxType3Glyph[font] = longest;
                var memoScale = scale > 0 ? scale : double.PositiveInfinity;
                var res = new Cost(longest, tiling, memoScale, stretch, cells, height);
                if (scale > 0) _memo[key] = res;
                return res;
            }
            finally { _visiting.Remove(font); }
        }

        /// <summary>How a tiling pattern repeats: steps and cell in its own units, and the scale it is drawn at.</summary>
        private sealed class Grid(double stepX, double stepY, double boxWidth, double boxHeight, double scale)
        {
            /// <summary>Cells over a painted area in units of the page, and how many of them may be drawn one by one.</summary>
            public (double Cells, double Drawn) Over(double width, double height)
            {
                var across = (width / scale + boxWidth) / stepX + 1;
                var down = (height / scale + boxHeight) / stepY + 1;
                var cells = across * down;
                // cells larger than the painted area are not copied but drawn one by one, far slower
                return (cells, Math.Min(cells, Math.Max((2 * boxWidth / stepX + 1) * down, across * (2 * boxHeight / stepY + 1))));
            }
        }

        /// <summary>The grid of a tiling pattern, refused when covering the page once already repeats it too often; null draws nothing.</summary>
        private Grid? Tiling(Dict pattern, double scale)
        {
            var stepX = Math.Abs(_document.AsNumber(pattern.Get("XStep")) ?? 0);
            var stepY = Math.Abs(_document.AsNumber(pattern.Get("YStep")) ?? 0);
            // no step, or a matrix that flattens everything: PDFium draws nothing (measured)
            if (!(stepX > 0) || !(stepY > 0) || !(scale > 0) || double.IsInfinity(scale)) return null;
            var (boxWidth, boxHeight) = Box(pattern.Get("BBox")) ?? (0, 0);
            var grid = new Grid(stepX, stepY, boxWidth, boxHeight, scale);
            var (cells, drawn) = grid.Over(_pageWidth, _pageHeight);
            if (!(cells <= MaxPatternCells) || !(drawn <= MaxDrawnPatternCells)) throw TooManyCells();
            return grid;
        }

        /// <summary>
        /// Counts the cells of one painted path against the page. <paramref name="extent"/> is the diagonal of the path on the
        /// page: a form may be turned by any angle, so its width and height are not known apart.
        /// </summary>
        /// <returns>the work of copying them</returns>
        private long ChargePatternCells(Grid grid, double extent)
        {
            if (!(extent >= 0)) extent = double.PositiveInfinity;
            double width = Math.Min(_pageWidth, extent), height = Math.Min(_pageHeight, extent);
            var (cells, drawn) = grid.Over(width, height);
            var share = _pageWidth > 0 && _pageHeight > 0 ? width / _pageWidth * (height / _pageHeight) : 1;
            Charge(new Cells(cells, drawn, grid.Over(_pageWidth, _pageHeight).Drawn * share));
            return (long)Math.Ceiling(cells / 1000);
        }

        private static ResourceLimitExceededException TooManyCells() => new("The PDF page repeats a pattern too many times.");

        /// <summary>
        /// The size of a function, as a measure of what evaluating it once takes: PDFium runs a calculator function
        /// operator by operator (measured: 500 of these units take as long as one operator of a page).
        /// </summary>
        private long FunctionCost(object? value, int depth = 0)
        {
            if (value == null || depth > 8) return 0;
            long cost = 1;
            switch (_document.Resolve(value))
            {
                case PdfStream stream when _document.AsNumber(stream.Dict.Get("FunctionType")) == 0:
                    return 8;   // samples are looked up, however many there are
                case PdfStream stream:
                    return cost + (_document.Content(stream).Count >> 2);
                case Dict dict when _document.Resolve(dict.Get("Functions")) is List<object?> parts:
                    foreach (var part in parts) Add(part);
                    return cost;
                case Dict:
                    return cost;
                case List<object?> each:   // one function for each component
                    foreach (var one in each) Add(one);
                    return cost;
                default:
                    return 0;
            }

            void Add(object? function)
            {
                cost += 1 + FunctionCost(function, depth + 1);
                if (cost > MaxPageWork) throw TooMuch();   // functions that share their parts have more branches than bytes
            }
        }

        private const double EvaluationsPerWork = 500;

        /// <summary>What turning one colour of a colour space into a device colour takes, in the units of <see cref="FunctionCost"/>.</summary>
        private long ColorSpaceCost(object? value, Dict? resources, int depth = 0)
        {
            if (value == null || depth > 4) return 0;
            var resolved = _document.Resolve(value);
            if (resolved is string device)
            {
                // a device colour space is replaced by the default one that the resources name for it
                var name = device switch { "DeviceGray" or "G" => "DefaultGray", "DeviceRGB" or "RGB" => "DefaultRGB", "DeviceCMYK" or "CMYK" => "DefaultCMYK", _ => null };
                return name == null ? 0 : ColorSpaceCost(Find(resources, "ColorSpace", name), resources, depth + 1);
            }
            if (resolved is not List<object?> { Count: >= 2 } cs) return 0;
            switch (_document.AsNameOrString(cs[0]))
            {
                case "Separation" or "DeviceN" when cs.Count >= 4:
                    return FunctionCost(cs[3]) + ColorSpaceCost(cs[2], resources, depth + 1);
                case "Indexed" or "I" or "Pattern":
                    return ColorSpaceCost(cs[1], resources, depth + 1);
                case "ICCBased" when _document.Resolve(cs[1]) is PdfStream profile:   // used when the profile is no good
                    return ColorSpaceCost(profile.Dict.Get("Alternate"), resources, depth + 1);
                default:
                    return 0;
            }
        }

        /// <summary>How many components a colour has; null when that cannot be told.</summary>
        private int? Components(object? value, int depth = 0)
        {
            if (depth > 4) return null;
            var resolved = _document.Resolve(value);
            var cs = resolved as List<object?>;
            switch (cs is { Count: >= 1 } ? _document.AsNameOrString(cs[0]) : resolved as string)
            {
                case "DeviceGray" or "G" or "CalGray" or "Indexed" or "I" or "Separation": return 1;
                case "DeviceRGB" or "RGB" or "CalRGB" or "Lab": return 3;
                case "DeviceCMYK" or "CMYK": return 4;
                case "DeviceN" when cs is { Count: >= 2 } && _document.Resolve(cs[1]) is List<object?> names: return names.Count;
                case "ICCBased" when cs is { Count: >= 2 } && _document.Resolve(cs[1]) is PdfStream profile && _document.AsNumber(profile.Dict.Get("N")) is >= 1 and <= 4 and var n: return (int)n;
                default: return null;
            }
        }

        /// <param name="value">the shading</param>
        /// <param name="resources">where default colour spaces are looked up</param>
        /// <param name="stretch">how much larger than its own units it is drawn, at most</param>
        private long ShadingCost(object? value, Dict? resources, double stretch)
        {
            var resolved = _document.Resolve(value);
            var dict = resolved switch { Dict d => d, PdfStream s => s.Dict, _ => null };
            if (dict == null) return PaintWorkPerPage;
            var color = FunctionCost(dict.Get("Function")) + ColorSpaceCost(dict.Get("ColorSpace"), resources);
            var type = (int)(_document.AsNumber(dict.Get("ShadingType")) ?? 0);
            // a function of the place on the page is evaluated for each pixel (measured: 3.7 s for a page and 800 bytes of
            // function), the others 256 times
            if (type == 1) return PaintWorkPerPage + Math.Min(color, MaxPageWork) * 6_500;
            if (resolved is PdfStream mesh && type is >= 4 and <= 7) return PaintWorkPerPage + color + MeshCost(mesh, type, color, stretch);
            return PaintWorkPerPage + color;
        }

        /// <summary>
        /// Work of the triangles or patches of a mesh, by the size they are drawn at. Measured: 5.5 ms for a triangle over the
        /// whole page and 1 µs for a tiny one; 24 ms for such a patch, and still 5 ms at a tenth of the page.
        /// </summary>
        private long MeshCost(PdfStream mesh, int type, long color, double stretch)
        {
            var data = _document.Content(mesh);
            int Bits(string key) => (int)Math.Max(0, Math.Min(_document.AsNumber(mesh.Dict.Get(key)) ?? 0, 64));
            int coordinate = Bits("BitsPerCoordinate"), component = Bits("BitsPerComponent"), flag = type == 5 ? 0 : Bits("BitsPerFlag");
            var decode = _document.Resolve(mesh.Dict.Get("Decode")) as List<object?>;
            if (coordinate is 0 or > 32 || component is 0 or > 16 || flag > 8 || (flag == 0 && type != 5) || decode is not { Count: >= 4 })
                return Math.Min((long)data.Count * 10, MaxPageWork + 1);   // PDFium does not draw it
            double Span(int at) => Math.Abs((_document.AsNumber(decode[at + 1]) ?? 0) - (_document.AsNumber(decode[at]) ?? 0)) * stretch / (Math.Pow(2, coordinate) - 1);
            var units = new MeshUnits(coordinate, component, flag, Span(0), Span(2));
            // with a function there is one component, the parameter of it
            var components = _document.Resolve(mesh.Dict.Get("Function")) != null ? 1 : Components(mesh.Dict.Get("ColorSpace"));
            var perRow = (int)Math.Max(0, Math.Min(_document.AsNumber(mesh.Dict.Get("VerticesPerRow")) ?? 0, int.MaxValue));
            double worst = 0;
            // whether each entry starts at a byte is not relied on: the costlier way of reading counts
            for (var n = components ?? 1; n <= (components ?? 8); n++)
            {
                worst = Math.Max(worst, Mesh(data, type, units, n, perRow, color, aligned: true));
                worst = Math.Max(worst, Mesh(data, type, units, n, perRow, color, aligned: false));
            }
            return (long)Math.Min(Math.Ceiling(worst), MaxPageWork + 1);
        }

        /// <summary>The bits of each number in a mesh, and the size on the page of one step of a coordinate.</summary>
        private readonly struct MeshUnits(int coordinate, int component, int flag, double x, double y)
        {
            public readonly int Coordinate = coordinate, Component = component, Flag = flag;
            public readonly double X = x, Y = y;
        }

        private double Mesh(ArraySegment<byte> data, int type, MeshUnits units, int components, int perRow, long color, bool aligned)
        {
            var bytes = data.Array!;
            long at = data.Offset * 8L, end = (data.Offset + (long)data.Count) * 8;
            double cost = 0;
            var steps = 0;
            var colorWork = color / EvaluationsPerWork;

            long Read(int bits)
            {
                long value = 0;
                for (; bits > 0 && at < end;)
                {
                    var take = (int)Math.Min(bits, 8 - (at & 7));
                    value = value << take | (long)(bytes[at >> 3] >> (int)(8 - (at & 7) - take) & ((1 << take) - 1));
                    at += take;
                    bits -= take;
                }
                return value;
            }

            (double X, double Y) Point() => (Read(units.Coordinate) * units.X, Read(units.Coordinate) * units.Y);

            void Colors(int count)
            {
                at += (long)count * components * units.Component;
                cost += count * colorWork;
            }

            void Align()
            {
                if (aligned) at = (at + 7) & ~7L;
            }

            bool More()
            {
                if ((++steps & 1023) == 0) Guard.Check();
                return at < end && cost <= MaxPageWork;
            }

            (double Width, double Height) Extent(ReadOnlySpan<(double X, double Y)> points)
            {
                double left = double.PositiveInfinity, right = double.NegativeInfinity, bottom = left, top = right;
                foreach (var (x, y) in points)
                {
                    if (x < left) left = x;
                    if (x > right) right = x;
                    if (y < bottom) bottom = y;
                    if (y > top) top = y;
                }
                // a form may be turned: no side is longer than the page, whichever way it lies
                var longest = Math.Max(_pageWidth, _pageHeight);
                double width = right - left, height = top - bottom;
                return (width <= longest ? width : longest, height <= longest ? height : longest);
            }

            double Triangle(ReadOnlySpan<(double X, double Y)> points)
            {
                var (width, height) = Extent(points);
                var share = Math.Min(1, width * height / (_pageWidth * _pageHeight));
                return 1 + share * 1_900 + Math.Min(1, Math.Max(width, height) / Math.Min(_pageWidth, _pageHeight)) * 100;
            }

            if (type == 4)
            {
                Span<(double X, double Y)> triangle = stackalloc (double, double)[3];
                (double X, double Y) Vertex(out long edge)
                {
                    edge = Read(units.Flag) & 3;
                    var point = Point();
                    Colors(1);
                    Align();
                    return point;
                }
                while (More())
                {
                    var point = Vertex(out var edge);
                    if (edge == 0)
                    {
                        triangle[0] = point;
                        triangle[1] = Vertex(out _);
                        triangle[2] = Vertex(out _);
                    }
                    else
                    {
                        if (edge == 1) triangle[0] = triangle[1];
                        triangle[1] = triangle[2];
                        triangle[2] = point;
                    }
                    cost += Triangle(triangle);
                }
                return cost;
            }
            if (type == 5)
            {
                // fewer than two rows draw nothing
                if (perRow < 2 || (long)perRow * 2 * (2 * units.Coordinate + components * units.Component) > end - at) return 0;
                var previous = new (double X, double Y)[perRow];
                var row = new (double X, double Y)[perRow];
                Span<(double X, double Y)> cell = stackalloc (double, double)[4];
                for (var rows = 0; at < end; rows++)
                {
                    for (var i = 0; i < perRow; i++)
                    {
                        if (!More()) return cost;
                        row[i] = Point();
                        Colors(1);
                        Align();
                        if (rows == 0 || i == 0) continue;
                        (cell[0], cell[1], cell[2], cell[3]) = (previous[i - 1], previous[i], row[i - 1], row[i]);
                        cost += 2 * Triangle(cell);
                    }
                    (previous, row) = (row, previous);
                }
                return cost;
            }
            var count = type == 6 ? 12 : 16;
            Span<(double X, double Y)> patch = stackalloc (double, double)[16];
            Span<(double X, double Y)> edgePoints = stackalloc (double, double)[4];
            while (More())
            {
                // a patch that joins the one before takes four points and two colours from it
                var edge = (int)(Read(units.Flag) & 3);
                if (edge != 0)
                {
                    for (var i = 0; i < 4; i++) edgePoints[i] = patch[(edge * 3 + i) % 12];
                    edgePoints.CopyTo(patch);
                }
                for (var i = edge != 0 ? 4 : 0; i < count; i++) patch[i] = Point();
                Colors(edge != 0 ? 2 : 4);
                Align();
                var (width, height) = Extent(patch.Slice(0, count));
                var size = Math.Min(1, Math.Max(width, height) / Math.Max(_pageWidth, _pageHeight));
                cost += 5 + Math.Min(40_000 * size, 8_200 * Math.Sqrt(size));
            }
            return cost;
        }

        /// <summary>
        /// A resource by category and name. PDFium falls back to the resources of the page when the ones in effect do
        /// not have it, so that is done here as well.
        /// </summary>
        private object? Find(Dict? resources, string category, string name)
        {
            if (resources != null && _document.AsDict(resources.Get(category)) is { } entries && _document.Resolve(entries.Get(name)) is { } found) return found;
            if (!ReferenceEquals(resources, _pageResources) && _pageResources != null && _document.AsDict(_pageResources.Get(category)) is { } onPage) return _document.Resolve(onPage.Get(name));
            return null;
        }

        /// <summary>
        /// One content stream being read. Operands are skipped, operators counted; the few that run another content
        /// stream add its work.
        /// </summary>
        /// <remarks>
        /// Where an inline image ends cannot be told without decoding the image as PDFium does: PDFium works out the
        /// length of the data from the image's dictionary and takes the first "EI" after it, wherever that is. Any
        /// "EI" that is followed by a separator can therefore be where PDFium resumes reading operators. After the
        /// first "BI" of a stream, each such place that this reader did not arrive at between two tokens is read from
        /// as well (a pass of its own, until it falls into step with what was read before), and the state that
        /// depends on what was skipped is kept at its worst: the smallest scale and the costliest font seen.
        /// </remarks>
        /// <param name="scale">How much smaller than its own units the stream is drawn, at least (patterns repeat more).</param>
        /// <param name="stretch">How much larger, at most (it paints more of the page).</param>
        private sealed class Content(Scan scan, byte[] data, int start, int end, Dict? resources, double scale, double stretch)
        {
            /// <summary>The part of the graphics state that decides what painting costs.</summary>
            private struct GState
            {
                public Matrix Ctm;
                public double LineWidth, DashPeriod, FontSize;
                public bool Dashed;
                public object? FontValue;
                public long Glyph, FillPatWork, StrokePatWork, SMaskWork, ClipOps, FillColorCost, StrokeColorCost;
                public Grid? FillGrid, StrokeGrid;
                public Cells GlyphCells, SMaskCells;
            }

            private GState State() => new()
            {
                Ctm = _ctm,
                LineWidth = _lineWidth,
                Dashed = _dashed,
                DashPeriod = _dashPeriod,
                FontValue = _fontValue,
                Glyph = _glyph,
                FontSize = _fontSize,
                FillPatWork = _fillPatWork,
                FillGrid = _fillGrid,
                StrokePatWork = _strokePatWork,
                StrokeGrid = _strokeGrid,
                SMaskWork = _sMaskWork,
                ClipOps = _clipOps,
                FillColorCost = _fillColorCost,
                StrokeColorCost = _strokeColorCost,
                GlyphCells = _glyphCells,
                SMaskCells = _sMaskCells,
            };

            private void Restore(in GState state)
            {
                (_ctm, _lineWidth, _dashed, _dashPeriod) = (state.Ctm, state.LineWidth, state.Dashed, state.DashPeriod);
                (_fontValue, _glyph, _fontSize, _glyphCells) = (state.FontValue, state.Glyph, state.FontSize, state.GlyphCells);
                (_fillPatWork, _fillGrid, _strokePatWork, _strokeGrid) = (state.FillPatWork, state.FillGrid, state.StrokePatWork, state.StrokeGrid);
                (_sMaskWork, _sMaskCells, _clipOps) = (state.SMaskWork, state.SMaskCells, state.ClipOps);
                (_fillColorCost, _strokeColorCost) = (state.FillColorCost, state.StrokeColorCost);
            }

            /// <summary>The costlier of two states, field by field; what is current (font, transform) comes from the second.</summary>
            private GState Worse(in GState a, in GState b)
            {
                var worse = b;
                worse.LineWidth = Math.Max(Math.Abs(a.LineWidth), Math.Abs(b.LineWidth));
                worse.Dashed = a.Dashed || b.Dashed;
                worse.DashPeriod = a.Dashed && b.Dashed ? Math.Min(a.DashPeriod, b.DashPeriod) : a.Dashed ? a.DashPeriod : b.DashPeriod;
                worse.FontSize = Math.Min(a.FontSize, b.FontSize);
                worse.Glyph = Math.Max(a.Glyph, b.Glyph);
                worse.GlyphCells = a.GlyphCells.Max(b.GlyphCells);
                worse.FillPatWork = Math.Max(a.FillPatWork, b.FillPatWork);
                worse.StrokePatWork = Math.Max(a.StrokePatWork, b.StrokePatWork);
                worse.FillGrid = Finer(a.FillGrid, b.FillGrid);
                worse.StrokeGrid = Finer(a.StrokeGrid, b.StrokeGrid);
                worse.SMaskWork = Math.Max(a.SMaskWork, b.SMaskWork);
                worse.SMaskCells = a.SMaskCells.Max(b.SMaskCells);
                worse.ClipOps = Math.Max(a.ClipOps, b.ClipOps);
                worse.FillColorCost = Math.Max(a.FillColorCost, b.FillColorCost);
                worse.StrokeColorCost = Math.Max(a.StrokeColorCost, b.StrokeColorCost);
                return worse;
            }

            private Grid? Finer(Grid? a, Grid? b)
            {
                if (a == null || b == null || ReferenceEquals(a, b)) return a ?? b;
                double Weight(Grid grid)
                {
                    var (cells, drawn) = grid.Over(scan._pageWidth, scan._pageHeight);
                    return cells + 1000 * drawn;
                }
                return Weight(b) > Weight(a) ? b : a;
            }

            /// <summary>
            /// After an inline image: an operator that PDFium may have skipped takes nothing back, the costliest state so far stays.
            /// Behind the last place where an image can end (<paramref name="certain"/>) none is skipped, and what is set there holds.
            /// </summary>
            private void Settle(bool certain, ref bool changed)
            {
                var now = State();
                var worst = Worse(_worst, now);
                changed |= worst.Glyph > _worst.Glyph || worst.FillPatWork > _worst.FillPatWork || worst.StrokePatWork > _worst.StrokePatWork
                    || worst.SMaskWork > _worst.SMaskWork || worst.FillColorCost > _worst.FillColorCost || worst.StrokeColorCost > _worst.StrokeColorCost
                    || !ReferenceEquals(worst.FillGrid, _worst.FillGrid) || !ReferenceEquals(worst.StrokeGrid, _worst.StrokeGrid)
                    || worst.LineWidth > _worst.LineWidth || (worst.Dashed && (!_worst.Dashed || worst.DashPeriod < _worst.DashPeriod));
                _worst = worst;
                if (!certain) Restore(worst);
            }

            private GState _worst;
            private Cells _glyphCells, _sMaskCells;

            /// <summary>How many streams are drawn inside one another in this one.</summary>
            public int Highest;

            private Cost Nested(Cost cost)
            {
                Tiling |= cost.Tiling;
                Highest = Math.Max(Highest, cost.Height);
                return cost;
            }

            private readonly Document _document = scan._document;
            private long _work;
            public bool Tiling;

            // the graphics state that matters: transform, stroke, font, active patterns, soft mask, clips, tint cost
            private Matrix _ctm = Matrix.Identity;
            private List<GState>? _saved;
            private long _glyph;
            private double _fontSize = 1, _textMatrix = 1, _stretch = 1, _stretchLargest = 1;
            private double _lineWidth = 1, _dashPeriod = 1;
            private bool _dashed;
            private long _fillPatWork, _strokePatWork, _sMaskWork, _clipOps, _pathOps, _fillColorCost, _strokeColorCost;
            private Grid? _fillGrid, _strokeGrid;
            private List<Dict>? _tilingFonts;

            // after the first inline image
            private bool _uncertain;
            private double _smallest = 1;

            // painted area: the transform kept apart from the one above, and the box of the path being built
            private Matrix _area = Matrix.Identity;
            private List<Matrix>? _areaSaved;
            private double _left = double.PositiveInfinity, _top = double.PositiveInfinity, _right = double.NegativeInfinity, _bottom = double.NegativeInfinity;
            private double _textLargest = 1;
            private object? _fontValue;

            /// <summary>Work of painting an area of <paramref name="units"/> square units of this stream, as a share of the page.</summary>
            private long Paint(double units)
            {
                var scaleNow = stretch * _area.Stretch;
                var share = units * scaleNow * scaleNow / Math.Max(scan._pageWidth * scan._pageHeight, 1);
                if (!(share < 1)) share = 1;   // never more than the page (and NaN, infinity: the page)
                return (long)Math.Ceiling(share * PaintWorkPerPage);
            }

            private void Extend(double x, double y)
            {
                if (!double.IsFinite(x) || !double.IsFinite(y)) { _left = _top = double.NegativeInfinity; _right = _bottom = double.PositiveInfinity; return; }
                if (x < _left) _left = x;
                if (x > _right) _right = x;
                if (y < _top) _top = y;
                if (y > _bottom) _bottom = y;
            }

            /// <summary>What every painting costs besides its area; <paramref name="extent"/> is the diagonal of what is painted, in units of this stream.</summary>
            private long PaintExtras(bool fill, bool stroke, double extent = double.PositiveInfinity)
            {
                long extra = _clipOps + _sMaskWork;
                if (_sMaskCells.Any) scan.Charge(_sMaskCells);
                var onPage = extent * stretch * _area.Stretch;
                if (fill) extra += _fillPatWork + (_fillGrid != null ? scan.ChargePatternCells(_fillGrid, onPage) : 0);
                if (stroke) extra += _strokePatWork + (_strokeGrid != null ? scan.ChargePatternCells(_strokeGrid, onPage) : 0);
                return extra;
            }

            /// <summary>Painting the path built so far, then starting a new one.</summary>
            private long PaintPath(bool fill, bool stroke)
            {
                long cost = 0;
                double extent = 0;
                if (_right >= _left && _bottom >= _top)
                {
                    var w = _right - _left;
                    var h = _bottom - _top;
                    extent = Math.Sqrt(w * w + h * h) + (stroke ? 2 * Math.Abs(_lineWidth) : 0);
                    if (fill) cost += Paint(w * h);
                    if (stroke)
                    {
                        var lw = double.IsFinite(_lineWidth) ? Math.Min(Math.Abs(_lineWidth), 1e6) : 1e6;
                        var expanded = (w + lw) * (h + lw);
                        cost += Paint(expanded);
                        if (_dashed)
                        {
                            var perim = (2 * (w + h)) * stretch * _area.Stretch;
                            var period = Math.Max(_dashPeriod * stretch * _area.Stretch, 0.01);
                            var dashes = perim / period;
                            if (!double.IsFinite(dashes) || dashes > MaxPageWork) cost = MaxPageWork + 1;
                            else cost += (long)dashes;
                        }
                    }
                }
                _left = _top = double.PositiveInfinity;
                _right = _bottom = double.NegativeInfinity;
                _pathOps = 0;
                return cost + PaintExtras(fill, stroke, extent);
            }

            private void ClearPath()
            {
                _left = _top = double.PositiveInfinity;
                _right = _bottom = double.NegativeInfinity;
                _pathOps = 0;
            }
            private Queue<int>? _starts;
            private BitArray? _reached;
            private int _reachedFrom;

            private double Shrink => _uncertain ? _smallest : _ctm.Shrink;

            public long Run()
            {
                _worst = State();
                Pass(start, first: true);
                while (_starts is { Count: > 0 })
                {
                    var from = _starts.Dequeue();
                    // what such a pass reads is read a second time: it counts towards what may be read for a page
                    if (from < end && !_reached![from - _reachedFrom]) _document.Charge(Pass(from, first: false) - from);
                }
                return _work;
            }

            /// <summary>The next "EI" at or after <paramref name="from"/> that ends a word.</summary>
            private int Candidate(int from)
            {
                while (from < end)
                {
                    var at = data.AsSpan(from, end - from).IndexOf("EI"u8);
                    if (at < 0) break;
                    at += from;
                    if (at + 2 >= end || Class[data[at + 2]] != Regular) return at;
                    from = at + 1;
                }
                return int.MaxValue;
            }

            private double NumArg(Span<int> numberAt, int numbers, int backFromEnd) =>
                backFromEnd <= numbers ? Number(data, numberAt[(numbers - backFromEnd) & 7], end) : 0;

            /// <summary>Reads operators from a position on; returns where it stopped.</summary>
            private int Pass(int position, bool first)
            {
                int nameStart = -1, nameEnd = 0, numbers = 0, arrayDepth = 0, arrayNumbers = 0;
                double arrayNumberSum = 0;
                long textBytes = 0;
                string? stringOperand = null;
                List<byte>? stringBuf = null;
                Span<int> numberAt = stackalloc int[8];
                var image = false;
                // whether this pass changed the state kept at its worst: what was read before it is then read again
                var changed = false;
                var candidate = first ? int.MaxValue : Candidate(position);
                if (!first)
                {
                    Restore(_worst);
                    _saved?.Clear();
                }
                // the inline image being read: its size and colour space, and which of them the next operand is
                double imageWidth = 0, imageHeight = 0;
                string? imageColors = null;
                var imageKey = (byte)0;
                while (true)
                {
                    while (position < end && Class[data[position]] == White) position++;
                    if (_uncertain)
                    {
                        // places inside the token just read where PDFium may be reading operators from
                        while (candidate < position)
                        {
                            Enqueue(candidate + 2, position);
                            candidate = Candidate(candidate + 1);
                        }
                        if (candidate == position) candidate = Candidate(position + 1);
                        if (_reached != null && position < end)
                        {
                            if (_reached[position - _reachedFrom])
                            {
                                // in step with an earlier pass, and nothing in hand that the next operator would take
                                if (!first && !changed && !image && nameStart < 0 && stringOperand == null && numbers == 0 && textBytes == 0) return position;
                            }
                            else _reached[position - _reachedFrom] = true;
                        }
                    }
                    if (position >= end) return end;
                    var b = data[position];
                    if (Class[b] == Delimiter)
                    {
                        switch (b)
                        {
                            case (byte)'%':
                                while (position < end && data[position] is not (10 or 13)) position++;
                                break;
                            case (byte)'/':
                                nameStart = ++position;
                                while (position < end && Class[data[position]] == Regular) position++;
                                nameEnd = position;
                                stringOperand = null;
                                if (arrayDepth > 0) textBytes += nameEnd - nameStart;
                                else if (image)
                                {
                                    var key = NameText(data, nameStart, nameEnd);
                                    if (imageKey == 'C') imageColors = key;
                                    imageKey = key switch { "W" or "Width" => (byte)'W', "H" or "Height" => (byte)'H', "CS" or "ColorSpace" when imageKey != 'C' => (byte)'C', _ => 0 };
                                }
                                break;
                            case (byte)'(':
                                stringBuf ??= [];
                                stringBuf.Clear();
                                var litLen = SkipLiteral(data, ref position, end, stringBuf, maxInto: 255);
                                textBytes += litLen;
                                nameStart = -1;      // the last operand is the one an operator takes
                                stringOperand = litLen is > 0 and <= 254 ? System.Text.Encoding.Latin1.GetString(stringBuf.ToArray()) : null;
                                break;
                            case (byte)'<' when position + 1 < end && data[position + 1] == '<':
                                position += 2;
                                break;
                            case (byte)'<':
                                stringBuf ??= [];
                                stringBuf.Clear();
                                var hexLen = SkipHex(data, ref position, end, stringBuf, maxInto: 255);
                                textBytes += hexLen;
                                nameStart = -1;
                                stringOperand = hexLen is > 0 and <= 254 ? System.Text.Encoding.Latin1.GetString(stringBuf.ToArray()) : null;
                                break;
                            case (byte)'>' when position + 1 < end && data[position + 1] == '>':
                                position += 2;
                                break;
                            case (byte)'[':
                                if (arrayDepth == 0) { arrayNumbers = 0; arrayNumberSum = 0; }
                                arrayDepth++;
                                position++;
                                break;
                            case (byte)']':
                                if (arrayDepth > 0) arrayDepth--;
                                position++;
                                break;
                            default:
                                position++;
                                break;
                        }
                        continue;
                    }
                    var word = position;
                    var numeric = true;
                    for (; position < end && Class[data[position]] == Regular; position++) numeric &= IsNumeric(data[position]);
                    if (numeric)
                    {
                        numberAt[numbers++ & 7] = word;
                        if (image && imageKey != 0)
                        {
                            if (imageKey == 'W') imageWidth = Math.Max(imageWidth, Number(data, word, position));
                            if (imageKey == 'H') imageHeight = Math.Max(imageHeight, Number(data, word, position));
                            imageKey = 0;
                        }
                        if (arrayDepth > 0)
                        {
                            arrayNumbers++;
                            arrayNumberSum += Math.Abs(Number(data, word, position));
                        }
                        continue;
                    }
                    var wordSpan = data.AsSpan(word, position - word);
                    if (arrayDepth > 0)
                    {
                        textBytes += wordSpan.Length;
                        continue;
                    }
                    // boolean/null keywords are operands (e.g. "/IM true" in an inline image), not operators
                    if (wordSpan.SequenceEqual("true"u8) || wordSpan.SequenceEqual("false"u8) || wordSpan.SequenceEqual("null"u8))
                        continue;

                    // an operator
                    if ((++scan._scanned & 255) == 0) Guard.Check();
                    if (scan._scanned > MaxScannedOperators) throw TooMuch();
                    long nested = 0;
                    var wasImage = image;
                    image = false;
                    var length = position - word;
                    var second = length > 1 ? data[word + 1] : (byte)0;
                    var certain = !_uncertain || candidate == int.MaxValue;
                    string? OperandName() => nameStart >= 0 ? NameText(data, nameStart, nameEnd) : stringOperand;

                    // the painted area, before the operators that matter for the rest
                    switch (b)
                    {
                        case (byte)'r' when length == 2 && second == 'e':
                            {
                                double x = NumArg(numberAt, numbers, 4), y = NumArg(numberAt, numbers, 3);
                                double w = NumArg(numberAt, numbers, 2), h = NumArg(numberAt, numbers, 1);
                                Extend(x, y);
                                Extend(x + w, y + h);
                                _pathOps += 4;
                                break;
                            }
                        case (byte)'m' or (byte)'l' when length == 1:
                        case (byte)'v' or (byte)'y' when length == 1:
                        case (byte)'c' when length == 1:
                            {
                                var points = b == (byte)'c' ? 3 : b is (byte)'v' or (byte)'y' ? 2 : 1;
                                for (var i = points; i >= 1; i--)
                                    Extend(NumArg(numberAt, numbers, 2 * i), NumArg(numberAt, numbers, 2 * i - 1));
                                _pathOps += points;
                                break;
                            }
                        case (byte)'W' when length == 1 || (length == 2 && second == '*'):
                            _clipOps = Math.Min(MaxPageWork, _clipOps + Math.Max(1, _pathOps));
                            break;
                        case (byte)'w' when length == 1:
                            _lineWidth = NumArg(numberAt, numbers, 1);
                            break;
                        case (byte)'d' when length == 1:
                            _dashed = arrayNumbers > 0 && arrayNumberSum > 0;
                            _dashPeriod = arrayNumberSum > 0 ? arrayNumberSum : 1;
                            break;
                        case (byte)'f' or (byte)'F' when length == 1 || (length == 2 && second == '*' && b == (byte)'f'):
                            nested += PaintPath(fill: true, stroke: false);
                            break;
                        case (byte)'S' or (byte)'s' when length == 1:
                            nested += PaintPath(fill: false, stroke: true);
                            break;
                        case (byte)'B' or (byte)'b' when length == 1 || (length == 2 && second == '*'):
                            nested += PaintPath(fill: true, stroke: true);
                            break;
                        case (byte)'n' when length == 1:
                            ClearPath();
                            break;
                        case (byte)'s' when length == 2 && second == 'h':
                            {
                                var shName = OperandName();
                                nested += (shName != null ? scan.ShadingCost(scan.Find(resources, "Shading", shName), resources, stretch * _area.Stretch) : PaintWorkPerPage) + PaintExtras(fill: false, stroke: false);
                                break;
                            }
                        case (byte)'c' when length == 2 && second == 'm':
                            {
                                var nextArea = Operands(numberAt, numbers).Then(_area);
                                if (!_uncertain || nextArea.Stretch >= _area.Stretch) _area = nextArea;
                                break;
                            }
                        case (byte)'q' when length == 1:
                            _areaSaved ??= [];
                            if (_areaSaved.Count < 65536) _areaSaved.Add(_area);
                            break;
                        case (byte)'Q' when length == 1 && _areaSaved is { Count: > 0 }:
                            {
                                var restored = _areaSaved[_areaSaved.Count - 1];
                                _areaSaved.RemoveAt(_areaSaved.Count - 1);
                                if (!_uncertain || restored.Stretch >= _area.Stretch) _area = restored;
                                break;
                            }
                        case (byte)'T' when length == 2 && second == 'm':
                            _textLargest = Math.Max(_textLargest, Math.Min(Operands(numberAt, numbers).Stretch, 1e6));
                            break;
                        case (byte)'E' when length == 2 && second == 'I' && wasImage:
                        case (byte)'I' when length == 2 && second == 'D' && wasImage:
                            break;
                    }
                    if (b == (byte)'I' && length == 2 && second == 'D' && wasImage)
                    {
                        // an inline image fills the unit square
                        var colors = imageColors == null ? null : scan.Find(resources, "ColorSpace", imageColors) ?? imageColors;
                        nested += Math.Max(Paint(1), PixelCost(imageWidth, imageHeight, colors, bits: 8)) + PaintExtras(fill: false, stroke: false);
                    }

                    switch (b)
                    {
                        case (byte)'D' when length == 2 && second == 'o':
                            if (OperandName() is { } xName) nested += XObject(xName);
                            break;
                        case (byte)'c' when length == 2 && second == 's':
                            {
                                var csName = OperandName();
                                if (csName != "Pattern") { _fillPatWork = 0; _fillGrid = null; }
                                _fillColorCost = ColorCost(csName);
                                break;
                            }
                        case (byte)'C' when length == 2 && second == 'S':
                            {
                                var csName = OperandName();
                                if (csName != "Pattern") { _strokePatWork = 0; _strokeGrid = null; }
                                _strokeColorCost = ColorCost(csName);
                                break;
                            }
                        case (byte)'g' when length == 1:
                        case (byte)'r' when length == 2 && second == 'g':
                        case (byte)'k' when length == 1:
                            _fillPatWork = 0; _fillGrid = null; _fillColorCost = 0;
                            break;
                        case (byte)'G' when length == 1:
                        case (byte)'R' when length == 2 && second == 'G':
                        case (byte)'K' when length == 1:
                            _strokePatWork = 0; _strokeGrid = null; _strokeColorCost = 0;
                            break;
                        case (byte)'s' when length == 2 && second == 'c':
                            nested += (long)(_fillColorCost / EvaluationsPerWork);
                            break;
                        case (byte)'S' when length == 2 && second == 'C':
                            nested += (long)(_strokeColorCost / EvaluationsPerWork);
                            break;
                        case (byte)'s' when length == 3 && second == 'c' && data[word + 2] == 'n':
                            nested += (long)(_fillColorCost / EvaluationsPerWork);
                            if (OperandName() is { } fillPat) nested += Pattern(fillPat, stroking: false);
                            break;
                        case (byte)'S' when length == 3 && second == 'C' && data[word + 2] == 'N':
                            nested += (long)(_strokeColorCost / EvaluationsPerWork);
                            if (OperandName() is { } strokePat) nested += Pattern(strokePat, stroking: true);
                            break;
                        case (byte)'g' when length == 2 && second == 's':
                            if (OperandName() is { } gsName) nested += GraphicsState(gsName, ref changed);
                            break;
                        case (byte)'T' when length == 2 && second == 'f':
                            Size(numbers > 0 ? Math.Abs(Number(data, numberAt[(numbers - 1) & 7], end)) : 0, ref changed);
                            if (OperandName() is { } fontName) Font(scan.Find(resources, "Font", fontName), ref changed);
                            break;
                        case (byte)'T' when length == 2 && second is (byte)'j' or (byte)'J':
                        case (byte)'\'' or (byte)'"' when length == 1:
                            {
                                var effectiveBytes = textBytes > 0 ? textBytes : (nameStart >= 0 ? nameEnd - nameStart : 0);
                                nested += Text(effectiveBytes, certain, ref changed);
                                break;
                            }
                        case (byte)'T' when length == 2 && second == 'm':
                            Lower(ref _textMatrix, Operands(numberAt, numbers).Shrink, ref changed);
                            break;
                        case (byte)'T' when length == 2 && second == 'z' && numbers >= 1:
                            {
                                var tz = Math.Abs(Number(data, numberAt[(numbers - 1) & 7], end)) / 100;
                                Lower(ref _stretch, tz, ref changed);
                                if (double.IsFinite(tz) && tz > _stretchLargest) _stretchLargest = Math.Min(tz, 1e6);
                                break;
                            }
                        case (byte)'c' when length == 2 && second == 'm':
                            var matrix = Operands(numberAt, numbers);
                            if (!_uncertain) _ctm = matrix.Then(_ctm);
                            else if (matrix.Shrink is > 0 and < 1)
                            {
                                // what is restored and what is not depends on what PDFium skipped: every reduction is kept
                                _smallest = Math.Max(_smallest * matrix.Shrink, 1e-300);
                                changed = true;
                            }
                            break;
                        case (byte)'q' when length == 1 && certain:
                            _saved ??= [];
                            if (_saved.Count >= 65536) throw new ResourceLimitExceededException("The PDF page saves its graphics state too many times.");
                            _saved.Add(State());
                            break;
                        case (byte)'Q' when length == 1 && certain && _saved is { Count: > 0 }:
                            Restore(_saved[_saved.Count - 1]);
                            _saved.RemoveAt(_saved.Count - 1);
                            break;
                        case (byte)'Q' when length == 1 && certain && _uncertain:
                            Restore(_worst);   // to a state from before the image: any that was seen
                            break;
                        case (byte)'B' when length == 2 && second == 'I':
                            image = true;
                            (imageWidth, imageHeight, imageColors, imageKey) = (0, 0, null, 0);
                            if (_uncertain) break;
                            // any state that is saved can be the one that counts from here on
                            _worst = State();
                            foreach (var state in _saved ?? [])
                            {
                                _worst = Worse(state, _worst);
                                if (state.FontValue is Dict saved) Remember(saved);
                            }
                            if (_fontValue is Dict current) Remember(current);
                            // from here on PDFium may be anywhere further on
                            _smallest = double.PositiveInfinity;
                            foreach (var state in (_saved ?? []).Select(s => s.Ctm).Append(_ctm))
                            {
                                if (state.Shrink is > 0 and var shrink && shrink < _smallest) _smallest = shrink;
                            }
                            if (double.IsInfinity(_smallest)) _smallest = 1;
                            _uncertain = true;
                            _saved?.Clear();
                            Restore(_worst);
                            candidate = Candidate(position);
                            break;
                        case (byte)'I' when length == 2 && second == 'D' && wasImage:
                            // the data of the image: one separator, then bytes up to the first place where it can end
                            if (position < end && Class[data[position]] == White) position++;
                            while (candidate < position) candidate = Candidate(position);
                            position = candidate == int.MaxValue ? end : candidate + 2;
                            candidate = candidate == int.MaxValue ? candidate : Candidate(candidate + 1);
                            break;
                    }
                    // operators that only build a path leave the state as it is
                    if (_uncertain && !(length == 1 && b is (byte)'m' or (byte)'l' or (byte)'c' or (byte)'v' or (byte)'y' or (byte)'h')) Settle(certain, ref changed);
                    _work += 1 + nested;
                    if (_work > MaxPageWork || nested > MaxPageWork) throw TooMuch();
                    nameStart = -1;
                    stringOperand = null;
                    textBytes = 0;
                    numbers = 0;
                    arrayNumbers = 0;
                    arrayNumberSum = 0;
                }
            }

            private void Enqueue(int from, int position)
            {
                if (_reached == null)
                {
                    _reached = new BitArray(end - from + 1);
                    _reachedFrom = from;
                    _starts = new Queue<int>();
                    if (position < end) _reached[position - from] = true;
                }
                if (!_reached[from - _reachedFrom])
                {
                    if (_starts!.Count >= 100_000) throw TooMuch();
                    _starts.Enqueue(from);
                }
            }

            /// <summary>The matrix that the last six numbers before an operator are (missing leading operands default to 0).</summary>
            private Matrix Operands(Span<int> numberAt, int numbers) => new(
                NumArg(numberAt, numbers, 6), NumArg(numberAt, numbers, 5),
                NumArg(numberAt, numbers, 4), NumArg(numberAt, numbers, 3));

            /// <summary>Keeps the smallest factor seen; text drawn at no size at all draws nothing.</summary>
            private static void Lower(ref double factor, double value, ref bool changed)
            {
                if (!(value > 0) || value >= factor) return;
                factor = value;
                changed = true;
            }

            private void Size(double size, ref bool changed)
            {
                if (size > _fontLargest) _fontLargest = size;
                if (!_uncertain && _tilingFonts == null) _fontSize = size > 0 ? size : _fontSize;
                else Lower(ref _fontSize, size, ref changed);
            }

            private long ImagePixelCost(Dict imageDict)
            {
                long Pixels(Dict dict) => PixelCost(_document.AsNumber(dict.Get("Width")) ?? 0, _document.AsNumber(dict.Get("Height")) ?? 0,
                    dict.Get("ColorSpace"), _document.AsNumber(dict.Get("BitsPerComponent")) ?? 8);
                var cost = Pixels(imageDict);
                // both kinds of mask are images of their own, of any size; /Mask can also be an array of colours
                foreach (var key in new[] { "SMask", "Mask" })
                    if (_document.Resolve(imageDict.Get(key)) is PdfStream mask) cost += Pixels(mask.Dict);
                return cost;
            }

            /// <summary>
            /// Work of the pixels of an image, all of which are read however small it is drawn. A colour of up to 8 bits is
            /// looked up; any other goes through the function of its colour space pixel by pixel (measured: 1 s for a
            /// million pixels and 800 bytes of function).
            /// </summary>
            private long PixelCost(double width, double height, object? colorSpace, double bits)
            {
                if (!(width > 0 && height > 0)) return 0;
                var pixels = width * height;
                var work = pixels / 1000;
                if (colorSpace != null && scan.ColorSpaceCost(colorSpace, resources) is > 0 and var color)
                    work += ((scan.Components(colorSpace) ?? 4) * bits <= 8 ? Math.Min(pixels, 256) : pixels) * (0.05 + 0.0018 * color);
                return (long)Math.Min(work, MaxPageWork + 1);
            }

            /// <summary>What setting one colour takes in the colour space that a name selects.</summary>
            private long ColorCost(string? name) => name == null ? 0 : scan.ColorSpaceCost(scan.Find(resources, "ColorSpace", name) ?? name, resources);

            private long XObject(string name)
            {
                if (scan.Find(resources, "XObject", name) is not PdfStream form) return 0;
                var subtype = _document.AsNameOrString(form.Dict.Get("Subtype"));
                if (subtype == "Image") return Math.Max(Paint(1), ImagePixelCost(form.Dict)) + PaintExtras(fill: false, stroke: false);
                if (subtype != "Form") return 0;
                var matrix = scan.MatrixOf(form.Dict.Get("Matrix"));
                var measure = scan.Stream(form, resources, scale * Shrink * matrix.Shrink, stretch * _area.Stretch * matrix.Stretch);
                Nested(measure);
                return measure.Work + PaintExtras(fill: false, stroke: false);
            }

            /// <summary>Selecting a named pattern (tiling or shading): validates immediately and saves cost for every paint.</summary>
            private long Pattern(string name, bool stroking)
            {
                var resolved = scan.Find(resources, "Pattern", name);
                var dict = resolved switch { Dict d => d, PdfStream s => s.Dict, _ => null };
                if (dict == null) return 0;
                if (_document.AsNumber(dict.Get("PatternType")) == 2)
                {
                    var shCost = scan.ShadingCost(dict.Get("Shading"), resources, stretch * scan.MatrixOf(dict.Get("Matrix")).Stretch);
                    if (stroking) { _strokePatWork = shCost; _strokeGrid = null; }
                    else { _fillPatWork = shCost; _fillGrid = null; }
                    return shCost;
                }
                if (resolved is not PdfStream pattern) return 0;
                // a pattern is laid out in the space of the page (or of the form it is used in), not in the current one
                var mat = scan.MatrixOf(pattern.Dict.Get("Matrix"));
                var size = scale * mat.Shrink;
                var grid = scan.Tiling(pattern.Dict, size);
                Tiling = true;
                var work = Nested(scan.Stream(pattern, resources, size, stretch * mat.Stretch, draws: false)).Work;
                if (stroking) { _strokePatWork = work; _strokeGrid = grid; }
                else { _fillPatWork = work; _fillGrid = grid; }
                return work;
            }

            /// <summary>A graphics state dictionary: sets soft mask (charged on every paint) and optionally selects a font.</summary>
            private long GraphicsState(string name, ref bool changed)
            {
                if (scan.Find(resources, "ExtGState", name) is not Dict state) return 0;
                if (_document.Resolve(state.Get("Font")) is List<object?> { Count: >= 2 } font)
                {
                    Size(Math.Abs(_document.AsNumber(font[1]) ?? 0), ref changed);
                    var fontTarget = _document.Resolve(font[0]);
                    if (fontTarget is string or byte[])
                    {
                        var fName = _document.AsNameOrString(fontTarget);
                        fontTarget = fName != null ? scan.Find(resources, "Font", fName) : null;
                    }
                    Font(fontTarget, ref changed);
                }
                if (_document.AsNumber(state.Get("LW")) is { } lineWidth) _lineWidth = lineWidth;
                if (_document.Resolve(state.Get("D")) is List<object?> { Count: >= 1 } dash && _document.Resolve(dash[0]) is List<object?> dashes)
                {
                    var period = dashes.Sum(length => Math.Abs(_document.AsNumber(length) ?? 0));
                    _dashed = period > 0;
                    _dashPeriod = period > 0 ? period : 1;
                }
                if (state.ContainsKey("BM") || _document.AsNumber(state.Get("ca")) is < 1 || _document.AsNumber(state.Get("CA")) is < 1) scan._transparent = true;
                if (state.ContainsKey("SMask"))
                {
                    var smaskObj = _document.Resolve(state.Get("SMask"));
                    if (smaskObj is string s && s == "None")
                    {
                        _sMaskWork = 0;
                        _sMaskCells = default;
                        return 0;
                    }
                    if (_document.AsDict(smaskObj) is { } mask && _document.Resolve(mask.Get("G")) is PdfStream group)
                    {
                        var groupMatrix = scan.MatrixOf(group.Dict.Get("Matrix"));
                        var measure = scan.Stream(group, resources, scale * Shrink * groupMatrix.Shrink, stretch * _area.Stretch * groupMatrix.Stretch, draws: false);
                        Nested(measure);
                        scan._transparent = true;
                        _sMaskWork = measure.Work;
                        _sMaskCells = measure.Cells;
                        return measure.Work;
                    }
                }
                return 0;
            }

            private void Font(object? value, ref bool changed)
            {
                var font = value switch { Dict dict => dict, PdfStream stream => stream.Dict, _ => null };
                _fontValue = font;
                var glyph = font == null ? default : scan.Glyph(font, resources, GlyphScale, GlyphStretch);
                Nested(glyph);
                // drawn smaller later, its patterns repeat more often: it is measured again when text is shown. After an
                // inline image any font seen can be the one in use
                if (glyph.Tiling || (_uncertain && glyph.Work > 0)) Remember(font!);
                _glyph = glyph.Work;
                _glyphCells = glyph.Cells;
            }

            private void Remember(Dict font)
            {
                _tilingFonts ??= [];
                if (_tilingFonts.Contains(font) || _document.AsNameOrString(font.Get("Subtype")) != "Type3") return;
                if (_tilingFonts.Count >= 1024) throw TooMuch();
                _tilingFonts.Add(font);
            }

            private double GlyphScale => scale * Shrink * Math.Min(_fontSize, 1e6) * _textMatrix * _stretch;

            /// <summary>The largest scale a glyph may be drawn at: the font size, the largest text matrix and horizontal scaling seen, the transform.</summary>
            private double GlyphStretch => stretch * _area.Stretch * Math.Min(Math.Max(_fontSize, _fontLargest), 1e6) * _textLargest * _stretchLargest;

            private double _fontLargest = 1;

            /// <summary>Showing text: Type 3 glyphs charge their procedure; ordinary fonts charge glyph count and rendered area.</summary>
            private long Text(long bytes, bool certain, ref bool changed)
            {
                if (_tilingFonts != null)
                {
                    _work += _tilingFonts.Count / 8;
                    foreach (var font in _tilingFonts)
                    {
                        var glyph = scan.Glyph(font, resources, GlyphScale, GlyphStretch);
                        if (certain) continue;
                        _glyphCells = _glyphCells.Max(glyph.Cells);
                        if (glyph.Work > _glyph)
                        {
                            _glyph = glyph.Work;
                            changed = true;
                        }
                    }
                }
                // a Type 3 glyph is measured again at the size it is shown at now (cheap when it is not larger than before)
                if (_fontValue is Dict type3 && _document.AsNameOrString(type3.Get("Subtype")) == "Type3")
                {
                    var now = scan.Glyph(type3, resources, GlyphScale, GlyphStretch);
                    if (now.Work > _glyph) _glyph = now.Work;
                    _glyphCells = _glyphCells.Max(now.Cells);
                }
                if (bytes <= 0) return 0;
                long cost;
                if (_glyphCells.Any) scan.Charge(_glyphCells.Times(bytes));
                if (_glyph > 0)
                    cost = bytes > MaxPageWork ? MaxPageWork + 1 : _glyph * bytes;
                else
                {
                    var pageArea = Math.Max(scan._pageWidth * scan._pageHeight, 1);
                    var em = GlyphStretch;
                    var glyphArea = 0.5 * em * em;
                    var sharePerGlyph = double.IsFinite(glyphArea) ? Math.Min(1.0, glyphArea / pageArea) : 1.0;
                    cost = bytes > MaxPageWork ? MaxPageWork + 1 : bytes + (long)Math.Ceiling(Math.Min(bytes, MaxPageWork) * sharePerGlyph * PaintWorkPerPage);
                }
                return cost + PaintExtras(fill: true, stroke: false);
            }
        }
    }
}
