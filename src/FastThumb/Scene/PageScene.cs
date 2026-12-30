using SkiaSharp;

namespace FastThumb.Scene;

/// <summary>
/// Retained display list for one page. Text keeps glyph ids + absolute positions, so neither sink shapes or
/// measures again. The same scene is replayed onto a raster canvas (thumbnail) and written to PDF (preview).
/// </summary>
internal sealed class PageScene(float width, float height)
{
    internal abstract record Op;
    /// <summary>Source = the characters behind the glyphs (same length), kept only for the PDF ToUnicode map.</summary>
    internal sealed record TextOp(SKFont Font, ushort[] Glyphs, SKPoint[] Positions, SKColor Color, string? Source, float[]? NaturalWidths = null) : Op;
    internal sealed record LineOp(float X1, float Y1, float X2, float Y2, float Width, SKColor Color) : Op;
    internal sealed record ImageOp(SKImage Image, SKRect Target) : Op;
    /// <summary>Kind: 0 rectangle, 1 rounded rectangle, 2 ellipse (same numbering as ShapeKind).</summary>
    internal sealed record ShapeOp(int Kind, SKRect Bounds, SKColor? Fill, SKColor? Stroke, float StrokeWidth) : Op;

    /// <summary>Free-form outline, already in page coordinates (fixed-layout formats).</summary>
    internal sealed record PathOp(SKPath Path, SKColor? Fill, SKColor? Stroke, float StrokeWidth) : Op;

    private readonly List<Op> _ops = [];

    internal IReadOnlyList<Op> Ops => _ops;
    public float Width { get; } = width;
    public float Height { get; } = height;
    public int Count => _ops.Count;

    private void AddOp(Op op, int weight = 1)
    {
        if (_ops.Count >= Guard.MaxPageOps)
            throw new ResourceLimitExceededException("The page requires too many drawing operations.");
        Guard.ConsumeOps(weight);
        _ops.Add(op);
    }

    public void Text(SKFont font, ushort[] glyphs, SKPoint[] positions, SKColor color, string? source = null, float[]? naturalWidths = null) =>
        AddOp(new TextOp(font, glyphs, positions, color, source, naturalWidths), 1 + glyphs.Length / 32);
    public void Line(float x1, float y1, float x2, float y2, float width, SKColor color) => AddOp(new LineOp(x1, y1, x2, y2, width, color));
    public void Image(SKImage image, SKRect target) => AddOp(new ImageOp(image, target));
    public void Shape(Enum kind, SKRect bounds, SKColor? fill, SKColor? stroke, float strokeWidth) => AddOp(new ShapeOp(Convert.ToInt32(kind), bounds, fill, stroke, strokeWidth));

    public void Path(SKPath path, SKColor? fill, SKColor? stroke, float strokeWidth) => AddOp(new PathOp(path, fill, stroke, strokeWidth));

    /// <summary>Puts a filled rectangle underneath everything drawn from op <paramref name="index"/> on (a cell background).</summary>
    public void InsertFill(int index, SKRect bounds, SKColor fill)
    {
        if (_ops.Count >= Guard.MaxPageOps)
            throw new ResourceLimitExceededException("The page requires too many drawing operations.");
        Guard.ConsumeOps();
        _ops.Insert(Math.Clamp(index, 0, _ops.Count), new ShapeOp(0, bounds, fill, null, 0));
    }

    /// <summary>Inserts a batch of ops at <paramref name="index"/> in a single O(N) shift (avoids O(N^2) per-cell inserts).</summary>
    public void InsertOps(int index, IReadOnlyList<Op> ops)
    {
        if (ops.Count == 0) return;
        if (_ops.Count + ops.Count > Guard.MaxPageOps)
            throw new ResourceLimitExceededException("The page requires too many drawing operations.");
        Guard.ConsumeOps(ops.Count);
        _ops.InsertRange(Math.Clamp(index, 0, _ops.Count), ops);
    }

    /// <summary>Appends a batch of cached ops (reused headers, footers, or slide master/layout ops).</summary>
    public void AppendOps(IReadOnlyList<Op> ops)
    {
        if (ops.Count == 0) return;
        if (_ops.Count + ops.Count > Guard.MaxPageOps)
            throw new ResourceLimitExceededException("The page requires too many drawing operations.");
        Guard.ConsumeOps(ops.Count);
        _ops.AddRange(ops);
    }

    public void InsertImage(int index, SKImage image, SKRect target)
    {
        if (_ops.Count >= Guard.MaxPageOps)
            throw new ResourceLimitExceededException("The page requires too many drawing operations.");
        Guard.ConsumeOps();
        _ops.Insert(Math.Clamp(index, 0, _ops.Count), new ImageOp(image, target));
    }

    /// <summary>Takes back <paramref name="count"/> ops from <paramref name="index"/> on (underlays of a pass that is being redone).</summary>
    public void RemoveRange(int index, int count)
    {
        index = Math.Clamp(index, 0, _ops.Count);
        _ops.RemoveRange(index, Math.Clamp(count, 0, _ops.Count - index));
    }

    /// <summary>Drops everything drawn after <paramref name="count"/> ops (a table row being moved to the next page).</summary>
    public void Truncate(int count) { if (count < _ops.Count) _ops.RemoveRange(Math.Max(0, count), _ops.Count - Math.Max(0, count)); }

    public void Draw(SKCanvas canvas)
    {
        using var paint = new SKPaint { IsAntialias = true };
        using var builder = new SKTextBlobBuilder();
        var maxSide = Math.Max(1f, Math.Max(Width, Height));
        // the time every call will take, added up before it is made: once begun it cannot be stopped
        var matrix = canvas.TotalMatrix;
        var scale = Math.Abs(matrix.ScaleX);
        int pixelWidth = Math.Max(1, (int)Math.Ceiling(Width * scale)), pixelHeight = Math.Max(1, (int)Math.Ceiling(Height * scale));
        var spent = 0.0;
        void Spend(double cost)
        {
            Guard.Check();
            spent += cost;
            if (cost > PathCost.MaxCall || spent > PathCost.MaxPicture)
                throw new ResourceLimitExceededException("The page is too complex to draw.");
        }
        Dictionary<SKImage, SKImage>? rasterCache = null;
        long rasterPixels = 0;
        HashSet<SKImage>? seenImages = null;
        try
        {
            for (var idx = 0; idx < _ops.Count; idx++)
            {
                var op = _ops[idx];
                switch (op)
                {
                    case TextOp text:
                        Spend(TextCost(text, scale, pixelWidth, pixelHeight));
                        builder.AddPositionedRun(text.Glyphs, text.Font, text.Positions);
                        using (var blob = builder.Build())
                        {
                            paint.Style = SKPaintStyle.Fill;
                            paint.Color = text.Color;
                            if (blob != null) canvas.DrawText(blob, 0, 0, paint);
                        }
                        break;
                    case LineOp line:
                        paint.Style = SKPaintStyle.Stroke;
                        paint.StrokeWidth = Math.Clamp(double.IsFinite(line.Width) ? line.Width : 0.5f, 0f, maxSide);
                        paint.Color = line.Color;
                        Spend(PathCost.Area(new SKRect(line.X1 - paint.StrokeWidth, line.Y1 - paint.StrokeWidth, line.X2 + paint.StrokeWidth, line.Y2 + paint.StrokeWidth), matrix, pixelWidth, pixelHeight));
                        canvas.DrawLine(line.X1, line.Y1, line.X2, line.Y2, paint);
                        break;
                    case ShapeOp shape:
                        for (var pass = 0; pass < 2; pass++)
                        {
                            var color = pass == 0 ? shape.Fill : shape.Stroke;
                            if (color == null) continue;
                            paint.Style = pass == 0 ? SKPaintStyle.Fill : SKPaintStyle.Stroke;
                            paint.StrokeWidth = Math.Clamp(double.IsFinite(shape.StrokeWidth) ? shape.StrokeWidth : 0f, 0f, maxSide);
                            paint.Color = color.Value;
                            Spend(PathCost.Area(shape.Bounds, matrix, pixelWidth, pixelHeight));
                            if (shape.Kind == 2) canvas.DrawOval(shape.Bounds, paint);
                            else if (shape.Kind == 1) { var radius = Math.Min(shape.Bounds.Width, shape.Bounds.Height) * 0.1667f; canvas.DrawRoundRect(shape.Bounds, radius, radius, paint); }
                            else canvas.DrawRect(shape.Bounds, paint);
                        }
                        break;
                    case PathOp path:
                        if (path.Fill == null && path.Stroke == null) break;
                        Spend(path.Path.PointCount * 50.0);           // measuring it takes time of its own
                        var outline = PathCost.Measure(path.Path, matrix, pixelWidth, pixelHeight);
                        for (var pass = 0; pass < 2; pass++)
                        {
                            var color = pass == 0 ? path.Fill : path.Stroke;
                            if (color == null) continue;
                            paint.Style = pass == 0 ? SKPaintStyle.Fill : SKPaintStyle.Stroke;
                            paint.StrokeWidth = Math.Clamp(double.IsFinite(path.StrokeWidth) ? path.StrokeWidth : 0f, 0f, maxSide);
                            paint.Color = color.Value;
                            Spend(pass == 0 ? PathCost.Fill(outline) : PathCost.Stroke(outline, paint.StrokeWidth * scale, pixelWidth, pixelHeight));
                            canvas.DrawPath(path.Path, paint);
                        }
                        break;
                    case ImageOp image:
                        Spend(PathCost.Area(image.Target, matrix, pixelWidth, pixelHeight) * 10);   // filtered from a scaled copy
                        var img = image.Image;
                        if ((long)img.Width * img.Height >= 1_000_000)
                        {
                            seenImages ??= new HashSet<SKImage>(ReferenceEqualityComparer.Instance);
                            if (!seenImages.Add(img))
                            {
                                rasterCache ??= new Dictionary<SKImage, SKImage>(ReferenceEqualityComparer.Instance);
                                if (!rasterCache.TryGetValue(img, out var cached))
                                {
                                    // kept only while the pixels of the page stay within those of one large picture; past that
                                    // it is decoded each time it is drawn, which the time limit bounds
                                    var pixels = (long)img.Width * img.Height;
                                    var raster = rasterPixels + pixels <= Guard.MaxEmbeddedPixels ? img.ToRasterImage() : null;
                                    if (raster != null) rasterPixels += pixels;
                                    cached = raster ?? img;
                                    rasterCache[img] = cached;
                                }
                                img = cached;
                            }
                        }
                        canvas.DrawImage(img, image.Target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                        break;
                }
            }
        }
        finally
        {
            if (rasterCache != null)
                foreach (var kv in rasterCache)
                    if (!ReferenceEquals(kv.Value, kv.Key)) kv.Value.Dispose();
        }
    }

    /// <summary>Glyphs up to a couple of hundred pixels are copied from a mask; a larger one is drawn as an outline each time.</summary>
    private static double TextCost(TextOp text, float scale, int width, int height)
    {
        const double outlineEdges = 40;                              // edges side by side in one glyph
        double size = Math.Abs(text.Font.Size) * scale, across = Math.Min(size, width), down = Math.Min(size, height);
        if (!(size >= 0)) return 0;
        return text.Glyphs.Length * (100 + across * down / 2 + (size > 256 ? down * outlineEdges * 30 : 0));
    }

    /// <summary>RasterSink: page scaled so its long side is <paramref name="longSide"/> pixels.</summary>
    public SKBitmap ToBitmap(int longSide)
    {
        if (!(Width > 0 && Height > 0)) throw new InvalidDataException("The page has no size.");
        var scale = longSide / Math.Max(Width, Height);
        // a very long, thin page still gets one pixel across
        var bitmap = new SKBitmap(new SKImageInfo(Math.Max(1, (int)Math.Round(Width * scale)), Math.Max(1, (int)Math.Round(Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        canvas.Scale(scale);
        Draw(canvas);
        return bitmap;
    }
}

/// <summary>All laid-out pages of one document plus the fonts and images their scenes reference.</summary>
internal sealed class PagedDocument : IDisposable
{
    private readonly HashSet<IDisposable> _owned = [];

    public List<PageScene> Pages { get; } = [];

    public T Own<T>(T resource) where T : IDisposable { _owned.Add(resource); return resource; }

    /// <summary>PdfSink: every page, subset fonts. Skia's PDF backend is only a fallback for non-TrueType fonts.</summary>
    public byte[] ToPdf()
    {
        try { return PdfSink.Write(Pages); }
        catch (NotSupportedException) { }

        using var stream = new MemoryStream();
        using (var document = SKDocument.CreatePdf(stream))
        {
            foreach (var page in Pages)
            {
                Guard.Check();
                page.Draw(document.BeginPage(page.Width, page.Height));
                document.EndPage();
            }
            document.Close();
        }
        return stream.ToArray();
    }

    public void Dispose()
    {
        foreach (var resource in _owned) resource.Dispose();
    }
}
