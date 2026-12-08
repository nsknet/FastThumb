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
    /// loop that neither cancellation nor a deadline can interrupt.
    /// </summary>
    private const double MaxPatternCells = 50e6, MaxDrawnPatternCells = 50e3;

    /// <summary>Refuses a PDF whose first <paramref name="maxPages"/> pages cannot be shown to stay within the limits.</summary>
    /// <exception cref="ResourceLimitExceededException">A page takes too much work, or draws itself.</exception>
    /// <exception cref="UnsupportedFormatException">The PDF needs a password.</exception>
    /// <exception cref="InvalidDocumentException">The PDF cannot be read.</exception>
    public static void Check(byte[] pdf, int maxPages)
    {
        if (maxPages <= 0) return;
        // The file as PDFium is believed to read it. When its cross-reference table cannot be used, the objects are
        // collected from the file itself, and a damaged or crafted file can then be read in more than one way (see
        // Document.Rebuild). Which way PDFium takes is not certain, so the pages are measured in each: one page that
        // is too much refuses the file, and the file is unreadable only when it is so in every reading.
        var first = new Reading();
        var failure = Attempt(pdf, maxPages, first);
        var read = failure == null;
        if (first.ScanDiffers)
        {
            var second = new Reading { ByBytes = true };
            read |= Attempt(pdf, maxPages, second) == null;
            if (second.Conflicts) read |= Attempt(pdf, maxPages, new Reading { ByBytes = true, DirectWins = true }) == null;
        }
        if (first.Conflicts) read |= Attempt(pdf, maxPages, new Reading { DirectWins = true }) == null;
        if (!read) throw failure!;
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
    private static InvalidDocumentException? Attempt(byte[] pdf, int maxPages, Reading reading)
    {
        try
        {
            new Scan(new Document(pdf, reading)).Pages(maxPages);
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

    /// <summary>A name as text, one character per byte, with its #xx escapes decoded.</summary>
    private static string NameText(byte[] data, int start, int end)
    {
        var length = end - start;
        Span<char> text = length <= 128 ? stackalloc char[length] : new char[length];
        var n = 0;
        for (var i = start; i < end; i++)
        {
            var b = data[i];
            if (b == '#' && i + 2 < end + 0 && Hex(data[i + 1]) >= 0 && Hex(data[i + 2]) >= 0)
            {
                b = (byte)(Hex(data[i + 1]) << 4 | Hex(data[i + 2]));
                i += 2;
            }
            text[n++] = (char)b;
        }
        return text.Slice(0, n).ToString();
    }

    /// <summary>Skips a literal string that starts at <paramref name="position"/>; returns how many bytes it holds.</summary>
    private static int SkipLiteral(byte[] data, ref int position, int end, List<byte>? into = null)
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
            into?.Add(b);
        }
        position = i;
        return count;
    }

    /// <summary>Skips a hexadecimal string that starts at <paramref name="position"/>; returns how many bytes it holds.</summary>
    private static int SkipHex(byte[] data, ref int position, int end, List<byte>? into = null)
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
            else into?.Add((byte)(high << 4 | value));
        }
        if ((digits & 1) != 0) into?.Add((byte)(high << 4));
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
                switch (b)
                {
                    case (byte)'<' when next == '<':
                    case (byte)'[':
                        Position += b == '[' ? 1 : 2;
                        stack ??= [];
                        // where a dictionary expects a key, PDFium passes over whatever is not a name
                        if (stack.Count > 0 && stack[stack.Count - 1] is { Dict: not null, Key: null }) continue;
                        if (stack.Count >= MaxObjectDepth) return null;
                        stack.Add(b == '[' ? new Frame { Array = [] } : new Frame { Dict = [] });
                        continue;
                    case (byte)'>':
                    case (byte)']':
                        Position += b == '>' && next == '>' ? 2 : 1;
                        if (stack == null || stack.Count == 0) return null;
                        var top = stack[stack.Count - 1];
                        if (b == ']' ? top.Array == null : top.Dict == null) continue;   // not what is open: ignored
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
                        continue;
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
                            else value = null;
                        }
                        break;
                }
                if (stack == null || stack.Count == 0) return value;
                var open = stack[stack.Count - 1];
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
                    open.Dict![open.Key] = value;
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

        /// <summary>"12 0 R" where the word that starts at <paramref name="word"/> is the 12; the position is moved past it.</summary>
        private Ref? Reference(int word)
        {
            var i = word;
            long number = 0;
            for (; i < Position; i++)
            {
                if (!IsDigit(data[i]) || number > MaxObjectNumber) return null;
                number = number * 10 + (data[i] - '0');
            }
            i = Position;
            while (i < end && Class[data[i]] == White) i++;
            var generation = i;
            while (i < end && IsDigit(data[i])) i++;
            if (i == generation) return null;
            var gap = i;
            while (i < end && Class[data[i]] == White) i++;
            if (i == gap || i >= end || data[i] != 'R' || (i + 1 < end && Class[data[i + 1]] == Regular)) return null;
            Position = i + 1;
            return new Ref((int)number);
        }
    }

    // ---- document ----------------------------------------------------------------------------------------------

    /// <summary>The objects of a PDF: cross-reference table, object streams, decryption and stream filters.</summary>
    private sealed class Document
    {
        private const long Free = -1;

        private readonly byte[] _data;
        /// <summary>Where the header is: PDFium counts every offset in the file from there.</summary>
        private readonly int _base;
        /// <summary>Object number to offset in the file, to -2 - (object stream &lt;&lt; 32 | index), or to <see cref="Free"/>.</summary>
        private readonly Dictionary<int, long> _xref = [];
        private readonly Dictionary<int, object?> _objects = [];
        private readonly HashSet<int> _loading = [];
        private readonly Dictionary<int, ObjectStream?> _objectStreams = [];
        private readonly Dict _trailer = [];
        private readonly Dictionary<PdfStream, ArraySegment<byte>> _decoded = [];
        private long _decodedBytes, _objectStreamBytes, _readBytes;
        private bool _rebuilt;
        private readonly Reading _reading;
        private Crypt? _crypt;

        public readonly Dict Root;

        public Document(byte[] data, Reading reading)
        {
            _data = data;
            _reading = reading;
            _base = data.AsSpan(0, Math.Min(data.Length, 1024 + 4)).IndexOf("%PDF"u8);   // all that PDFium asks of a header
            if (_base < 0) throw Unreadable();
            bool read;
            try { read = ReadXref() && _trailer.ContainsKey("Root"); }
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
            if (_crypt is { EncryptMetadata: false } && Root.Get("Metadata") is Ref metadata) _crypt.Plain = metadata.Number;
        }

        /// <summary>Whether PDFium would count at least one page: it believes a positive /Count, and counts the kids otherwise.</summary>
        private bool HasPages(Dict root)
        {
            if (AsDict(root.Get("Pages")) is not { } pages) return false;
            if (!pages.ContainsKey("Kids") || AsNumber(pages.Get("Count")) > 0) return true;
            return Resolve(pages.Get("Kids")) is List<object?> kids && kids.Take(1024).Any(kid => AsDict(kid) != null);
        }

        // ---- objects ----

        public object? Resolve(object? value)
        {
            for (var hops = 0; value is Ref reference; hops++)
            {
                if (hops >= 32) return null;
                value = Load(reference.Number);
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

        private object? Load(int number)
        {
            if (_objects.TryGetValue(number, out var known)) return known;
            if (!_xref.TryGetValue(number, out var entry) || entry == Free) return null;
            // an object can need another to be read (a stream its /Length); a chain of those is not followed far
            if (_loading.Count >= 16 || !_loading.Add(number)) return null;
            object? value;
            try
            {
                if (entry >= 0) value = entry < _data.Length ? Indirect(number, (int)entry) : null;
                else
                {
                    var packed = -(entry + 2);
                    value = FromObjectStream(number, (int)(packed >> 32), (int)(packed & 0x7FFFFFFF), 0);
                }
            }
            finally { _loading.Remove(number); }
            _objects[number] = value;
            return value;
        }

        /// <summary>The object "number generation obj ..." at an offset; null when another object is there, as for PDFium.</summary>
        private object? Indirect(int number, int offset) => Indirect(number, offset, out _);

        private object? Indirect(int number, int offset, out int end)
        {
            var parser = new Parser(_data, offset, _data.Length);
            end = offset;
            parser.SkipWhite();
            if (!parser.Integer(out var found) || found != number) return null;
            parser.SkipWhite();
            if (!parser.Integer(out var generation)) return null;
            parser.SkipWhite();
            if (!parser.Keyword("obj"u8)) return null;
            var value = parser.Object();
            end = parser.Position;
            if (value is not Dict dict) return value;
            parser.SkipWhite();
            if (!parser.Keyword("stream"u8)) return value;
            var stream = Stream(dict, number, (int)Math.Min(generation, 65535), parser.Position);
            end = stream.Start + stream.Length;
            return stream;
        }

        private PdfStream Stream(Dict dict, int number, int generation, int start)
        {
            if (start < _data.Length && _data[start] == 13) start++;
            if (start < _data.Length && _data[start] == 10) start++;
            var length = -1;
            if (AsNumber(dict.Get("Length")) is { } declared && declared >= 0 && start + declared <= _data.Length)
            {
                var after = start + (int)declared;
                while (after < _data.Length && Class[_data[after]] == White) after++;
                if (_data.AsSpan(after).StartsWith("endstream"u8)) length = (int)declared;
            }
            if (length < 0)
            {
                // no length, or not the right one: the data ends at the next "endstream" or "endobj", whichever comes
                // first, as PDFium decides
                var rest = _data.AsSpan(start);
                length = rest.IndexOf("endstream"u8);
                var objectEnd = (length < 0 ? rest : rest.Slice(0, length)).IndexOf("endobj"u8);
                if (objectEnd >= 0) length = objectEnd;
                if (length < 0) length = rest.Length;
                if (length > 0 && rest[length - 1] == 10) length--;
                if (length > 0 && rest[length - 1] == 13) length--;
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

        private object? FromObjectStream(int number, int container, int index, int hops)
        {
            if (hops > 16 || ObjectStreamOf(container) is not { } stream) return null;
            if ((uint)index >= (uint)stream.Numbers.Length || stream.Numbers[index] != number) index = Array.IndexOf(stream.Numbers, number);
            if (index < 0)
            {
                // not in this one: the stream it extends may have it
                return stream.Source.Dict.Get("Extends") is Ref extends ? FromObjectStream(number, extends.Number, -1, hops + 1) : null;
            }
            var data = stream.Data;
            if (data == null)
            {
                var decoded = Decode(stream.Source);
                data = stream.Data = decoded.AsSpan().ToArray();
                Keep(data.Length);
            }
            var offset = (long)stream.First + stream.Offsets[index];
            return offset >= 0 && offset < data.Length ? new Parser(data, (int)offset, data.Length).Object() : null;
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
            // an object stream lies in the file itself, never in another object stream
            if (_xref.TryGetValue(number, out var entry) && entry >= 0 && Load(number) is PdfStream source
                && AsNumber(source.Dict.Get("N")) is { } n && AsNumber(source.Dict.Get("First")) is { } first && n >= 0 && first >= 0)
            {
                var data = Decode(source).AsSpan().ToArray();
                var head = new Parser(data, 0, (int)Math.Min(first, data.Length));
                var count = (int)Math.Min(n, data.Length / 2 + 1);
                var numbers = new List<int>();
                var offsets = new List<int>();
                for (var i = 0; i < count; i++)
                {
                    if ((i & 1023) == 0) Guard.Check();
                    head.SkipWhite();
                    if (!head.Integer(out var objectNumber)) break;
                    head.SkipWhite();
                    if (!head.Integer(out var offset)) break;
                    numbers.Add((int)Math.Min(objectNumber, int.MaxValue));
                    offsets.Add((int)Math.Min(offset, int.MaxValue / 2));
                }
                result = new ObjectStream(source, (int)Math.Min(first, int.MaxValue / 2), [.. numbers], [.. offsets]) { Data = data };
                Keep(data.Length);
            }
            _objectStreams[number] = result;
            return result;
        }

        // ---- cross-reference ----

        /// <summary>
        /// Reads the cross-reference sections the way PDFium does, so that both end up with the same object for a
        /// number: tables first and, if that fails, cross-reference streams. False when neither can be read: PDFium
        /// then scans the file for objects, and so does this reader.
        /// </summary>
        private bool ReadXref()
        {
            var tailStart = Math.Max(0, _data.Length - 4096 - 9);
            var at = _data.AsSpan(tailStart).LastIndexOf("startxref"u8);
            if (at < 0) return false;
            var parser = new Parser(_data, tailStart + at + 9, _data.Length);
            parser.SkipWhite();
            if (!parser.Integer(out var offset) || offset <= 0) return false;
            if (Tables(offset)) return true;
            _xref.Clear();
            _trailer.Clear();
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
        /// A chain of cross-reference tables. The trailers are followed from the newest to the oldest, then the tables
        /// are applied from the oldest to the newest, each followed by the cross-reference stream of a hybrid file.
        /// </summary>
        private bool Tables(long offset)
        {
            var sections = new List<KeyValuePair<int, Dict>>();
            var seen = new HashSet<long>();
            while (offset > 0)
            {
                Guard.Check();
                if (!seen.Add(offset) || seen.Count > 8192 || offset + _base >= _data.Length) return false;
                if (Table((int)(offset + _base), null) is not { } trailer) return false;
                sections.Add(new((int)(offset + _base), trailer));
                Remember(trailer);
                offset = (long)(AsNumber(trailer.Get("Prev")) ?? 0);
            }
            var entries = new List<(int Number, long Entry, int Generation)>();
            for (var i = sections.Count - 1; i >= 0; i--)
            {
                entries.Clear();
                if (Table(sections[i].Key, entries) == null) return false;
                foreach (var (number, entry, generation) in entries)
                {
                    // PDFium leaves an object of an object stream alone when a later table gives it an offset
                    if (entry != Free && generation == 0 && _xref.TryGetValue(number, out var known) && known < Free) continue;
                    _xref[number] = entry;
                }
                // a hybrid file: the objects hidden from old readers are free in the table and listed in a stream
                if (AsNumber(sections[i].Value.Get("XRefStm")) is > 0 and var hybrid && (hybrid + _base >= _data.Length || XrefStream((int)(hybrid + _base)) == null)) return false;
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
                if (!parser.Integer(out var first)) break;
                if (first >= MaxObjectNumber) return null;
                parser.SkipWhite();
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
                    entries.Add(((int)number, offset > 0 && offset + _base < _data.Length ? offset + _base : Free, (int)Number(_data, entry + 11, entry + 16)));
                }
            }
            parser.SkipWhite();
            return parser.Keyword("trailer"u8) ? parser.Object() as Dict : null;
        }

        /// <summary>A chain of cross-reference streams, from the newest to the oldest.</summary>
        private bool Streams(long offset)
        {
            var seen = new HashSet<long>();
            while (true)
            {
                Guard.Check();
                if (offset + _base >= _data.Length || !seen.Add(offset) || seen.Count > 8192) return false;
                if (XrefStream((int)(offset + _base)) is not { } trailer) return false;
                Remember(trailer);
                var previous = AsNumber(trailer.Get("Prev")) ?? 0;
                if (previous < 0) return false;
                if (previous == 0) return true;
                offset = (long)previous;
            }
        }

        /// <summary>
        /// A cross-reference stream: binary entries of the widths in /W; its dictionary is the trailer. An entry is
        /// taken only for an object that has none yet or is free, as PDFium does: the newest stream is read first, and
        /// an object that a newer stream frees is still found in an older one.
        /// </summary>
        private Dict? XrefStream(int position)
        {
            var parser = new Parser(_data, position, _data.Length);
            parser.SkipWhite();
            if (!parser.Integer(out var number)) return null;
            parser.SkipWhite();
            if (!parser.Integer(out var generation)) return null;
            parser.SkipWhite();
            if (!parser.Keyword("obj"u8) || parser.Object() is not Dict dict) return null;
            parser.SkipWhite();
            if (!parser.Keyword("stream"u8)) return null;
            if (Resolve(dict.Get("W")) is not List<object?> { Count: >= 3 } widths) return null;
            var w = new int[3];
            for (var i = 0; i < 3; i++)
            {
                if (widths[i] is not double width || width < 0 || width > 8) return null;
                w[i] = (int)width;
            }
            var length = w[0] + w[1] + w[2];
            if (length == 0) return null;
            var stream = Stream(dict, (int)Math.Min(number, int.MaxValue), (int)Math.Min(generation, 65535), parser.Position);
            var data = Decode(stream, encrypted: false);
            var ranges = new List<long>();
            if (Resolve(dict.Get("Index")) is List<object?> index)
            {
                foreach (var value in index) ranges.Add(value is double d && d >= 0 ? (long)d : 0);
            }
            else
            {
                ranges.Add(0);
                ranges.Add(AsNumber(dict.Get("Size")) is { } size && size > 0 ? (long)size : 0);
            }
            var bytes = data.Array!;
            var at = data.Offset;
            var end = data.Offset + data.Count;
            for (var range = 0; range + 1 < ranges.Count; range += 2)
            {
                for (long i = 0; i < ranges[range + 1]; i++, at += length)
                {
                    if (at + length > end) return dict;
                    if ((i & 1023) == 1023) Guard.Check();
                    var objectNumber = ranges[range] + i;
                    if (objectNumber <= 0 || objectNumber > MaxObjectNumber) continue;
                    if (_xref.TryGetValue((int)objectNumber, out var known) && known != Free) continue;
                    var type = w[0] == 0 ? 1 : Field(bytes, at, w[0]);
                    var second = Field(bytes, at + w[0], w[1]);
                    var third = Field(bytes, at + w[0] + w[1], w[2]);
                    if (type == 1) _xref[(int)objectNumber] = second > 0 && second + _base < _data.Length ? second + _base : Free;
                    else if (type == 2 && second > 0 && second <= MaxObjectNumber) _xref[(int)objectNumber] = -2 - (second << 32 | (third & 0x7FFFFFFF));
                    else if (type == 0) _xref[(int)objectNumber] = Free;
                }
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
                for (; position < data.Length && Class[data[position]] == Regular; position++) numeric &= IsNumeric(data[position]);
                if (numeric)
                {
                    (first, firstAt) = (second, secondAt);
                    (second, secondAt) = ((long)Math.Min(Math.Abs(Number(data, word, position)), int.MaxValue), word);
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
                    var value = Indirect((int)first, firstAt, out var end);
                    position = Math.Max(position, end);
                    found.Add((int)first, (int)second, firstAt, value);
                }
                first = second = -1;
            }
            return found;
        }

        /// <summary>Byte by byte: every "number generation obj" outside the data of a stream.</summary>
        private Found FindByBytes()
        {
            var found = new Found();
            var data = _data.AsSpan();
            int from = _base, nextObject = -2, nextTrailer = -2, seen = 0;
            while (true)
            {
                if ((++seen & 255) == 0) Guard.Check();
                if (nextObject != -1 && nextObject < from) nextObject = IndexOf(data, "obj"u8, from);
                if (nextTrailer != -1 && nextTrailer < from) nextTrailer = IndexOf(data, "trailer"u8, from);
                if (nextObject < 0 && nextTrailer < 0) break;
                if (nextTrailer >= 0 && (nextObject < 0 || nextTrailer < nextObject))
                {
                    from = nextTrailer + 7;
                    if (new Parser(_data, from, _data.Length).Object() is Dict trailer) found.Merge(trailer);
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
                var value = Indirect(number, i + 1, out _);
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
            if (AsDict(_trailer.Get("Encrypt")) is not { } encrypt) return;
            if (AsName(encrypt.Get("Filter")) != "Standard") throw Protected();
            var version = (int)(AsNumber(encrypt.Get("V")) ?? 0);
            var revision = (int)(AsNumber(encrypt.Get("R")) ?? 0);
            var o = Resolve(encrypt.Get("O")) as byte[] ?? [];
            var u = Resolve(encrypt.Get("U")) as byte[] ?? [];
            var permissions = unchecked((uint)(long)(AsNumber(encrypt.Get("P")) ?? 0));
            var encryptMetadata = Resolve(encrypt.Get("EncryptMetadata")) as bool? ?? true;
            var id = Resolve(_trailer.Get("ID")) is List<object?> { Count: > 0 } ids ? Resolve(ids[0]) as byte[] ?? [] : [];

            // what the streams are encrypted with
            var method = 1;
            var bits = (int)(AsNumber(encrypt.Get("Length")) ?? 40);
            if (version >= 4)
            {
                var filter = AsName(encrypt.Get("StmF")) ?? "Identity";
                var filters = AsDict(encrypt.Get("CF"));
                if (filter == "Identity") method = 0;
                else if (filters != null && AsDict(filters.Get(filter)) is { } crypt)
                {
                    method = AsName(crypt.Get("CFM")) switch { "AESV2" => 2, "AESV3" => 3, "None" => 0, _ => 1 };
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
                key = UserKey([], o, u, permissions, id, revision, keyLength, encryptMetadata);
                // no user password that opens it: the owner password may be the empty one
                if (key == null && o.Length >= 32) key = UserKey(OwnerToUser(o, revision, keyLength), o, u, permissions, id, revision, keyLength, encryptMetadata);
            }
            else if (revision is 5 or 6)
            {
                var ue = Resolve(encrypt.Get("UE")) as byte[] ?? [];
                var oe = Resolve(encrypt.Get("OE")) as byte[] ?? [];
                if (u.Length < 48 || o.Length < 48) throw Protected();
                key = null;
                if (ue.Length >= 32 && Hash(revision, [], u.AsSpan(32, 8), default).AsSpan().SequenceEqual(u.AsSpan(0, 32)))
                    key = AesCbc(Hash(revision, [], u.AsSpan(40, 8), default), new byte[16], ue, 0, 32, decrypt: true);
                else if (oe.Length >= 32 && Hash(revision, [], o.AsSpan(32, 8), u.AsSpan(0, 48)).AsSpan().SequenceEqual(o.AsSpan(0, 32)))
                    key = AesCbc(Hash(revision, [], o.AsSpan(40, 8), u.AsSpan(0, 48)), new byte[16], oe, 0, 32, decrypt: true);
                if (method is 1 or 2) method = 3;
            }
            else throw Protected();
            if (key == null) throw Protected();
            _crypt = new Crypt(key, method, encryptMetadata);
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
            // AES in CBC mode: the first block is the initialisation vector, the last one ends in padding
            var blocks = (data.Length - 16) / 16 * 16;
            if (blocks <= 0) return [];
            var plain = AesCbc(key, data.Slice(0, 16).ToArray(), _data, stream.Start + 16, blocks, decrypt: true);
            var padding = plain[plain.Length - 1];
            return padding is >= 1 and <= 16 ? plain.AsSpan(0, plain.Length - padding).ToArray() : plain;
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
                if (_decodedBytes > 32 << 20)
                {
                    _decoded.Clear();
                    _decodedBytes = 0;
                }
                _decoded[stream] = data;
                _decodedBytes += data.Count;
            }
            return data;
        }

        /// <summary>
        /// The data of a stream with its filters undone, as PDFium hands it to its content parser: a filter that is not
        /// one of the five general ones (an image codec, an unknown name) ends the decoding and what there is at that
        /// point is the data; /Crypt is passed over; a damaged or truncated stream gives what could be decoded of it;
        /// and when nothing at all comes out, the bytes of the file are the data. None of these is refused: PDFium
        /// draws them (measured), so they are measured as PDFium reads them.
        /// </summary>
        public ArraySegment<byte> Decode(PdfStream stream, bool encrypted = true)
        {
            var raw = new ArraySegment<byte>(_data, stream.Start, stream.Length);
            if (encrypted && _crypt is { Method: not 0 } crypt && stream.Number != crypt.Plain && stream.Dict.Get("Type") as string != "XRef")
                raw = new ArraySegment<byte>(Decrypt(stream, crypt));
            var data = raw;
            var filter = Resolve(stream.Dict.Get("Filter"));
            var parameters = Resolve(stream.Dict.Get("DecodeParms") ?? stream.Dict.Get("DP"));
            if (filter is string single) Apply(single, AsDict(parameters), ref data);
            else if (filter is List<object?> filters)
            {
                var each = parameters as List<object?>;
                for (var i = 0; i < filters.Count && i < 32; i++)
                {
                    var own = each != null ? (i < each.Count ? AsDict(each[i]) : null) : filters.Count == 1 ? AsDict(parameters) : null;
                    if (!Apply(AsName(filters[i]), own, ref data)) break;
                }
            }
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
                    data = Predicted(Lzw(data, (AsNumber(parameters?.Get("EarlyChange")) ?? 1) != 0), parameters);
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

        private static ArraySegment<byte> Inflate(ArraySegment<byte> input)
        {
            // zlib's two-byte header, which DeflateStream does not read; zlib (and so PDFium) decodes nothing without a valid one
            if (input.Count < 2) return default;
            int cmf = input.Array![input.Offset], flags = input.Array[input.Offset + 1];
            if ((cmf & 0x0F) != 8 || cmf >> 4 > 7 || (cmf << 8 | flags) % 31 != 0 || (flags & 0x20) != 0) return default;
            var sink = new Sink(input.Count * 4);
            var failedAt = Pump(input, sink, int.MaxValue);
            if (failedAt >= 0)
            {
                // Damaged data. PDFium keeps every byte up to the damage (a stream cut short or broken at its end is
                // common), while the inflater here fails for all it was given at once and what it had decoded of that
                // is lost. Decoded again, the part where it failed handed over one byte at a time: it then gives out
                // everything that comes before the damage.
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

        /// <summary>Undoes the PNG (10 to 15) or TIFF (2) predictor that /DecodeParms names.</summary>
        private ArraySegment<byte> Predicted(ArraySegment<byte> input, Dict? parameters)
        {
            var predictor = (int)(AsNumber(parameters?.Get("Predictor")) ?? 1);
            if (predictor < 2 || parameters == null || input.Count == 0) return input;
            var colours = (long)Math.Min(Math.Max(AsNumber(parameters.Get("Colors")) ?? 1, 1), 1 << 16);
            var bits = (long)Math.Min(Math.Max(AsNumber(parameters.Get("BitsPerComponent")) ?? 8, 1), 32);
            var columns = (long)Math.Min(Math.Max(AsNumber(parameters.Get("Columns")) ?? 1, 1), 1 << 28);
            var rowBytes = (colours * bits * columns + 7) / 8;
            if (rowBytes > MaxStreamBytes) return input;
            var row = (int)rowBytes;
            var pixel = (int)Math.Max(1, (colours * bits + 7) / 8);
            var data = input.Array!;
            if (predictor == 2)
            {
                if (bits != 8) return input;
                var output = input.AsSpan().ToArray();
                for (var start = 0; start < output.Length; start += row)
                {
                    Guard.Check();
                    for (int i = start + pixel, end = Math.Min(start + row, output.Length); i < end; i++) output[i] += output[i - pixel];
                }
                return new ArraySegment<byte>(output);
            }
            var rows = (input.Count + row) / (row + 1);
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
                if (code > next || (code == next && previous < 0) || (code >= 258 && previous < 0)) break;   // damaged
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
                var b = data[i];
                if (b == '~') break;
                if (b == 'z' && count == 0)
                {
                    sink.Reserve(4);
                    for (var n = 0; n < 4; n++) sink.Add(0);
                    continue;
                }
                if (b < '!' || b > 'u') continue;
                group = group * 85 + (uint)(b - '!');
                if (++count < 5) continue;
                for (var n = 0; n < 4; n++) sink.Add((byte)(group >> (24 - 8 * n)));
                group = 0;
                count = 0;
            }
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

        private static ArraySegment<byte> RunLength(ArraySegment<byte> input)
        {
            var sink = new Sink(input.Count * 2);
            var data = input.Array!;
            for (int i = input.Offset, end = input.Offset + input.Count; i < end;)
            {
                var length = data[i++];
                if (length == 128) break;
                if (length < 128)
                {
                    var count = Math.Min(length + 1, end - i);
                    sink.Reserve(count);
                    Array.Copy(data, i, sink.Buffer, sink.Length, count);
                    sink.Length += count;
                    i += count;
                }
                else if (i < end)
                {
                    var count = 257 - length;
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

    /// <summary>What a content stream costs: the operators it runs, and whether a tiling pattern is painted somewhere in it.</summary>
    private readonly struct Cost(long work, bool tiling, double scale, double stretch = 0)
    {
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
        private readonly Document _document = source;
        private readonly Dictionary<Measured, Cost> _memo = [];
        private readonly HashSet<object> _visiting = new(ReferenceEqualityComparer.Instance);
        private long _scanned, _live;
        private int _measured;
        private Dict? _pageResources;
        private double _pageWidth, _pageHeight;

        private static ResourceLimitExceededException Cycle() => new("The PDF contains a content stream that draws itself.");

        // ---- pages ----

        /// <summary>
        /// Checks the first pages in the order of the page tree, as PDFium walks it: a kid without /Kids is a page
        /// whatever its /Type, a kid that is no dictionary counts as a page that cannot be loaded, /Count is not used,
        /// and a tree that leads back into itself is followed until it is 1024 levels deep.
        /// </summary>
        public void Pages(int maxPages)
        {
            var pages = _document.AsDict(_document.Root.Get("Pages")) ?? throw Unreadable();
            if (_document.Resolve(pages.Get("Kids")) is not List<object?> rootKids)
            {
                Page(pages, null);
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
                if (_document.Resolve(kid.Get("Kids")) is List<object?> kids)
                {
                    if (stack.Count >= 1024) return;
                    stack.Add((kid, kids, 0, _document.AsDict(kid.Get("Resources")) ?? top.Resources));
                }
                else
                {
                    Page(kid, top.Resources);
                    done++;
                }
            }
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
            _pageWidth = 612;
            _pageHeight = 792;
            if (Inherited(page, "MediaBox") is List<object?> { Count: >= 4 } box)
            {
                var width = Math.Abs((_document.AsNumber(box[2]) ?? 0) - (_document.AsNumber(box[0]) ?? 0));
                var height = Math.Abs((_document.AsNumber(box[3]) ?? 0) - (_document.AsNumber(box[1]) ?? 0));
                if (width > 0 && height > 0) (_pageWidth, _pageHeight) = (width, height);
            }
            var resources = Inherited(page, "Resources") switch { Dict dict => dict, PdfStream stream => stream.Dict, _ => null };
            var own = _document.AsDict(page.Get("Resources"));
            Measure(page, resources);
            // PDFium takes inherited resources from /Parent; a page reached from one node and naming another as its
            // parent is measured with the resources of both
            if (own == null && resourcesOfTheTree != null && !ReferenceEquals(resourcesOfTheTree, resources)) Measure(page, resourcesOfTheTree);
        }

        private void Measure(Dict page, Dict? resources)
        {
            _memo.Clear();
            _scanned = 0;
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
            // the appearance streams of the annotations are drawn with the page
            if (_document.Resolve(page.Get("Annots")) is not List<object?> annotations) return;
            foreach (var entry in annotations)
            {
                Guard.Check();
                if (_document.AsDict(entry) is not { } annotation || _document.AsDict(annotation.Get("AP")) is not { } appearance) continue;
                // the normal appearance is one stream, or one stream for each state of the annotation: all are measured
                var normal = _document.Resolve(appearance.Get("N"));
                if (normal is PdfStream stream) work += Appearance(stream, annotation, resources);
                else if (normal is Dict states)
                {
                    foreach (var state in states.Values.Take(256))
                    {
                        if (_document.Resolve(state) is PdfStream one) work += Appearance(one, annotation, resources);
                        if (work > MaxPageWork) throw TooMuch();
                    }
                }
                if (work > MaxPageWork) throw TooMuch();
            }
        }

        private long Appearance(PdfStream stream, Dict annotation, Dict? resources)
        {
            // the appearance is fitted into the rectangle of the annotation
            var scale = 1.0;
            if (Box(annotation.Get("Rect")) is { } rectangle && Box(stream.Dict.Get("BBox")) is { } box)
            {
                var stretch = Math.Max(MatrixOf(stream.Dict.Get("Matrix")).Stretch, 1e-300);
                scale = Math.Min(rectangle.Width / (box.Width * stretch), rectangle.Height / (box.Height * stretch));
            }
            return Stream(stream, resources, scale, Math.Max(scale, 1e-300)).Work;
        }

        private (double Width, double Height)? Box(object? value)
        {
            if (_document.Resolve(value) is not List<object?> { Count: >= 4 } box) return null;
            var width = Math.Abs((_document.AsNumber(box[2]) ?? 0) - (_document.AsNumber(box[0]) ?? 0));
            var height = Math.Abs((_document.AsNumber(box[3]) ?? 0) - (_document.AsNumber(box[1]) ?? 0));
            return width > 0 && height > 0 ? (width, height) : null;
        }

        private Matrix MatrixOf(object? value, double unit = 1)
        {
            if (_document.Resolve(value) is not List<object?> { Count: >= 4 } m) return new Matrix(unit, 0, 0, unit);
            return new Matrix(_document.AsNumber(m[0]) ?? 0, _document.AsNumber(m[1]) ?? 0, _document.AsNumber(m[2]) ?? 0, _document.AsNumber(m[3]) ?? 0);
        }

        // ---- nested content ----

        /// <summary>Work of a content stream that is an object of its own, drawn at <paramref name="scale"/> times its own size.</summary>
        private Cost Stream(PdfStream stream, Dict? parent, double scale, double stretch)
        {
            if (!_visiting.Add(stream)) throw Cycle();
            try
            {
                if (_visiting.Count > MaxNesting) throw new ResourceLimitExceededException("The PDF nests content streams too deeply.");
                Guard.Deeper();
                // A stream without resources of its own draws with those of whoever draws it
                var resources = _document.AsDict(stream.Dict.Get("Resources")) ?? parent;
                var key = new Measured(stream, resources);
                // measured before, and not at a larger scale than now: a pattern in it repeats no more often than it did then
                if (_memo.TryGetValue(key, out var known) && known.Holds(scale, stretch)) return known;
                var data = _document.Content(stream);
                _live += data.Count;
                if (_live > MaxLiveBytes) throw TooLarge();
                Cost result;
                try
                {
                    var content = new Content(this, data.Array!, data.Offset, data.Offset + data.Count, resources, scale, stretch);
                    result = new Cost(1 + content.Run(), content.Tiling, scale, stretch);
                }
                finally { _live -= data.Count; }
                _memo[key] = result;
                return result;
            }
            finally { _visiting.Remove(stream); }
        }

        /// <summary>
        /// Work of one glyph of a font: the longest glyph procedure of a Type 3 font, nothing for any other font.
        /// The procedures draw with the font's resources; without, PDFium gives them the page's and the reference
        /// model the caller's, so they are measured with both.
        /// </summary>
        private Cost Glyph(Dict font, Dict? caller, double scale, double stretch)
        {
            if (_document.AsName(font.Get("Subtype")) != "Type3") return default;
            if (!_visiting.Add(font)) throw new ResourceLimitExceededException("The PDF contains a font whose glyphs draw themselves.");
            try
            {
                if (_visiting.Count > MaxNesting) throw new ResourceLimitExceededException("The PDF nests content streams too deeply.");
                Guard.Deeper();
                var own = _document.AsDict(font.Get("Resources"));
                var key = new Measured(font, own ?? caller);
                var fontMatrix = MatrixOf(font.Get("FontMatrix"), 0.001);
                scale *= fontMatrix.Shrink;
                stretch *= fontMatrix.Stretch;
                if (_memo.TryGetValue(key, out var known) && known.Holds(scale, stretch)) return known;
                long longest = 0;
                var tiling = false;
                if (_document.AsDict(font.Get("CharProcs")) is { } procedures)
                {
                    foreach (var entry in procedures.Values)
                    {
                        Guard.Check();
                        if (_document.Resolve(entry) is not PdfStream procedure) continue;
                        var glyph = Stream(procedure, own ?? caller, scale, stretch);
                        if (own == null && !ReferenceEquals(caller, _pageResources))
                        {
                            var onPage = Stream(procedure, _pageResources, scale, stretch);
                            glyph = new Cost(Math.Max(glyph.Work, onPage.Work), glyph.Tiling | onPage.Tiling, scale, stretch);
                        }
                        longest = Math.Max(longest, glyph.Work);
                        tiling |= glyph.Tiling;
                    }
                }
                return _memo[key] = new Cost(longest, tiling, scale, stretch);
            }
            finally { _visiting.Remove(font); }
        }

        /// <summary>
        /// Refuses a tiling pattern that PDFium would repeat too often. PDFium walks every cell of the pattern that
        /// touches the painted area, in a loop that cannot be interrupted: a step of 0.0001 over a 200 x 200 area is
        /// 4 000 000 000 000 cells. The painted area is not known here, so the whole page stands for it.
        /// </summary>
        private void Tiling(Dict pattern, double scale)
        {
            var stepX = Math.Abs(_document.AsNumber(pattern.Get("XStep")) ?? 0);
            var stepY = Math.Abs(_document.AsNumber(pattern.Get("YStep")) ?? 0);
            // no step, or a matrix that flattens everything: PDFium draws nothing (measured)
            if (!(stepX > 0) || !(stepY > 0) || !(scale > 0) || double.IsInfinity(scale)) return;
            var (boxWidth, boxHeight) = Box(pattern.Get("BBox")) ?? (0, 0);
            var across = (_pageWidth / scale + boxWidth) / stepX + 1;
            var down = (_pageHeight / scale + boxHeight) / stepY + 1;
            // cells larger than the painted area are not copied but drawn one by one, far slower: as many as overlap
            // one place times the cells along the other side
            var drawn = Math.Max((2 * boxWidth / stepX + 1) * down, across * (2 * boxHeight / stepY + 1));
            if (!(across * down <= MaxPatternCells) || !(drawn <= MaxDrawnPatternCells))
                throw new ResourceLimitExceededException("The PDF page repeats a pattern too many times.");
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
            private readonly Document _document = scan._document;
            private long _work;
            public bool Tiling;

            // the graphics state that matters: how large things are drawn, and what one glyph of the font costs
            private Matrix _ctm = Matrix.Identity;
            private List<Matrix>? _saved;
            private long _glyph;
            private double _fontSize = 1, _textMatrix = 1, _stretch = 1;
            private List<Dict>? _tilingFonts;

            // after the first inline image
            private bool _uncertain;
            private double _smallest = 1;

            // painted area: the transform kept apart from the one above, through every q and Q even after an inline
            // image (an estimate then, not a bound), and the box of the path being built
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

            /// <summary>Painting the path built so far, then starting a new one.</summary>
            private long PaintPath()
            {
                var units = _right >= _left && _bottom >= _top ? (_right - _left) * (_bottom - _top) : 0;
                _left = _top = double.PositiveInfinity;
                _right = _bottom = double.NegativeInfinity;
                return units > 0 ? Paint(units) : 0;
            }
            private Queue<int>? _starts;
            private BitArray? _reached;
            private int _reachedFrom;

            private double Shrink => _uncertain ? _smallest : _ctm.Shrink;

            public long Run()
            {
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

            /// <summary>Reads operators from a position on; returns where it stopped.</summary>
            private int Pass(int position, bool first)
            {
                int nameStart = -1, nameEnd = 0, numbers = 0;
                long textBytes = 0;
                Span<int> numberAt = stackalloc int[8];
                var image = false;
                // whether this pass changed the state kept at its worst: what was read before it is then read again
                var changed = false;
                var candidate = first ? int.MaxValue : Candidate(position);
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
                                if (!first && !changed && !image && nameStart < 0 && numbers == 0 && textBytes == 0) return position;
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
                                break;
                            case (byte)'(':
                                textBytes += SkipLiteral(data, ref position, end);
                                break;
                            case (byte)'<' when position + 1 < end && data[position + 1] == '<':
                                position += 2;
                                break;
                            case (byte)'<':
                                textBytes += SkipHex(data, ref position, end);
                                break;
                            case (byte)'>' when position + 1 < end && data[position + 1] == '>':
                                position += 2;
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
                        continue;
                    }

                    // an operator
                    if ((++scan._scanned & 255) == 0) Guard.Check();
                    if (scan._scanned > MaxScannedOperators) throw TooMuch();
                    long nested = 0;
                    var wasImage = image;
                    image = false;
                    var length = position - word;
                    var second = length > 1 ? data[word + 1] : (byte)0;
                    // the painted area, before the operators that matter for the rest
                    switch (b)
                    {
                        case (byte)'r' when length == 2 && second == 'e' && numbers >= 4:
                            {
                                double x = Number(data, numberAt[(numbers - 4) & 7], end), y = Number(data, numberAt[(numbers - 3) & 7], end);
                                double w = Number(data, numberAt[(numbers - 2) & 7], end), h = Number(data, numberAt[(numbers - 1) & 7], end);
                                Extend(x, y);
                                Extend(x + w, y + h);
                                break;
                            }
                        case (byte)'m' or (byte)'l' when length == 1 && numbers >= 2:
                        case (byte)'v' or (byte)'y' when length == 1 && numbers >= 4:
                        case (byte)'c' when length == 1 && numbers >= 6:
                            {
                                var points = b == (byte)'c' ? 3 : b is (byte)'v' or (byte)'y' ? 2 : 1;
                                for (var i = points; i >= 1; i--)
                                    Extend(Number(data, numberAt[(numbers - 2 * i) & 7], end), Number(data, numberAt[(numbers - 2 * i + 1) & 7], end));
                                break;
                            }
                        case (byte)'f' or (byte)'F' or (byte)'S' or (byte)'s' or (byte)'B' or (byte)'b' when length == 1 || (length == 2 && second == '*' && b != (byte)'F' && b != (byte)'S' && b != (byte)'s'):
                            nested += PaintPath();
                            break;
                        case (byte)'n' when length == 1:
                            PaintPath();
                            break;
                        case (byte)'s' when length == 2 && second == 'h':
                            nested += PaintWorkPerPage;   // a shading fills what is clipped, the page at most
                            break;
                        case (byte)'c' when length == 2 && second == 'm' && numbers >= 6:
                            _area = Operands(numberAt, numbers).Then(_area);
                            break;
                        case (byte)'q' when length == 1:
                            _areaSaved ??= [];
                            if (_areaSaved.Count < 65536) _areaSaved.Add(_area);
                            break;
                        case (byte)'Q' when length == 1 && _areaSaved is { Count: > 0 }:
                            _area = _areaSaved[_areaSaved.Count - 1];
                            _areaSaved.RemoveAt(_areaSaved.Count - 1);
                            break;
                        case (byte)'T' when length == 2 && second == 'm' && numbers >= 6:
                            _textLargest = Math.Max(_textLargest, Math.Min(Operands(numberAt, numbers).Stretch, 1e6));
                            break;
                        case (byte)'E' when length == 2 && second == 'I' && wasImage:
                        case (byte)'I' when length == 2 && second == 'D' && wasImage:
                            break;
                    }
                    if (b == (byte)'I' && length == 2 && second == 'D' && wasImage) nested += Paint(1);   // an inline image fills the unit square

                    switch (b)
                    {
                        case (byte)'D' when length == 2 && second == 'o' && nameStart >= 0:
                            nested = XObject(NameText(data, nameStart, nameEnd));
                            break;
                        case (byte)'s' when length == 3 && second == 'c' && data[word + 2] == 'n' && nameStart >= 0:
                        case (byte)'S' when length == 3 && second == 'C' && data[word + 2] == 'N' && nameStart >= 0:
                            nested = Pattern(NameText(data, nameStart, nameEnd));
                            break;
                        case (byte)'g' when length == 2 && second == 's' && nameStart >= 0:
                            nested = GraphicsState(NameText(data, nameStart, nameEnd), ref changed);
                            break;
                        case (byte)'T' when length == 2 && second == 'f':
                            Size(numbers > 0 ? Math.Abs(Number(data, numberAt[(numbers - 1) & 7], end)) : 0, ref changed);
                            if (nameStart >= 0) Font(scan.Find(resources, "Font", NameText(data, nameStart, nameEnd)), ref changed);
                            break;
                        case (byte)'T' when length == 2 && second is (byte)'j' or (byte)'J':
                        case (byte)'\'' or (byte)'"' when length == 1:
                            nested = Text(textBytes, ref changed);
                            break;
                        case (byte)'T' when length == 2 && second == 'm' && numbers >= 6:
                            Lower(ref _textMatrix, Operands(numberAt, numbers).Shrink, ref changed);
                            break;
                        case (byte)'T' when length == 2 && second == 'z' && numbers >= 1:
                            Lower(ref _stretch, Math.Abs(Number(data, numberAt[(numbers - 1) & 7], end)) / 100, ref changed);
                            break;
                        case (byte)'c' when length == 2 && second == 'm' && numbers >= 6:
                            var matrix = Operands(numberAt, numbers);
                            if (!_uncertain) _ctm = matrix.Then(_ctm);
                            else if (matrix.Shrink is > 0 and < 1)
                            {
                                // what is restored and what is not depends on what PDFium skipped: every reduction is kept
                                _smallest = Math.Max(_smallest * matrix.Shrink, 1e-300);
                                changed = true;
                            }
                            break;
                        case (byte)'q' when length == 1 && !_uncertain:
                            _saved ??= [];
                            if (_saved.Count >= 65536) throw new ResourceLimitExceededException("The PDF page saves its graphics state too many times.");
                            _saved.Add(_ctm);
                            break;
                        case (byte)'Q' when length == 1 && !_uncertain && _saved is { Count: > 0 }:
                            _ctm = _saved[_saved.Count - 1];
                            _saved.RemoveAt(_saved.Count - 1);
                            break;
                        case (byte)'B' when length == 2 && second == 'I':
                            image = true;
                            if (_uncertain) break;
                            // from here on PDFium may be anywhere further on
                            _smallest = double.PositiveInfinity;
                            foreach (var state in (_saved ?? []).Append(_ctm))
                            {
                                if (state.Shrink is > 0 and var shrink && shrink < _smallest) _smallest = shrink;
                            }
                            if (double.IsInfinity(_smallest)) _smallest = 1;
                            _uncertain = true;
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
                    _work += 1 + nested;
                    if (_work > MaxPageWork || nested > MaxPageWork) throw TooMuch();
                    nameStart = -1;
                    textBytes = 0;
                    numbers = 0;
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

            /// <summary>The matrix that the last six numbers before an operator are.</summary>
            private Matrix Operands(Span<int> numberAt, int numbers) => new(
                Number(data, numberAt[(numbers - 6) & 7], end), Number(data, numberAt[(numbers - 5) & 7], end),
                Number(data, numberAt[(numbers - 4) & 7], end), Number(data, numberAt[(numbers - 3) & 7], end));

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

            private long XObject(string name)
            {
                if (scan.Find(resources, "XObject", name) is not PdfStream form) return 0;
                var subtype = _document.AsName(form.Dict.Get("Subtype"));
                if (subtype == "Image") return Paint(1);
                if (subtype != "Form") return 0;
                var matrix = scan.MatrixOf(form.Dict.Get("Matrix"));
                var measure = scan.Stream(form, resources, scale * Shrink * matrix.Shrink, stretch * _area.Stretch * matrix.Stretch);
                Tiling |= measure.Tiling;
                return measure.Work;
            }

            /// <summary>Painting with a named colour: the content stream of a tiling pattern.</summary>
            private long Pattern(string name)
            {
                if (scan.Find(resources, "Pattern", name) is not PdfStream pattern) return 0;
                if (_document.AsNumber(pattern.Dict.Get("PatternType")) == 2) return 0;
                // a pattern is laid out in the space of the page (or of the form it is used in), not in the current one
                var size = scale * scan.MatrixOf(pattern.Dict.Get("Matrix")).Shrink;
                scan.Tiling(pattern.Dict, size);
                Tiling = true;
                return scan.Stream(pattern, resources, size, stretch * scan.MatrixOf(pattern.Dict.Get("Matrix")).Stretch).Work;
            }

            /// <summary>A graphics state dictionary: the group of a soft mask is drawn, and it can select a font.</summary>
            private long GraphicsState(string name, ref bool changed)
            {
                if (scan.Find(resources, "ExtGState", name) is not Dict state) return 0;
                if (_document.Resolve(state.Get("Font")) is List<object?> { Count: >= 2 } font)
                {
                    Size(Math.Abs(_document.AsNumber(font[1]) ?? 0), ref changed);
                    Font(_document.Resolve(font[0]), ref changed);
                }
                if (_document.AsDict(state.Get("SMask")) is not { } mask || _document.Resolve(mask.Get("G")) is not PdfStream group) return 0;
                var groupMatrix = scan.MatrixOf(group.Dict.Get("Matrix"));
                var measure = scan.Stream(group, resources, scale * Shrink * groupMatrix.Shrink, stretch * _area.Stretch * groupMatrix.Stretch);
                Tiling |= measure.Tiling;
                return measure.Work;
            }

            private void Font(object? value, ref bool changed)
            {
                var font = value switch { Dict dict => dict, PdfStream stream => stream.Dict, _ => null };
                _fontValue = font;
                var glyph = font == null ? default : scan.Glyph(font, resources, GlyphScale, GlyphStretch);
                if (glyph.Tiling)
                {
                    Tiling = true;
                    // drawn smaller later, its patterns repeat more often: it is measured again when text is shown
                    _tilingFonts ??= [];
                    if (!_tilingFonts.Contains(font!)) _tilingFonts.Add(font!);
                }
                if (!_uncertain) _glyph = glyph.Work;
                else if (glyph.Work > _glyph)
                {
                    _glyph = glyph.Work;
                    changed = true;
                }
            }

            private double GlyphScale => scale * Shrink * Math.Min(_fontSize, 1e6) * _textMatrix * _stretch;

            /// <summary>The largest scale a glyph may be drawn at: the font size, the largest text matrix seen, the transform.</summary>
            private double GlyphStretch => stretch * _area.Stretch * Math.Min(Math.Max(_fontSize, _fontLargest), 1e6) * _textLargest * Math.Max(_stretch, 1);

            private double _fontLargest = 1;

            /// <summary>Showing text: a string never shows more glyphs than it has bytes.</summary>
            private long Text(long bytes, ref bool changed)
            {
                if (_tilingFonts != null)
                {
                    foreach (var font in _tilingFonts)
                    {
                        var glyph = scan.Glyph(font, resources, GlyphScale, GlyphStretch);
                        if (glyph.Work > _glyph && _uncertain)
                        {
                            _glyph = glyph.Work;
                            changed = true;
                        }
                    }
                }
                // a Type 3 glyph is measured again at the size it is shown at now (cheap when it is not larger than before)
                if (_fontValue is Dict type3 && _document.AsName(type3.Get("Subtype")) == "Type3")
                {
                    var now = scan.Glyph(type3, resources, GlyphScale, GlyphStretch).Work;
                    if (now > _glyph) _glyph = now;
                }
                if (_glyph == 0) return 0;
                return bytes > MaxPageWork ? MaxPageWork + 1 : _glyph * bytes;
            }
        }
    }
}
