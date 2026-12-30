using SkiaSharp;

namespace FastThumb.Scene;

/// <summary>
/// The time Skia's anti-aliasing rasterizer takes for a path, estimated before it is drawn: one call cannot be interrupted, and
/// a small file can describe a path that takes minutes. The work grows with the pixel rows the edges cross and with the edges
/// that change places on the way down, not with the number of points alone, so a map or a technical drawing with hundreds of
/// thousands of short edges is cheap. Measured on a desktop processor, right within a factor of about two.
/// </summary>
internal static class PathCost
{
    /// <summary>Longest estimated time of one drawing call, in nanoseconds.</summary>
    public const double MaxCall = 5e9;

    /// <summary>Longest estimated time of all the drawing calls of one picture.</summary>
    public const double MaxPicture = 20e9;

    private const double EdgeRow = 30;       // one edge crossing one row of pixels
    private const double Edge = 400;         // building, sorting and walking one edge
    private const double Pixel = 0.5;        // blending one pixel
    private const int CurvePieces = 8;       // lines a curve is cut into
    private const int CurveRow = 4;          // rows of a curve take longer than those of a line
    private const int StrokePieces = 4;      // edges around one stroked line, its joint included

    /// <summary>What the edges of a path come to on the canvas.</summary>
    public readonly struct Outline(double edges, double rows, double length, double height, double area)
    {
        public double Edges { get; } = edges;

        /// <summary>Pixel rows crossed, summed over the edges.</summary>
        public double Rows { get; } = rows;

        /// <summary>Length in pixels, the parts outside the canvas included (dashes are made for them too).</summary>
        public double Length { get; } = length;

        /// <summary>Rows of the canvas between the top and the bottom of the path.</summary>
        public double Height { get; } = height;

        /// <summary>Pixels of the canvas inside the bounds of the path.</summary>
        public double Area { get; } = area;
    }

    /// <summary>Walks the path once, with the cancellation checked on the way.</summary>
    public static Outline Measure(SKPath path, SKMatrix matrix, int width, int height)
    {
        double edges = 0, rows = 0, length = 0;
        var points = new SKPoint[4];
        SKPoint start = default;
        using (var iterator = path.CreateRawIterator())
        {
            for (var n = 0; ; n++)
            {
                if ((n & 0xFFF) == 0) Guard.Check();
                var verb = iterator.Next(points);
                if (verb == SKPathVerb.Done) break;
                var last = verb switch { SKPathVerb.Line => 1, SKPathVerb.Quad or SKPathVerb.Conic => 2, SKPathVerb.Cubic => 3, _ => 0 };
                if (verb == SKPathVerb.Move) start = matrix.MapPoint(points[0]);
                if (last == 0) continue;
                edges += last == 1 ? 1 : CurvePieces;
                // the polygon of the control points crosses at least the rows the curve crosses, and is no shorter
                var from = start;
                for (var i = 1; i <= last; i++)
                {
                    var to = matrix.MapPoint(points[i]);
                    double top = Math.Clamp(Math.Min(from.Y, to.Y), 0f, height), bottom = Math.Clamp(Math.Max(from.Y, to.Y), 0f, height);
                    rows += (1 + (bottom - top)) * (last == 1 ? 1 : CurveRow);
                    double dx = to.X - from.X, dy = to.Y - from.Y;
                    length += Math.Sqrt(dx * dx + dy * dy);
                    from = to;
                }
                start = from;
            }
        }
        var box = matrix.MapRect(path.Bounds);
        double across = Math.Clamp(box.Right, 0f, width) - Math.Clamp(box.Left, 0f, width), down = Math.Clamp(box.Bottom, 0f, height) - Math.Clamp(box.Top, 0f, height);
        return new Outline(edges, rows, double.IsNaN(length) ? double.MaxValue : length, Math.Max(1, down), Math.Max(0, across) * Math.Max(0, down));
    }

    /// <summary>Filling the path.</summary>
    public static double Fill(Outline o) => Time(o.Edges, o.Rows, o.Height, o.Area);

    /// <summary>Stroking the path with a line <paramref name="lineWidth"/> pixels wide, cut into <paramref name="dashes"/> dashes when not 0.</summary>
    public static double Stroke(Outline o, double lineWidth, int width, int height, double dashes = 0)
    {
        // both sides of every edge, and an end or a joint as tall as the line is wide
        var pieces = o.Edges + dashes;
        var tall = Math.Min(height, lineWidth);
        var rows = 2 * o.Rows + pieces * (2 + 4 * tall);
        var down = Math.Min(height, o.Height + 2 * lineWidth);
        return Time(pieces * StrokePieces, rows, down, Math.Min((double)width * height, o.Area + o.Length * lineWidth));
    }

    /// <summary>A rectangle, or a picture, of <paramref name="bounds"/> on the canvas.</summary>
    public static double Area(SKRect bounds, SKMatrix matrix, int width, int height)
    {
        var box = matrix.MapRect(bounds.Standardized);
        double across = Math.Clamp(box.Right, 0f, width) - Math.Clamp(box.Left, 0f, width), down = Math.Clamp(box.Bottom, 0f, height) - Math.Clamp(box.Top, 0f, height);
        return 500 + (across > 0 && down > 0 ? across * down * Pixel : 0);
    }

    private static double Time(double edges, double rows, double height, double area)
    {
        // edges side by side in a row are kept in order: a pair that runs the whole height changes places once at most, and
        // short edges, as those of a map, hardly ever
        var beside = Math.Min(edges, rows / height);
        var crossing = Math.Min(1, 2 * rows / Math.Max(1, edges) / height);
        return 500 + edges * Edge + rows * EdgeRow + edges * beside * crossing + area * Pixel;
    }
}
