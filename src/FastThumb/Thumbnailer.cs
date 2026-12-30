using System.Buffers;
using System.Diagnostics;
using FastThumb.Cells;
using FastThumb.Images;
using FastThumb.Layout;
using FastThumb.Scene;
using FastThumb.Slides;
using SkiaSharp;

namespace FastThumb;

/// <summary>
/// The single entry point: bytes, a stream or a file in; thumbnails (+ preview.pdf) out. Every format goes through here:
///   detect → PDF: PDFium page 1 → image: fast managed TIFF / libvips / Skia → video: one frame (thumbvideo)
///   → anything else: layout to pages (flow documents, slides or sheets) → page 1 bitmap + PDF of all pages
///   → pyramid SIMD resize + parallel PNG / libvips WebP-JPEG.
/// Adding a format means adding a reader and one line in FormatDetector; nothing here changes.
/// Thread-safe: independent files can be processed in parallel.
/// </summary>
internal static class Thumbnailer
{
    /// <summary>Runs libvips process-wide initialization (once) without processing anything.</summary>
    public static void ApplyProcessSettings() => VipsInit.Ensure();

    /// <summary>Thumbnails for an input held in memory. The caller has validated <paramref name="options"/>.</summary>
    public static ThumbnailResult Create(byte[] data, string? extension, ThumbnailOptions options)
    {
        try { return CreateFromMemory(data, extension, options); }
        // the input is in memory by now, so an I/O error can only come from parsing it (a ZIP directory or a record that
        // runs past the end): that is a damaged file, not a failing device
        catch (IOException e)
        {
            throw new InvalidDocumentException($"The file is damaged ({e.Message})", e);
        }
    }

    /// <summary>Zero-LOH disposable variant of <see cref="Create(byte[], string?, ThumbnailOptions)"/>.</summary>
    public static OwnedThumbnailResult CreateOwned(byte[] data, string? extension, ThumbnailOptions options)
    {
        try { return CreateOwnedFromMemory(data, extension, options); }
        catch (IOException e)
        {
            throw new InvalidDocumentException($"The file is damaged ({e.Message})", e);
        }
    }

    /// <summary>Zero-LOH disposable variant of <see cref="Create(Stream, string?, ThumbnailOptions)"/>.</summary>
    public static OwnedThumbnailResult CreateOwned(Stream stream, string? extension, ThumbnailOptions options) =>
        Read(stream, extension, options, video => CreateOwnedVideo(video, options), data => CreateOwned(data, extension, options));

    private static OwnedThumbnailResult CreateOwnedFromMemory(byte[] data, string? extension, ThumbnailOptions options)
    {
        var format = FormatDetector.Detect(data, extension);
        if (format == DocumentFormat.Video)
        {
            using var video = new MemoryStream(data, false);
            return CreateOwnedVideo(video, options);
        }

        var clock = Stopwatch.StartNew();
        var want = new Wanted(options);
        var ownedEntries = new List<PyramidEncoder.OwnedEntry>();
        var owners = new List<IMemoryOwner<byte>>();
        try
        {
            if (format == DocumentFormat.Image)
            {
                if (!want.Picture) return BuildOwned(format, 1, ownedEntries, owners, null, default, want, null);
                ThumbnailPlaceholder? placeholder;
                var inflated = ManagedImages.Inflated(data, options.Limits.MaxInputBytes);
                var needIcc = options.Format == ThumbnailFormat.Png;
                using (var original = DecodeToBuffer(inflated, extension, new(options.Limits.MaxPixels, BigEnough(options, want)) { MaxIccBytes = options.Limits.MaxIccProfileBytes }, options.EncodeInParallel, dropOpaqueAlpha: true, readIcc: needIcc))
                    placeholder = EncodeImageBufferOwned(original, ownedEntries, owners, options, want);
                return BuildOwned(format, 1, ownedEntries, owners, null, new(TimeSpan.Zero, TimeSpan.Zero, clock.Elapsed), want, placeholder);
            }

            if (format == DocumentFormat.Pdf)
            {
                var layers = PdfPreflight.Check(data, want.Text ? options.MaxPages ?? DefaultMaxTextPages : 1);
                List<string>? texts = null;
                var count = 0;
                if (want.Text) texts = Pdfium.PageTexts(data, options.MaxPages ?? DefaultMaxTextPages, out count);
                bool More() => (options.MaxPages is { } max && count > max) || (texts != null && count > texts.Count);
                if (!want.Picture)
                {
                    if (texts == null) count = Pdfium.PageCount(data);
                    return BuildOwned(format, count, ownedEntries, owners, null, new(Lap(clock), TimeSpan.Zero, TimeSpan.Zero), want, null, texts, More());
                }
                if (Images.IllustratorPdf.Placeholder(data) is { } thumbnail)
                {
                    if (texts == null) count = Pdfium.PageCount(data);
                    ThumbnailPlaceholder? fromThumbnail;
                    using (var picture = DecodeEmbeddedToBuffer(thumbnail, new(options.Limits.MaxPixels, BigEnough(options, want)) { MaxIccBytes = options.Limits.MaxIccProfileBytes }, options.EncodeInParallel))
                        fromThumbnail = EncodeImageBufferOwned(picture, ownedEntries, owners, options, want);
                    return BuildOwned(format, count, ownedEntries, owners, null, new(Lap(clock), TimeSpan.Zero, Lap(clock)), want, fromThumbnail, texts, More());
                }
                var longSide = !want.Images ? PlaceholderSide
                    : options.Fit == ThumbnailFit.Cover && options.Sizes.Count > 0 ? MasterSide(Pdfium.FirstPageSize(data), options)
                    : options.Sizes.Count > 0 ? options.Sizes.Max() : 0;
                var fullDpi = want.Images && options.IncludeFullSize ? options.PageDpi ?? 72 : 0;
                using var bitmap = Pdfium.RenderPage(data, 0, longSide, fullDpi, PdfPreflight.PixelsFor(layers, options.Limits.MaxPixels), out var width, out var height, out count);
                var render = Lap(clock);
                (width, height) = Fit(width, height, options.Limits.MaxPixels);
                var placeholder = EncodeBitmapOwned(bitmap, width, height, ownedEntries, owners, options, want, cropTop: true);
                return BuildOwned(format, count, ownedEntries, owners, null, new(render, TimeSpan.Zero, Lap(clock)), want, placeholder, texts, More());
            }

            try
            {
                using var document = Layout(data, format, options.MaxPages, out var more);
                var first = document.Pages[0];
                TimeSpan render, pdfTime = TimeSpan.Zero, encode = TimeSpan.Zero;
                SKBitmap? master = null;
                ThumbnailPlaceholder? placeholder = null;
                try
                {
                    if (want.Picture)
                    {
                        var maxPixels = options.Limits.MaxPixels;
                        var dpi = options.PageDpi ?? 96;
                        var (fullWidth, fullHeight) = Fit(first.Width * dpi / 72, first.Height * dpi / 72, maxPixels);
                        var longSide = !want.Images ? PlaceholderSide
                            : Math.Max(options.Sizes.Count > 0 ? MasterSide(first.Width, first.Height, options) : 0,
                                options.IncludeFullSize ? Math.Max(fullWidth, fullHeight) : 0);
                        var (masterWidth, masterHeight) = Fit((double)first.Width * longSide / Math.Max(first.Width, first.Height),
                            (double)first.Height * longSide / Math.Max(first.Width, first.Height), maxPixels);
                        master = first.ToBitmap(Math.Max(masterWidth, masterHeight));
                        render = Lap(clock);
                        placeholder = EncodeBitmapOwned(master, fullWidth, fullHeight, ownedEntries, owners, options, want, cropTop: true);
                        encode = Lap(clock);
                    }
                    else render = Lap(clock);
                    byte[]? pdf = null;
                    if (want.Pdf)
                    {
                        Guard.Check();
                        pdf = document.ToPdf();
                        pdfTime = Lap(clock);
                    }
                    List<string>? texts = null;
                    if (want.Text)
                    {
                        texts = new List<string>(document.Pages.Count);
                        foreach (var page in document.Pages) texts.Add(PageText.Read(page));
                        render += Lap(clock);
                    }
                    return BuildOwned(format, document.Pages.Count, ownedEntries, owners, pdf, new(render, pdfTime, encode), want, placeholder, texts, more);
                }
                finally { master?.Dispose(); }
            }
            catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or System.Xml.XmlException or FormatException
                or OverflowException or KeyNotFoundException or InvalidCastException or NullReferenceException or DivideByZeroException)
            {
                throw new InvalidDocumentException($"The document is damaged ({e.GetType().Name}: {e.Message})", e);
            }
        }
        catch
        {
            foreach (var o in owners) o.Dispose();
            throw;
        }
    }

    private static OwnedThumbnailResult CreateOwnedVideo(Stream stream, ThumbnailOptions options)
    {
        var ownedEntries = new List<PyramidEncoder.OwnedEntry>();
        var owners = new List<IMemoryOwner<byte>>();
        var want = new Wanted(options);
        if (!want.Picture) return BuildOwned(DocumentFormat.Video, 1, ownedEntries, owners, null, default, want, null);
        try
        {
            var clock = Stopwatch.StartNew();
            using var frame = Video.VideoFrame.GrabBuffer(stream, out _, options.Video.Position, (int)Math.Min(int.MaxValue, options.Video.Timeout.TotalMilliseconds));
            var grab = Lap(clock);
            var placeholder = EncodeImageBufferOwned(frame, ownedEntries, owners, options, want);
            return BuildOwned(DocumentFormat.Video, 1, ownedEntries, owners, null, new(grab, TimeSpan.Zero, Lap(clock)), want, placeholder);
        }
        catch
        {
            foreach (var o in owners) o.Dispose();
            throw;
        }
    }

    private static OwnedThumbnailResult BuildOwned(
        DocumentFormat format,
        int pageCount,
        List<PyramidEncoder.OwnedEntry> entries,
        List<IMemoryOwner<byte>> owners,
        byte[]? pdf,
        ThumbnailTimings timings,
        Wanted want,
        ThumbnailPlaceholder? placeholder,
        IReadOnlyList<string>? texts = null,
        bool hasMorePages = false)
    {
        var images = new List<OwnedThumbnail>(entries.Count);
        var result = new OwnedThumbnailResult(format, pageCount, images, owners.ToArray(), pdf, timings);
        foreach (var e in entries)
            images.Add(new OwnedThumbnail(result, e.MaxDimension, e.Width, e.Height, e.Format, e.Data));
        return result.With(want.Text ? texts ?? [] : null, placeholder, hasMorePages);
    }

    private static ThumbnailResult CreateFromMemory(byte[] data, string? extension, ThumbnailOptions options)
    {
        var format = FormatDetector.Detect(data, extension);
        if (format == DocumentFormat.Video)
        {
            using var video = new MemoryStream(data, false);
            return CreateVideo(video, options);
        }

        var clock = Stopwatch.StartNew();
        var want = new Wanted(options);
        var images = new List<Thumbnail>();
        if (format == DocumentFormat.Image)
        {
            if (!want.Picture) return Finish(new ThumbnailResult(format, 1, images, null, default), want, null);
            ThumbnailPlaceholder? placeholder;
            var inflated = ManagedImages.Inflated(data, options.Limits.MaxInputBytes);
            var needIcc = options.Format == ThumbnailFormat.Png;
            using (var original = DecodeToBuffer(inflated, extension, new(options.Limits.MaxPixels, BigEnough(options, want)) { MaxIccBytes = options.Limits.MaxIccProfileBytes }, options.EncodeInParallel, dropOpaqueAlpha: true, readIcc: needIcc))
                placeholder = EncodeImageBuffer(original, images, options, want);
            return Finish(new ThumbnailResult(format, 1, images, null, new(TimeSpan.Zero, TimeSpan.Zero, clock.Elapsed)), want, placeholder);
        }

        if (format == DocumentFormat.Pdf)
        {
            // PDFium has no limit on the work of a page and takes the process down with it: the pages it is about to
            // load (page 1 is the one drawn, text is read from the first ones) are measured first
            var layers = PdfPreflight.Check(data, want.Text ? options.MaxPages ?? DefaultMaxTextPages : 1);
            List<string>? texts = null;
            var count = 0;
            if (want.Text) texts = Pdfium.PageTexts(data, options.MaxPages ?? DefaultMaxTextPages, out count);
            bool More() => (options.MaxPages is { } max && count > max) || (texts != null && count > texts.Count);
            if (!want.Picture)
            {
                if (texts == null) count = Pdfium.PageCount(data);
                return Finish(new ThumbnailResult(format, count, images, null, new(Lap(clock), TimeSpan.Zero, TimeSpan.Zero)), want, null, texts, More());
            }
            // an Illustrator file saved without PDF content: its page is only a notice, its XMP thumbnail is the picture
            if (Images.IllustratorPdf.Placeholder(data) is { } thumbnail)
            {
                if (texts == null) count = Pdfium.PageCount(data);
                ThumbnailPlaceholder? fromThumbnail;
                using (var picture = DecodeEmbeddedToBuffer(thumbnail, new(options.Limits.MaxPixels, BigEnough(options, want)) { MaxIccBytes = options.Limits.MaxIccProfileBytes }, options.EncodeInParallel))
                    fromThumbnail = EncodeImageBuffer(picture, images, options, want);
                return Finish(new ThumbnailResult(format, count, images, null, new(Lap(clock), TimeSpan.Zero, Lap(clock))), want, fromThumbnail, texts, More());
            }
            // page 1 is drawn once, large enough for the largest size and for the full size (PageDpi, 72 DPI by default)
            var longSide = !want.Images ? PlaceholderSide
                : options.Fit == ThumbnailFit.Cover && options.Sizes.Count > 0 ? MasterSide(Pdfium.FirstPageSize(data), options)
                : options.Sizes.Count > 0 ? options.Sizes.Max() : 0;
            var fullDpi = want.Images && options.IncludeFullSize ? options.PageDpi ?? 72 : 0;
            using var bitmap = Pdfium.RenderPage(data, 0, longSide, fullDpi, PdfPreflight.PixelsFor(layers, options.Limits.MaxPixels), out var width, out var height, out count);
            var render = Lap(clock);
            (width, height) = Fit(width, height, options.Limits.MaxPixels);
            var placeholder = EncodeBitmap(bitmap, width, height, images, options, want, cropTop: true);
            return Finish(new ThumbnailResult(format, count, images, null, new(render, TimeSpan.Zero, Lap(clock))), want, placeholder, texts, More());
        }

        try { return CreateDocument(data, format, options, images, clock, want); }
        // a damaged document surfaces from the readers as whatever the broken field tripped over (an index, a number, XML
        // syntax); callers get one type for "bad file", and ArgumentException keeps meaning "bad options"
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or System.Xml.XmlException or FormatException
            or OverflowException or KeyNotFoundException or InvalidCastException or NullReferenceException or DivideByZeroException)
        {
            throw new InvalidDocumentException($"The document is damaged ({e.GetType().Name}: {e.Message})", e);
        }
    }

    /// <summary>Pages of a PDF read for text when <see cref="ThumbnailOptions.MaxPages"/> is not set (the layout limit of documents).</summary>
    private const int DefaultMaxTextPages = 3000;

    /// <summary>Long side of the picture a placeholder is made from: ThumbHash takes at most 100 x 100 px.</summary>
    private const int PlaceholderSide = 100;

    /// <summary>The requested outputs of one call.</summary>
    private readonly struct Wanted(ThumbnailOptions options)
    {
        public bool Images { get; } = (options.Outputs & ThumbnailOutputs.Images) != 0;
        public bool Pdf { get; } = (options.Outputs & ThumbnailOutputs.PreviewPdf) != 0;
        public bool Text { get; } = (options.Outputs & ThumbnailOutputs.Text) != 0;
        public bool Placeholder { get; } = (options.Outputs & ThumbnailOutputs.Placeholder) != 0;

        /// <summary>Page 1, the image or the frame has to be decoded or drawn.</summary>
        public bool Picture => Images || Placeholder;
    }

    private static ThumbnailResult Finish(ThumbnailResult result, Wanted want, ThumbnailPlaceholder? placeholder,
        IReadOnlyList<string>? texts = null, bool hasMorePages = false) =>
        result.With(want.Text ? texts ?? [] : null, placeholder, hasMorePages);

    private static ThumbnailResult CreateDocument(byte[] data, DocumentFormat format, ThumbnailOptions options, List<Thumbnail> images,
        Stopwatch clock, Wanted want)
    {
        using var document = Layout(data, format, options.MaxPages, out var more);
        var first = document.Pages[0];
        TimeSpan render, pdfTime = TimeSpan.Zero, encode = TimeSpan.Zero;
        SKBitmap? master = null;
        ThumbnailPlaceholder? placeholder = null;
        try
        {
            if (want.Picture)
            {
                // the full size is the page at PageDpi, by default 96 DPI, the usual screen resolution for office documents
                // (page sizes come from the file: within MaxPixels, and the master too). The master is drawn once, large
                // enough for the largest size and for the full size, so nothing is enlarged from it.
                var maxPixels = options.Limits.MaxPixels;
                var dpi = options.PageDpi ?? 96;
                var (fullWidth, fullHeight) = Fit(first.Width * dpi / 72, first.Height * dpi / 72, maxPixels);
                var longSide = !want.Images ? PlaceholderSide
                    : Math.Max(options.Sizes.Count > 0 ? MasterSide(first.Width, first.Height, options) : 0,
                        options.IncludeFullSize ? Math.Max(fullWidth, fullHeight) : 0);
                var (masterWidth, masterHeight) = Fit((double)first.Width * longSide / Math.Max(first.Width, first.Height),
                    (double)first.Height * longSide / Math.Max(first.Width, first.Height), maxPixels);
                master = first.ToBitmap(Math.Max(masterWidth, masterHeight));
                render = Lap(clock);
                placeholder = EncodeBitmap(master, fullWidth, fullHeight, images, options, want, cropTop: true);
                encode = Lap(clock);
            }
            else render = Lap(clock);
            byte[]? pdf = null;
            if (want.Pdf)
            {
                Guard.Check();
                pdf = document.ToPdf();
                pdfTime = Lap(clock);
            }
            List<string>? texts = null;
            if (want.Text)
            {
                texts = new List<string>(document.Pages.Count);
                foreach (var page in document.Pages) texts.Add(PageText.Read(page));
                render += Lap(clock);
            }
            return Finish(new ThumbnailResult(format, document.Pages.Count, images, pdf, new(render, pdfTime, encode)), want, placeholder, texts, more);
        }
        finally { master?.Dispose(); }
    }

    /// <summary>
    /// Long side of page 1 when it is drawn: enough for the largest size, and for <see cref="ThumbnailFit.Cover"/> enough that
    /// the page covers the whole box (a portrait page in a square box is drawn taller than the size).
    /// </summary>
    private static int MasterSide((double Width, double Height) page, ThumbnailOptions options) => MasterSide(page.Width, page.Height, options);

    private static int MasterSide(double pageWidth, double pageHeight, ThumbnailOptions options)
    {
        if (options.Sizes.Count == 0) return 0;
        if (options.Fit != ThumbnailFit.Cover) return options.Sizes.Max();
        double longest = 0;
        foreach (var size in options.Sizes)
        {
            var (boxWidth, boxHeight) = CoverBox(size, options.AspectRatio);
            var scale = Math.Max(boxWidth / pageWidth, boxHeight / pageHeight);
            longest = Math.Max(longest, scale * Math.Max(pageWidth, pageHeight));
        }
        return (int)Math.Min(65500, Math.Ceiling(longest));
    }

    /// <summary>
    /// Whether a picture of a given size still gives every requested output as the full picture would: the full size needs
    /// every pixel; each size needs its long side (Fit) or its whole box (Cover); a placeholder needs 100 px.
    /// Only decoders that can decode at a reduced size use it (JPEG 2000).
    /// </summary>
    private static Func<int, int, bool> BigEnough(ThumbnailOptions options, Wanted want)
    {
        if (want.Images && options.IncludeFullSize) return static (_, _) => false;
        var sizes = want.Images ? options.Sizes.ToArray() : [];
        var placeholder = want.Placeholder;
        var cover = options.Fit == ThumbnailFit.Cover;
        var aspect = options.AspectRatio;
        return (width, height) =>
        {
            if (placeholder && Math.Max(width, height) < PlaceholderSide) return false;
            foreach (var size in sizes)
            {
                if (!cover) { if (Math.Max(width, height) < size) return false; continue; }
                var (boxWidth, boxHeight) = CoverBox(size, aspect);
                if (width < boxWidth || height < boxHeight) return false;
            }
            return true;
        };
    }

    /// <summary>The box of one size for <see cref="ThumbnailFit.Cover"/>: its longer side is the size.</summary>
    private static (int Width, int Height) CoverBox(int size, double aspectRatio) => aspectRatio >= 1
        ? (size, Math.Max(1, (int)Math.Round(size / aspectRatio)))
        : (Math.Max(1, (int)Math.Round(size * aspectRatio)), size);

    /// <summary>
    /// Same as the byte[] overload, from a stream. A seekable video is read in place (only its header and the frame that is
    /// taken); every other format is read whole first. The stream is read from its current position and is not disposed.
    /// </summary>
    public static ThumbnailResult Create(Stream stream, string? extension, ThumbnailOptions options) =>
        Read(stream, extension, options, video => CreateVideo(video, options), data => Create(data, extension, options));

    /// <summary>
    /// A seekable video goes to <paramref name="video"/> as a stream starting at the current position (read in place);
    /// any other input is read into memory, within <see cref="ResourceLimits.MaxInputBytes"/>, and goes to <paramref name="other"/>.
    /// </summary>
    public static T Read<T>(Stream stream, string? extension, ThumbnailOptions options, Func<Stream, T> video, Func<byte[], T> other)
    {
        if (stream.CanSeek)
        {
            var start = stream.Position;
            Span<byte> head = stackalloc byte[512];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            stream.Position = start;
            if (FormatDetector.IsVideo(head[..read], extension))
                return start == 0 ? video(stream) : video(new SubStream(stream, start));
            // known length: one exact buffer instead of a growing MemoryStream and a copy of it
            var length = stream.Length - start;
            if (length > options.Limits.MaxInputBytes) throw TooLarge(options);
            var data = GC.AllocateUninitializedArray<byte>((int)length);
            stream.ReadExactly(data);
            return other(data);
        }
        return other(ReadAll(stream, options));
    }

    /// <summary>
    /// The rest of a non-seekable stream in one array of its exact length, within <see cref="ResourceLimits.MaxInputBytes"/>.
    /// </summary>
    public static byte[] ReadAll(Stream stream, ThumbnailOptions options)
    {
        var buffer = new ChunkedBuffer(options);
        for (int n; (n = stream.Read(buffer.Space().Span)) > 0;)
        {
            buffer.Advance(n);
            Guard.Check();
        }
        return buffer.ToArray();
    }

    /// <summary>Same as <see cref="ReadAll"/>, reading asynchronously.</summary>
    public static async Task<byte[]> ReadAllAsync(Stream stream, ThumbnailOptions options, CancellationToken cancellationToken)
    {
        var buffer = new ChunkedBuffer(options);
        for (int n; (n = await stream.ReadAsync(buffer.Space(), cancellationToken).ConfigureAwait(false)) > 0;) buffer.Advance(n);
        return buffer.ToArray();
    }

    /// <summary>
    /// Bytes of unknown length kept in chunks that grow to 4 MiB, then copied once into an array of the exact length. A
    /// growing MemoryStream would hold up to twice the input in spare capacity, and its buffer would still need a copy to
    /// become an exact array; here the chunks can be collected as soon as the array is made, so only the input itself stays
    /// in memory while it is processed.
    /// </summary>
    private sealed class ChunkedBuffer(ThumbnailOptions options)
    {
        private const int FirstChunk = 64 << 10, LargestChunk = 4 << 20;
        private readonly List<byte[]> _chunks = [];
        private int _used;      // bytes used in the last chunk
        private long _length;

        /// <summary>Free space at the end, at least one byte, never past the input limit plus one byte (to detect it).</summary>
        public Memory<byte> Space()
        {
            if (_chunks.Count == 0 || _used == _chunks[^1].Length)
            {
                var size = _chunks.Count == 0 ? FirstChunk : Math.Min(LargestChunk, _chunks[^1].Length * 2);
                _chunks.Add(GC.AllocateUninitializedArray<byte>(size));
                _used = 0;
            }
            var room = (int)Math.Min(_chunks[^1].Length - _used, options.Limits.MaxInputBytes - _length + 1);
            return _chunks[^1].AsMemory(_used, room);
        }

        public void Advance(int count)
        {
            _used += count;
            _length += count;
            if (_length > options.Limits.MaxInputBytes) throw TooLarge(options);
        }

        public byte[] ToArray()
        {
            var data = GC.AllocateUninitializedArray<byte>((int)_length);
            var at = 0;
            for (var i = 0; i < _chunks.Count; i++)
            {
                var count = i == _chunks.Count - 1 ? _used : _chunks[i].Length;
                _chunks[i].AsSpan(0, count).CopyTo(data.AsSpan(at));
                at += count;
            }
            _chunks.Clear();
            return data;
        }
    }

    public static ResourceLimitExceededException TooLarge(ThumbnailOptions options) =>
        new($"The input is larger than {options.Limits.MaxInputBytes:N0} bytes (ResourceLimits.MaxInputBytes).");

    /// <summary>Video: one frame (the middle by default), then the same size set as an image file.</summary>
    private static ThumbnailResult CreateVideo(Stream stream, ThumbnailOptions options)
    {
        var images = new List<Thumbnail>();
        var want = new Wanted(options);
        if (!want.Picture) return Finish(new ThumbnailResult(DocumentFormat.Video, 1, images, null, default), want, null);
        var clock = Stopwatch.StartNew();
        using var frame = Video.VideoFrame.GrabBuffer(stream, out _, options.Video.Position, (int)Math.Min(int.MaxValue, options.Video.Timeout.TotalMilliseconds));
        var grab = Lap(clock);
        var placeholder = EncodeImageBuffer(frame, images, options, want);
        return Finish(new ThumbnailResult(DocumentFormat.Video, 1, images, null, new(grab, TimeSpan.Zero, Lap(clock))), want, placeholder);
    }

    /// <summary>Lays a document out into pages: flow documents are paginated, slides and sheets have their own renderers.</summary>
    public static PagedDocument Layout(byte[] data, DocumentFormat format) => Layout(data, format, null, out _);

    /// <summary>
    /// Same, stopping after <paramref name="maxPages"/> pages. One page more is laid out to learn whether the document goes on
    /// (<paramref name="more"/>), then dropped. Without a limit only the built-in ones apply and <paramref name="more"/> is false.
    /// </summary>
    public static PagedDocument Layout(byte[] data, DocumentFormat format, int? maxPages, out bool more)
    {
        var limit = maxPages is { } max ? (int)Math.Min(int.MaxValue, max + 1L) : (int?)null;
        PagedDocument document;
        if (format == DocumentFormat.Xps) document = Fixed.XpsReader.Read(data, limit);
        else if (FormatDetector.IsSlides(format)) document = SlideRenderer.Render(FormatDetector.OpenDeck(data, format), limit);
        else if (FormatDetector.IsSheets(format))
            document = limit is { } pages ? SheetRenderer.Render(FormatDetector.OpenSheets(data, format), Math.Min(pages, SheetRenderer.MaxPages))
                : SheetRenderer.Render(FormatDetector.OpenSheets(data, format));
        else
        {
            var reader = FormatDetector.Open(data, format);
            try { document = limit is { } pages ? Paginator.Build(reader, Math.Min(pages, Paginator.MaxPages)) : Paginator.Build(reader); }
            finally { (reader as IDisposable)?.Dispose(); }
        }
        more = maxPages is { } kept && document.Pages.Count > kept;
        if (more) document.Pages.RemoveRange(maxPages!.Value, document.Pages.Count - maxPages.Value);
        return document;
    }

    private static TimeSpan Lap(Stopwatch clock)
    {
        var elapsed = clock.Elapsed;
        clock.Restart();
        return elapsed;
    }

    /// <summary>
    /// Width and height scaled down (aspect kept) until they hold at most <paramref name="maxPixels"/>, each at least 1.
    /// Sizes here come from the file (page size, image header), so they are never trusted as they are.
    /// </summary>
    private static (int Width, int Height) Fit(double width, double height, long maxPixels)
    {
        if (!(width > 0 && height > 0)) throw new InvalidDocumentException("The page or image has no size.");
        if (width * height > maxPixels)
        {
            // rounded down, so that the result really holds at most maxPixels
            var scale = Math.Sqrt(maxPixels / (width * height));
            // (less a hair, so a square root that lands just under a whole number does not lose a pixel)
            width = Math.Floor(width * scale + 1e-6);
            height = Math.Floor(height * scale + 1e-6);
        }
        return ((int)Math.Clamp(Math.Round(width), 1, int.MaxValue), (int)Math.Clamp(Math.Round(height), 1, int.MaxValue));
    }

    private static void CheckPixels(int width, int height, long maxPixels)
    {
        if ((long)width * height > maxPixels)
            throw new ResourceLimitExceededException($"The image is {width} x {height} px, more than {maxPixels:N0} pixels (ResourceLimits.MaxPixels).");
    }

    /// <summary>
    /// Decodes an image into an upright unmanaged <see cref="PixelBuffer"/>: tries <see cref="FastTiffDecoder"/> first
    /// (bypassing libvips completely for standard 8-bit strip TIFFs), then managed decoders (PSD, TGA, EPS, RAW, J2K, CDR, DICOM),
    /// then libvips (with JPEG shrink-on-load and unlimited single-strip TIFF), then Skia (BMP, ICO).
    /// </summary>
    internal static PixelBuffer DecodeToBuffer(byte[] data, string? extension, DecodeRequest request, bool parallel, bool dropOpaqueAlpha, bool readIcc = true)
    {
        try { return DecodeToBufferCore(data, extension, request, parallel, dropOpaqueAlpha, readIcc); }
        // as for documents: a damaged picture surfaces from a reader as whatever the broken field tripped over, and callers
        // get one type for "bad file". The bytes are in memory, so an IOException is the parser's too (zlib refusing a stream).
        catch (Exception caught) when (ThumbnailGenerator.Unwrap(caught) is IndexOutOfRangeException or ArgumentException or FormatException
            or OverflowException or KeyNotFoundException or InvalidCastException or NullReferenceException or DivideByZeroException or IOException)
        {
            var e = ThumbnailGenerator.Unwrap(caught);
            throw new InvalidDocumentException($"The image is damaged ({e.GetType().Name}: {e.Message})", e);
        }
    }

    private static PixelBuffer DecodeToBufferCore(byte[] data, string? extension, DecodeRequest request, bool parallel, bool dropOpaqueAlpha, bool readIcc)
    {
        // Fast pure-C# paths for standard 8-bit strip TIFFs and standard 8-bit PNGs (never load libvips on TIFF/PNG -> PNG).
        if (FastTiffDecoder.TryDecode(data, request, parallel, readIcc) is { } fastTiff)
            return dropOpaqueAlpha ? fastTiff.DropOpaqueAlpha(parallel) : fastTiff;
        if (FastPngDecoder.TryDecode(data, request, readIcc) is { } fastPng)
            return dropOpaqueAlpha ? fastPng.DropOpaqueAlpha(parallel) : fastPng;

        // Direct Skia path for BMP (libvips has no BMP loader; avoid loading libvips + throwing VipsException).
        if (data.Length >= 14 && data[0] == 'B' && data[1] == 'M' && TryDecodeWithSkia(data, request.MaxPixels, parallel, dropOpaqueAlpha) is { } bmp)
            return bmp;

        // Managed decoders (PSD, TGA, EPS, RAW, JPEG 2000, CDR, DICOM)
        if (ManagedImages.Decode(data, extension, request) is { } managed)
        {
            using (managed)
                return MaterializeVips(managed, request.MaxPixels, parallel, dropOpaqueAlpha, readIcc, request.MaxIccBytes);
        }

        // Inflate gzipped SVG (.svgz) here too so ClippingPath and every other entry point share one gate.
        if (data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B)
            data = ManagedImages.Inflated(data, SvgLimits.MaxSvgBytes);

        // Pre-screen SVG markup before libvips/librsvg parses XML/CSS.
        if (SvgLimits.IsSvg(data)) SvgLimits.CheckMarkup(data);

        VipsInit.Ensure();
        var maxPixels = request.MaxPixels;
        NetVips.Image? image = null;
        try { image = NetVips.Image.NewFromBuffer(data, failOn: NetVips.Enums.FailOn.Error); }        // lazy: only the header so far
        catch (NetVips.VipsException e)
        {
            return TryDecodeWithSkia(data, maxPixels, parallel, dropOpaqueAlpha)
                ?? throw new UnsupportedFormatException($"Image cannot be decoded: {ThumbnailGenerator.LastErrorLine(e.Message)}", e);
        }

        try
        {
            CheckPixels(image.Width, image.Height, maxPixels);
            VipsInit.CheckBandsAndBytes(image, maxPixels);
            // Authoritative check via libvips' chosen loader (zero sniffer differential with librsvg).
            if (SvgLimits.IsSvgLoader(image)) SvgLimits.Check(data, image.Width, image.Height);

            // Single-strip LZW/Deflate TIFFs (e.g. 25 MP RGB = 75 MB) exceed libvips' default 50 MB strip cap even though
            // MaxInputBytes, MaxPixels and band/byte limits have already been checked above: re-open with unlimited=true.
            var bytesPerSample = VipsInit.BytesPerSample(image.Format);
            if ((long)image.Width * image.Height * image.Bands * bytesPerSample > 50L * 1024 * 1024
                && TiffWalker.IsStandard(data))
            {
                try
                {
                    var unlimited = NetVips.Image.TiffloadBuffer(data, unlimited: true, failOn: NetVips.Enums.FailOn.Error);
                    image.Dispose();
                    image = unlimited;
                }
                catch (NetVips.VipsException) { }
            }
            else if (ShrunkJpeg(data, image, request) is { } shrunk)
            {
                image = shrunk;
            }

            return MaterializeVips(image, maxPixels, parallel, dropOpaqueAlpha, readIcc, request.MaxIccBytes);
        }
        finally
        {
            image.Dispose();
        }
    }

    private static PixelBuffer? TryDecodeWithSkia(byte[] data, long maxPixels, bool parallel, bool dropOpaqueAlpha)
    {
        using var skData = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(skData);
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0) return null;
        CheckPixels(codec.Info.Width, codec.Info.Height, maxPixels);
        using var decoded = SKBitmap.Decode(codec, new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        if (decoded == null || decoded.GetPixels() == IntPtr.Zero) return null;
        var buf = PixelBuffer.Allocate(decoded.Width, decoded.Height, 4);
        unsafe { Buffer.MemoryCopy((void*)decoded.GetPixels(), buf.Pointer, buf.ByteLength, decoded.ByteCount); }
        return dropOpaqueAlpha ? buf.DropOpaqueAlpha(parallel) : buf;
    }

    private static PixelBuffer DecodeEmbeddedToBuffer(byte[] encoded, DecodeRequest request, bool parallel)
    {
        if (FastTiffDecoder.TryDecode(encoded, request, parallel) is { } fastTiff)
            return fastTiff.DropOpaqueAlpha(parallel);
        if (FastPngDecoder.TryDecode(encoded, request) is { } fastPng)
            return fastPng.DropOpaqueAlpha(parallel);
        using var vips = ManagedImages.Embedded(encoded, request);
        return MaterializeVips(vips, request.MaxPixels, parallel, dropOpaqueAlpha: true, readIcc: true, request.MaxIccBytes);
    }

    private static PixelBuffer MaterializeVips(NetVips.Image original, long maxPixels, bool parallel, bool dropOpaqueAlpha, bool readIcc, int maxIccBytes)
    {
        CheckPixels(original.Width, original.Height, maxPixels);
        using var upright = original.Autorot();
        var buf = PixelBuffer.FromNetVips(upright, Guard.Cancellation, readIcc, maxIccBytes);
        if (original.GetTypeOf("orientation") != 0 && original.Get("orientation") is int orientation and >= 2 and <= 8) buf.Orientation = orientation;
        return dropOpaqueAlpha ? buf.DropOpaqueAlpha(parallel) : buf;
    }

    /// <summary>
    /// A JPEG decoded at 1/2, 1/4 or 1/8 of its size when that still serves every requested output (never when the full size
    /// is asked for): the decoder then runs a smaller inverse DCT and every later step handles a fraction of the pixels.
    /// Shrinking in the decoder is a block average, which sharpens, so a factor of two is left for the resampling filter,
    /// as libvips' own thumbnail operation does. Null when the picture is not a JPEG or must be decoded whole.
    /// </summary>
    private static NetVips.Image? ShrunkJpeg(byte[] data, NetVips.Image header, Images.DecodeRequest request)
    {
        if (data.Length < 3 || data[0] != 0xFF || data[1] != 0xD8 || data[2] != 0xFF) return null;
        // the request is about the upright picture: orientations 5 to 8 swap the sides
        var swap = header.GetTypeOf("orientation") != 0 && header.Get("orientation") is int orientation && orientation >= 5;
        foreach (var shrink in (ReadOnlySpan<int>)[8, 4, 2])
        {
            int width = (header.Width + shrink - 1) / shrink / 2, height = (header.Height + shrink - 1) / shrink / 2;
            if (!request.BigEnough(swap ? height : width, swap ? width : height)) continue;
            NetVips.Image small;
            try { small = NetVips.Image.JpegloadBuffer(data, shrink: shrink, failOn: NetVips.Enums.FailOn.Error); }
            catch (NetVips.VipsException) { return null; }
            header.Dispose();
            return small;
        }
        return null;
    }

    /// <summary>
    /// Thumbnail set from a rendered page: the master itself, the "full" size and the smaller boxes; with
    /// <see cref="ThumbnailFit.Cover"/> each box is filled and cropped from the top of the page.
    /// </summary>
    private static ThumbnailPlaceholder? EncodeBitmapOwned(SKBitmap master, int fullWidth, int fullHeight, List<PyramidEncoder.OwnedEntry> entries,
        List<IMemoryOwner<byte>> owners, ThumbnailOptions options, Wanted want, bool cropTop)
    {
        using var rgb = PixelBuffer.FromBgraOpaque(master.GetPixels(), master.Width, master.Height, options.EncodeInParallel);
        if (!want.Images) return want.Placeholder ? PyramidEncoder.MakePlaceholder(rgb, options.EncodeInParallel) : null;
        var wanted = BuildBitmapWanted(master, fullWidth, fullHeight, options);
        var crop = cropTop ? SimdResizer.CropMode.Low : SimdResizer.CropMode.Centre;
        return PyramidEncoder.EncodeOwned(rgb, wanted, crop, entries, owners, options, want.Placeholder, isPicture: false);
    }

    private static List<(int?, PyramidEncoder.TargetKey)> BuildBitmapWanted(SKBitmap master, int fullWidth, int fullHeight, ThumbnailOptions options)
    {
        var wanted = new List<(int?, PyramidEncoder.TargetKey)>();
        if (options.IncludeFullSize)
        {
            if (Math.Abs(fullWidth - master.Width) <= 1 && Math.Abs(fullHeight - master.Height) <= 1) (fullWidth, fullHeight) = (master.Width, master.Height);
            var fw = Math.Max(1, fullWidth);
            var fh = Math.Max(1, fullHeight);
            var key = fw == master.Width && fh == master.Height ? PyramidEncoder.TargetKey.Source : PyramidEncoder.TargetKey.Fit(fw, fh);
            wanted.Add((null, key));
        }
        foreach (var box in options.Sizes)
        {
            if (options.Fit == ThumbnailFit.Cover)
            {
                var (cw, ch) = CoverBox(box, options.AspectRatio);
                wanted.Add((box, PyramidEncoder.TargetKey.Cover(cw, ch)));
                continue;
            }
            var ratio = (double)box / Math.Max(master.Width, master.Height);
            var sw = Math.Max(1, (int)Math.Round(master.Width * ratio));
            var sh = Math.Max(1, (int)Math.Round(master.Height * ratio));
            var key = sw == master.Width && sh == master.Height ? PyramidEncoder.TargetKey.Source : PyramidEncoder.TargetKey.Fit(sw, sh);
            wanted.Add((box, key));
        }
        return wanted;
    }

    private static ThumbnailPlaceholder? EncodeImageBufferOwned(PixelBuffer original, List<PyramidEncoder.OwnedEntry> entries,
        List<IMemoryOwner<byte>> owners, ThumbnailOptions options, Wanted want)
    {
        CheckPixels(original.Width, original.Height, options.Limits.MaxPixels);
        if (!want.Images) return want.Placeholder ? PyramidEncoder.MakePlaceholder(original, options.EncodeInParallel) : null;
        var wanted = BuildImageWanted(original, options);
        return PyramidEncoder.EncodeOwned(original, wanted, SimdResizer.CropMode.Centre, entries, owners, options, want.Placeholder, isPicture: true);
    }

    private static List<(int?, PyramidEncoder.TargetKey)> BuildImageWanted(PixelBuffer original, ThumbnailOptions options)
    {
        var side = original.LongSide;
        var wanted = new List<(int?, PyramidEncoder.TargetKey)>();
        if (options.IncludeFullSize) wanted.Add((null, PyramidEncoder.TargetKey.Source));
        foreach (var box in options.Sizes)
        {
            if (options.Fit != ThumbnailFit.Cover)
            {
                if (side <= box)
                {
                    wanted.Add((box, PyramidEncoder.TargetKey.Source));
                }
                else
                {
                    var scale = (double)box / side;
                    var w = Math.Max(1, (int)Math.Round(original.Width * scale, MidpointRounding.AwayFromZero));
                    var h = Math.Max(1, (int)Math.Round(original.Height * scale, MidpointRounding.AwayFromZero));
                    var key = w == original.Width && h == original.Height ? PyramidEncoder.TargetKey.Source : PyramidEncoder.TargetKey.Fit(w, h);
                    wanted.Add((box, key));
                }
                continue;
            }
            var (boxWidth, boxHeight) = CoverBox(box, options.AspectRatio);
            var coverScale = Math.Max((double)boxWidth / original.Width, (double)boxHeight / original.Height);
            if (coverScale > 1) (boxWidth, boxHeight) = (Math.Max(1, (int)(boxWidth / coverScale)), Math.Max(1, (int)(boxHeight / coverScale)));
            var same = boxWidth == original.Width && boxHeight == original.Height;
            wanted.Add((box, same ? PyramidEncoder.TargetKey.Source : PyramidEncoder.TargetKey.Cover(boxWidth, boxHeight)));
        }
        return wanted;
    }

    private static ThumbnailPlaceholder? EncodeBitmap(SKBitmap master, int fullWidth, int fullHeight, List<Thumbnail> images, ThumbnailOptions options,
        Wanted want, bool cropTop)
    {
        using var rgb = PixelBuffer.FromBgraOpaque(master.GetPixels(), master.Width, master.Height, options.EncodeInParallel);
        if (!want.Images) return want.Placeholder ? PyramidEncoder.MakePlaceholder(rgb, options.EncodeInParallel) : null;
        var wanted = BuildBitmapWanted(master, fullWidth, fullHeight, options);
        var crop = cropTop ? SimdResizer.CropMode.Low : SimdResizer.CropMode.Centre;
        return PyramidEncoder.Encode(rgb, wanted, crop, images, options, want.Placeholder, isPicture: false);
    }

    private static ThumbnailPlaceholder? EncodeImageBuffer(PixelBuffer original, List<Thumbnail> images, ThumbnailOptions options, Wanted want)
    {
        CheckPixels(original.Width, original.Height, options.Limits.MaxPixels);
        if (!want.Images) return want.Placeholder ? PyramidEncoder.MakePlaceholder(original, options.EncodeInParallel) : null;
        var wanted = BuildImageWanted(original, options);
        return PyramidEncoder.Encode(original, wanted, SimdResizer.CropMode.Centre, images, options, want.Placeholder, isPicture: true);
    }

    /// <summary>A read-only view of a seekable stream from a given offset on, so a video can start mid-stream.</summary>
    internal sealed class SubStream(Stream inner, long start) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length - start;
        public override long Position { get => inner.Position - start; set => inner.Position = start + value; }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
#if !NETFRAMEWORK
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
#endif
        public override long Seek(long offset, SeekOrigin origin) => origin switch
        {
            SeekOrigin.Begin => inner.Seek(start + offset, SeekOrigin.Begin) - start,
            SeekOrigin.Current => inner.Seek(offset, SeekOrigin.Current) - start,
            _ => inner.Seek(offset, SeekOrigin.End) - start,
        };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
