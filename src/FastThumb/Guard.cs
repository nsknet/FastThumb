using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Xml;
using System.Xml.Linq;
using SkiaSharp;

namespace FastThumb;

/// <summary>
/// Limits for untrusted input, used by every reader instead of trusting the sizes, counts and nesting a file declares.
/// A file that breaks one fails with <see cref="ResourceLimitExceededException"/> instead of exhausting memory, spinning forever or overflowing the stack, which would end the process.
/// </summary>
internal static class Guard
{
    /// <summary>Largest decompressed part of a container (zip entry, OLE stream, deflate section).</summary>
    public const long MaxPartBytes = 256L << 20;

    /// <summary>Largest total decompressed bytes across all parts of one call.</summary>
    public const long MaxTotalDecompressedBytes = 512L << 20;

    /// <summary>Largest total XML nodes built into trees across all XML parts of one call.</summary>
    public const long MaxXmlNodes = 2_000_000;

    /// <summary>Largest total attributes built into trees: each becomes an object about ten times its size in the file.</summary>
    public const long MaxXmlAttributes = 4_000_000;

    /// <summary>Largest embedded picture decoded at full size; a larger one is decoded scaled down (JPEG) or left out.</summary>
    public const long MaxEmbeddedPixels = 64L << 20;

    /// <summary>
    /// Largest total memory held for the embedded pictures of one document: the encoded bytes of a picture Skia decodes when
    /// it is drawn, the pixels of one that is decoded at once.
    /// </summary>
    public const long MaxTotalImageBytes = 384L << 20;

    /// <summary>Largest total pixels of the embedded pictures of one document: the time that decoding them takes.</summary>
    public const long MaxTotalImagePixels = 4L << 30;

    /// <summary>Largest number of central-directory entries accepted in a ZIP package.</summary>
    public const int MaxZipEntries = 65_536;

    /// <summary>Largest font family name kept from an untrusted document.</summary>
    public const int MaxFontNameLength = 256;

    /// <summary>Largest total spreadsheet cells retained across a workbook.</summary>
    public const long MaxTotalCells = 2_000_000;

    /// <summary>Largest total retained text characters across a document or workbook.</summary>
    public const long MaxTotalTextChars = 32_000_000;

    /// <summary>Largest total scene operations retained across a document; a long run of glyphs counts as several.</summary>
    public const long MaxTotalOps = 2_000_000;

    /// <summary>Largest scene operations retained on a single page.</summary>
    public const int MaxPageOps = 100_000;

    /// <summary>Largest generic reader/layout work units per call.</summary>
    public const long MaxWorkUnits = 10_000_000;

    /// <summary>Deepest element nesting accepted in an XML part; real documents stay far below it.</summary>
    public const int MaxXmlDepth = 256;

    /// <summary>Most names one tag may hold: an attribute has one, or two with a prefix.</summary>
    public const int MaxTagNames = 200_000;

    /// <summary>Most different names of elements and attributes in one XML part, and their characters in all; the reader keeps them.</summary>
    public const int MaxXmlNames = 500_000, MaxXmlNameChars = 16_000_000;

    /// <summary>Per-call resource counters held on the active thread; zero allocation on hot paths.</summary>
    internal sealed class CallBudget
    {
        public long DecompressedBytes;
        public long XmlNodes;
        public long XmlAttributes;
        public long ImageBytes;
        public long ImagePixels;
        public long Cells;
        public long TextChars;
        public long Ops;
        public long WorkUnits;
    }

    internal readonly struct BudgetScope : IDisposable
    {
        private readonly CallBudget? _previous;
        public BudgetScope(CallBudget? previous) => _previous = previous;
        public void Dispose() => t_budget = _previous;
    }

    [ThreadStatic] private static CancellationToken t_cancellation;
    [ThreadStatic] private static CallBudget? t_budget;
    [ThreadStatic] private static long t_deadlineTicks;

    /// <summary>Remaining milliseconds until the active <see cref="ResourceLimits.Timeout"/> deadline, or <see cref="int.MaxValue"/> if none.</summary>
    public static int RemainingTimeoutMs()
    {
        var deadline = t_deadlineTicks;
        if (deadline == 0) return int.MaxValue;
        var remaining = (deadline - System.Diagnostics.Stopwatch.GetTimestamp()) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (remaining <= 0) { t_cancellation.ThrowIfCancellationRequested(); return 1; }
        return remaining >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)remaining);
    }

    /// <summary>Sets the active call's deadline timestamp on this thread (0 = none).</summary>
    public static long DeadlineTicks
    {
        get => t_deadlineTicks;
        set => t_deadlineTicks = value;
    }

    /// <summary>Starts a fresh per-call resource budget on this thread and restores any outer budget on dispose.</summary>
    public static BudgetScope EnterBudget()
    {
        var previous = t_budget;
        t_budget = new CallBudget();
        return new BudgetScope(previous);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CallBudget Budget() => t_budget ??= new CallBudget();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ConsumeDecompressed(long bytes)
    {
        if (bytes <= 0) return;
        var budget = Budget();
        budget.DecompressedBytes += bytes;
        if (budget.DecompressedBytes > MaxTotalDecompressedBytes)
            ThrowLimit($"The document expands to more than {MaxTotalDecompressedBytes >> 20} MB in total.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ConsumeXmlNode()
    {
        var budget = Budget();
        var nodes = ++budget.XmlNodes;
        if ((nodes & 1023) == 0) t_cancellation.ThrowIfCancellationRequested();
        if (nodes > MaxXmlNodes)
            ThrowLimit($"The document contains more than {MaxXmlNodes:N0} XML nodes.");
    }

    private static void ConsumeXmlAttributes(int count)
    {
        var budget = Budget();
        budget.XmlAttributes += count;
        if (budget.XmlAttributes > MaxXmlAttributes)
            ThrowLimit($"The document contains more than {MaxXmlAttributes:N0} XML attributes.");
    }

    /// <summary>Counts a picture: the bytes it holds in memory, and the pixels that are decoded for it.</summary>
    /// <returns>false when the document has no budget left for it: the picture is left out</returns>
    private static bool TryConsumeImage(long bytes, long pixels)
    {
        var budget = Budget();
        if (budget.ImageBytes + bytes > MaxTotalImageBytes || budget.ImagePixels + pixels > MaxTotalImagePixels) return false;
        budget.ImageBytes += bytes;
        budget.ImagePixels += pixels;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryConsumeCells(long count = 1)
    {
        var budget = Budget();
        if (budget.Cells + count > MaxTotalCells) return false;
        budget.Cells += count;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryConsumeTextChars(long count)
    {
        var budget = Budget();
        if (budget.TextChars + count > MaxTotalTextChars) return false;
        budget.TextChars += count;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ConsumeTextChars(long count)
    {
        if (count <= 0) return;
        var budget = Budget();
        budget.TextChars += count;
        if (budget.TextChars > MaxTotalTextChars)
            ThrowLimit("The document contains too much retained text.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ConsumeOps(long count = 1)
    {
        if (count <= 0) return;
        var budget = Budget();
        budget.Ops += count;
        if (budget.Ops > MaxTotalOps)
            ThrowLimit("The document requires too many drawing operations.");
    }

    /// <summary>Whether the operations left are too few for more full pages: a long document is cut there, as at its page limit.</summary>
    public static bool OpsNearlySpent => Budget().Ops > MaxTotalOps - 2 * MaxPageOps;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ConsumeWork(long units = 1)
    {
        if (units <= 0) return;
        var budget = Budget();
        budget.WorkUnits += units;
        if ((budget.WorkUnits & 4095) == 0) t_cancellation.ThrowIfCancellationRequested();
        if (budget.WorkUnits > MaxWorkUnits)
            ThrowLimit("The document requires too much processing work.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowLimit(string message) => throw new ResourceLimitExceededException(message);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string ClampFontName(string name) => name.Length <= MaxFontNameLength ? name : name[..MaxFontNameLength];

    /// <summary>
    /// Call at the top of every recursive reader/layout function: throws <see cref="ResourceLimitExceededException"/>
    /// while there is still stack left, so deep nesting (or a part that includes itself) fails one file, not the process.
    /// </summary>
    public static void Deeper()
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new ResourceLimitExceededException("The document is nested too deeply.");
        t_cancellation.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The cancellation of the call running on this thread. Set by <see cref="ThumbnailGenerator"/> around one input, and checked
    /// by <see cref="Deeper"/>, <see cref="Check"/> and every limited stream, so readers need no token parameter.
    /// </summary>
    public static CancellationToken Cancellation
    {
        get => t_cancellation;
        set => t_cancellation = value;
    }

    /// <summary>Throws <see cref="OperationCanceledException"/> if the current call was cancelled.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Check() => t_cancellation.ThrowIfCancellationRequested();

    /// <summary>
    /// Opens a ZIP archive after checking its End-Of-Central-Directory entry count in O(1), preventing
    /// ZipArchive from materialising millions of central-directory records into memory.
    /// </summary>
    public static ZipArchive OpenZip(byte[] data)
    {
        CheckZipEntryCount(data);
        var zip = new ZipArchive(new MemoryStream(data, false), ZipArchiveMode.Read);
        try
        {
            if (zip.Entries.Count > MaxZipEntries)
                throw new ResourceLimitExceededException($"The package contains more than {MaxZipEntries:N0} entries.");
            return zip;
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    public static ZipArchive OpenZip(Stream stream, bool leaveOpen = false)
    {
        if (stream.CanSeek) CheckZipEntryCount(stream);
        var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen);
        try
        {
            if (zip.Entries.Count > MaxZipEntries)
                throw new ResourceLimitExceededException($"The package contains more than {MaxZipEntries:N0} entries.");
            return zip;
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    private static void CheckZipEntryCount(Stream stream)
    {
        var saved = stream.Position;
        try
        {
            var len = stream.Length;
            if (len < 22) return;
            var tailLen = (int)Math.Min(len, 65_557);
            var tailStart = len - tailLen;
            var tail = new byte[tailLen];
            stream.Position = tailStart;
            var read = 0;
            while (read < tailLen)
            {
                var n = stream.Read(tail, read, tailLen - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < 22) return;
            for (var pos = read - 22; pos >= 0; pos--)
            {
                if (tail[pos] != 'P' || tail[pos + 1] != 'K' || tail[pos + 2] != 5 || tail[pos + 3] != 6) continue;
                var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(pos + 20, 2));
                if (pos + 22 + commentLen != read) continue;
                var totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(pos + 10, 2));
                if (totalEntries == 0xFFFF && pos >= 20
                    && tail[pos - 20] == 'P' && tail[pos - 19] == 'K' && tail[pos - 18] == 6 && tail[pos - 17] == 7)
                {
                    var eocd64Off = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(pos - 12, 8));
                    if (eocd64Off >= 0 && eocd64Off + 56 <= len)
                    {
                        var hdr = new byte[56];
                        stream.Position = eocd64Off;
                        var hRead = 0;
                        while (hRead < 56)
                        {
                            var n = stream.Read(hdr, hRead, 56 - hRead);
                            if (n <= 0) break;
                            hRead += n;
                        }
                        if (hRead == 56 && hdr[0] == 'P' && hdr[1] == 'K' && hdr[2] == 6 && hdr[3] == 6)
                        {
                            var total64 = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(32, 8));
                            if (total64 > (ulong)MaxZipEntries)
                                throw new ResourceLimitExceededException($"The package contains more than {MaxZipEntries:N0} entries.");
                        }
                    }
                }
                return;
            }
        }
        finally
        {
            stream.Position = saved;
        }
    }

    private static void CheckZipEntryCount(ReadOnlySpan<byte> data)
    {
        if (data.Length < 22) return;
        var minPos = Math.Max(0, data.Length - 65_557);
        for (var pos = data.Length - 22; pos >= minPos; pos--)
        {
            if (data[pos] != 'P' || data[pos + 1] != 'K' || data[pos + 2] != 5 || data[pos + 3] != 6) continue;
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 20, 2));
            if (pos + 22 + commentLen != data.Length) continue;
            var totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 10, 2));
            if (totalEntries == 0xFFFF && pos >= 20
                && data[pos - 20] == 'P' && data[pos - 19] == 'K' && data[pos - 18] == 6 && data[pos - 17] == 7)
            {
                var eocd64Off = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos - 12, 8));
                if (eocd64Off >= 0 && eocd64Off + 56 <= data.Length
                    && data[(int)eocd64Off] == 'P' && data[(int)eocd64Off + 1] == 'K'
                    && data[(int)eocd64Off + 2] == 6 && data[(int)eocd64Off + 3] == 6)
                {
                    var total64 = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice((int)eocd64Off + 32, 8));
                    if (total64 > (ulong)MaxZipEntries)
                        throw new ResourceLimitExceededException($"The package contains more than {MaxZipEntries:N0} entries.");
                }
            }
            return;
        }
    }

    /// <summary>Hash-flood-resistant ordinal string comparer (standard randomized comparer on .NET 6+, seeded on .NET Framework).</summary>
    public static IEqualityComparer<string> SafeOrdinalComparer =>
#if NETFRAMEWORK
        SeededOrdinalComparer.Sensitive;
#else
        StringComparer.Ordinal;
#endif

    /// <summary>Hash-flood-resistant case-insensitive string comparer (standard randomized comparer on .NET 6+, seeded on .NET Framework).</summary>
    public static IEqualityComparer<string> SafeOrdinalIgnoreCaseComparer =>
#if NETFRAMEWORK
        SeededOrdinalComparer.Insensitive;
#else
        StringComparer.OrdinalIgnoreCase;
#endif

#if NETFRAMEWORK
    private sealed class SeededOrdinalComparer : IEqualityComparer<string>
    {
        private static readonly uint Seed = CreateSeed();
        public static readonly SeededOrdinalComparer Sensitive = new(false);
        public static readonly SeededOrdinalComparer Insensitive = new(true);
        private readonly bool _ignoreCase;
        private SeededOrdinalComparer(bool ignoreCase) => _ignoreCase = ignoreCase;

        private static uint CreateSeed()
        {
            var bytes = new byte[4];
            using var rng = System.Security.Cryptography.RandomNumberGenerator.Create();
            rng.GetBytes(bytes);
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }

        public bool Equals(string? x, string? y) =>
            string.Equals(x, y, _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        public int GetHashCode(string obj)
        {
            if (obj == null) return 0;
            uint h = Seed ^ 2166136261u;
            for (var i = 0; i < obj.Length; i++)
            {
                var c = obj[i];
                if (_ignoreCase && c is >= 'A' and <= 'Z') c = (char)(c | 0x20);
                h ^= c;
                h *= 16777619u;
            }
            h ^= h >> 16;
            return (int)h;
        }
    }
#endif

    /// <summary>The whole entry, at most <paramref name="max"/> bytes whatever its header says.</summary>
    public static byte[] ReadAll(ZipArchiveEntry entry, long max = MaxPartBytes)
    {
        if (entry.Length > max) throw TooLarge(entry.FullName, max);
        using var stream = Open(entry, max);
        // Never trust the declared ZIP entry size to pre-allocate up to 256 MB before reading a byte.
        var initialCapacity = (int)Math.Clamp(entry.Length, 0, 65_536);
        using var buffer = new MemoryStream(initialCapacity);
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>The entry as a stream that fails once more than <paramref name="max"/> bytes come out of it.</summary>
    public static Stream Open(ZipArchiveEntry entry, long max = MaxPartBytes)
    {
        if (entry.Length > max) throw TooLarge(entry.FullName, max);
        return new LimitedStream(entry.Open(), max, entry.FullName);
    }

    /// <summary>Wraps a decompression stream (deflate, LZX, ...) so it cannot inflate past <paramref name="max"/> bytes.</summary>
    public static Stream Limit(Stream inner, long max = MaxPartBytes, string name = "stream") => new LimitedStream(inner, max, name);

    /// <summary>No DTD processing at all (Office/ODF/XPS parts never need one): no external entities, no entity expansion.</summary>
    public static readonly XmlReaderSettings Xml = new() { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };

    // what XDocument.Load / Parse use by default (whitespace-only text dropped), minus the DTD
    private static readonly XmlReaderSettings Tree = new() { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true };

    public static XDocument LoadXml(Stream stream)
    {
        using var reader = Depth(stream, Tree);
        return XDocument.Load(reader);
    }

    public static XDocument ParseXml(string text)
    {
        using var reader = Depth(new StringReader(text), Tree);
        return XDocument.Load(reader);
    }

    /// <summary>
    /// A reader that fails once elements nest deeper than <see cref="MaxXmlDepth"/> or total nodes exceed <see cref="MaxXmlNodes"/>.
    /// Needed before building a tree (XDocument.Load, XNode.ReadFrom): each node added walks up to the root, so a deep part costs depth squared.
    /// </summary>
    public static XmlReader Depth(Stream stream, XmlReaderSettings settings)
    {
        var names = new LimitedNames();
        return new DepthLimitedReader(XmlReader.Create(stream, names.In(settings)), names, tree: true);
    }

    public static XmlReader Depth(TextReader text, XmlReaderSettings settings)
    {
        var names = new LimitedNames();
        return new DepthLimitedReader(XmlReader.Create(text, names.In(settings)), names, tree: true);
    }

    /// <summary>
    /// Like <see cref="Depth(Stream, XmlReaderSettings)"/>, for a part that is read node by node and not kept: its nodes and attributes are not counted, only
    /// the size of the part bounds them. A worksheet has five nodes a cell, and most of its rows may lie past the last one printed.
    /// </summary>
    public static XmlReader Streamed(Stream stream, XmlReaderSettings settings)
    {
        var names = new LimitedNames();
        return new DepthLimitedReader(XmlReader.Create(stream, names.In(settings)), names, tree: false);
    }

    /// <summary>
    /// The names a reader meets. It asks for each of them while it parses, so this is where a tag of millions of attributes can
    /// be stopped: <see cref="XmlReader.Read"/> returns only once it holds them all, some hundred bytes for five in the file.
    /// </summary>
    private sealed class LimitedNames : NameTable
    {
        private int _count, _chars;

        /// <summary>Names asked for since the last node.</summary>
        public int InTag;

        public XmlReaderSettings In(XmlReaderSettings settings)
        {
            settings = settings.Clone();                             // the settings are shared, the names belong to one reader
            settings.NameTable = this;
            return settings;
        }

        public override string Add(char[] key, int start, int len)
        {
            if (++InTag > MaxTagNames) ThrowLimit($"An XML tag holds more than {MaxTagNames:N0} names.");
            if ((InTag & 4095) == 0) Check();
            return Get(key, start, len) ?? Kept(base.Add(key, start, len));
        }

        public override string Add(string key) => Get(key) ?? Kept(base.Add(key));

        private string Kept(string name)
        {
            _chars += Math.Min(name.Length, MaxXmlNameChars);
            if (++_count > MaxXmlNames || _chars > MaxXmlNameChars) ThrowLimit("An XML part has too many different names.");
            return name;
        }
    }

    private sealed class DepthLimitedReader(XmlReader inner, LimitedNames names, bool tree) : XmlReader
    {
        private int _reads;

        public override bool Read()
        {
            names.InTag = 0;
            var more = inner.Read();
            if (more)
            {
                if (tree)
                {
                    ConsumeXmlNode();
                    if (inner.NodeType == XmlNodeType.Element) ConsumeXmlAttributes(inner.AttributeCount);
                }
                else if ((++_reads & 1023) == 0) Check();
                if (inner.Depth > MaxXmlDepth) throw new ResourceLimitExceededException($"XML nested deeper than {MaxXmlDepth} levels");
            }
            return more;
        }

        public override int AttributeCount => inner.AttributeCount;
        public override string BaseURI => inner.BaseURI;
        public override int Depth => inner.Depth;
        public override bool EOF => inner.EOF;
        public override bool HasValue => inner.HasValue;
        public override bool IsDefault => inner.IsDefault;
        public override bool IsEmptyElement => inner.IsEmptyElement;
        public override string LocalName => inner.LocalName;
        public override string Name => inner.Name;
        public override string NamespaceURI => inner.NamespaceURI;
        public override XmlNameTable NameTable => inner.NameTable;
        public override XmlNodeType NodeType => inner.NodeType;
        public override string Prefix => inner.Prefix;
        public override ReadState ReadState => inner.ReadState;
        public override string Value => inner.Value;
        public override XmlSpace XmlSpace => inner.XmlSpace;
        public override string XmlLang => inner.XmlLang;
        public override XmlReaderSettings? Settings => inner.Settings;
        public override string GetAttribute(int i) => inner.GetAttribute(i);
        public override string? GetAttribute(string name) => inner.GetAttribute(name);
        public override string? GetAttribute(string name, string? namespaceURI) => inner.GetAttribute(name, namespaceURI);
        public override string? LookupNamespace(string prefix) => inner.LookupNamespace(prefix);
        public override void MoveToAttribute(int i) => inner.MoveToAttribute(i);
        public override bool MoveToAttribute(string name) => inner.MoveToAttribute(name);
        public override bool MoveToAttribute(string name, string? ns) => inner.MoveToAttribute(name, ns);
        public override bool MoveToElement() => inner.MoveToElement();
        public override bool MoveToFirstAttribute() => inner.MoveToFirstAttribute();
        public override bool MoveToNextAttribute() => inner.MoveToNextAttribute();
        public override bool ReadAttributeValue() => inner.ReadAttributeValue();
        public override void ResolveEntity() => inner.ResolveEntity();
        public override void Close() => inner.Close();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// An embedded picture for drawing: Skia decodes lazily at full size, so the header is checked first. Too large: a JPEG is
    /// decoded at 1/2, 1/4 or 1/8 scale until it fits, anything else is left out (null), as an undecodable picture is.
    /// </summary>
    public static SKImage? Image(byte[]? encoded)
    {
        if (encoded == null || encoded.Length == 0) return null;
        using var data = SKData.CreateCopy(encoded);
        return Image(data);
    }

    public static SKImage? Image(SKData data)
    {
        try
        {
            using var codec = SKCodec.Create(data);
            if (codec == null) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0) return null;
            var pixels = (long)info.Width * info.Height;
            if (pixels <= MaxEmbeddedPixels)
            {
                // decoded only while it is drawn: what stays in memory is the encoded picture
                if (!TryConsumeImage(data.Size, pixels)) return null;
                return SKImage.FromEncodedData(data);
            }
            for (var scale = 0.5f; scale >= 0.125f; scale /= 2)
            {
                var size = codec.GetScaledDimensions(scale);
                var scaledPixels = (long)size.Width * size.Height;
                if (scaledPixels > MaxEmbeddedPixels) continue;
                if (size.Width >= info.Width) return null;              // codec cannot scale while decoding
                if (!TryConsumeImage(scaledPixels * 4L, pixels)) return null;
                using var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
                if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
                return SKImage.FromBitmap(bitmap);
            }
            return null;
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// True for the <see cref="ArgumentException"/> that .NET Framework throws while reading the directory of a ZIP whose
    /// entry names hold characters a path cannot ("Illegal characters in path"): a damaged package, which .NET reads fine.
    /// </summary>
    public static bool IsDamagedZipName(Exception e)
    {
#if NETFRAMEWORK
        return e is ArgumentException && !(e is ArgumentOutOfRangeException)
            && new System.Diagnostics.StackTrace(e).GetFrames()?.Any(f => f.GetMethod()?.DeclaringType == typeof(ZipArchive)) == true;
#else
        return false;
#endif
    }

    private static ResourceLimitExceededException TooLarge(string name, long max) =>
        new($"'{name}' is larger than {max >> 20} MB once decompressed");

    private sealed class LimitedStream(Stream inner, long max, string name) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

#if NETFRAMEWORK
        public int Read(Span<byte> buffer)   // Stream has no span overload to override before .NET Core 2.1
#else
        public override int Read(Span<byte> buffer)
#endif
        {
            t_cancellation.ThrowIfCancellationRequested();
            var n = inner.Read(buffer);
            _read += n;
            if (_read > max) throw TooLarge(name, max);
            ConsumeDecompressed(n);
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
