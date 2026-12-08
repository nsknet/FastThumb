using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FastThumb.Images;

/// <summary>
/// Refuses an SVG that would keep the renderer busy for minutes or exhaust the memory, before it is handed to it. librsvg
/// draws every element that has an opacity, a mask, a clip path, a filter or a blend mode into a surface of its own, the
/// size of the whole picture, and a filter keeps one more for each of its primitives over its whole region; none of that
/// can be stopped once it runs, by a cancellation or by the time limit. Measured: about 4.5 s for every thousand
/// megapixels of such surfaces. 5,000 translucent groups on a 16,000 px picture, or a blur of 3,000 px over a region of
/// thirty pictures, ran for longer than anyone waited.
///
/// The text is scanned as it is, not parsed: what counts is how often the renderer will be asked for a surface, and a
/// scan cannot be led astray by a document type, by entities that hide an attribute, or by markup an XML reader refuses
/// and librsvg accepts. It errs on the side of counting too much (an attribute inside a comment counts).
/// </summary>
internal static partial class SvgLimits
{
    /// <summary>Megapixels of surfaces one picture may ask for: about twenty seconds of drawing.</summary>
    private const double MaxLayerPixels = 4096.0 * 1024 * 1024;

    /// <summary>
    /// Megapixels of surfaces alive at once (four bytes a pixel): a layer inside a layer is held until the inner one is
    /// done, so sixty nested translucent groups on a 64 MP picture are 15 GB at the same moment.
    /// </summary>
    private const double MaxNestedPixels = 512.0 * 1024 * 1024;

    /// <summary>Largest blur, in pixels of the picture: a soft shadow is a few dozen.</summary>
    private const double MaxBlur = 500;

    /// <summary>Largest dilation or erosion, in pixels: its cost grows with the radius.</summary>
    private const double MaxMorphology = 100;

    /// <summary>A filter region may be this many pictures large (the default region is 1.44).</summary>
    private const double MaxFilterRegion = 9;

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // an attribute or a style property that makes librsvg draw the element into a surface of its own (fill-opacity,
    // stroke-opacity, stop-opacity and flood-opacity do not: hence "not after a letter or a hyphen")
    private static readonly Regex Isolating = new(@"(?<![-\w])(?:opacity|mask|clip-path|filter|mix-blend-mode)\s*[=:]", Options, Patience);
    private static readonly Regex Primitive = new(@"<\s*fe[A-Za-z]+", Options, Patience);
    private static readonly Regex Entity = new(@"&[A-Za-z_][\w.-]*;", Options, Patience);
    private static readonly Regex Blur = new(@"stdDeviation\s*=\s*[""']\s*([^""']*)[""']", Options, Patience);
    private static readonly Regex Morphology = new(@"<\s*feMorphology\b[^>]*?\bradius\s*=\s*[""']\s*([^""']*)[""']", Options, Patience);
    private static readonly Regex Filter = new(@"<\s*filter\b([^>]*)>", Options, Patience);
    private static readonly Regex ViewBox = new(@"viewBox\s*=\s*[""']\s*([^""']*)[""']", Options, Patience);
    private static readonly Regex Container = new(@"<\s*(/?)\s*(?:g|svg|mask|symbol|a|switch|pattern|clipPath|marker)\b[^>]*?(/?)>", Options, Patience);
    private static readonly Regex Attribute = new(@"\b(x|y|width|height|filterUnits)\s*=\s*[""']\s*([^""']*)[""']", Options, Patience);

    /// <summary>True when the bytes start like an SVG document (after a byte order mark, a declaration, comments).</summary>
    public static bool IsSvg(ReadOnlySpan<byte> data)
    {
        var head = data[..Math.Min(data.Length, 4096)];
        return head.IndexOf("<svg"u8) >= 0 || head.IndexOf("<SVG"u8) >= 0 || head.IndexOf(":svg"u8) >= 0;
    }

    /// <param name="width">Width of the picture as libvips will draw it, in pixels.</param>
    /// <param name="height">Height, in pixels.</param>
    public static void Check(byte[] data, int width, int height)
    {
        Guard.Check();
        var text = Encoding.GetEncoding("ISO-8859-1").GetString(data);   // one char a byte: only ASCII markup is looked at
        var canvas = Math.Max(1.0, (double)width * height);
        try
        {
            // an entity can stand for any markup, as often as it is used: everything found is counted once more for each use
            var repeats = text.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase) ? 1.0 + Entity.Matches(text).Count : 1.0;

            // pixels of the picture for one unit of the document: sizes in a filter are in units
            var scale = 1.0;
            if (ViewBox.Match(text) is { Success: true } viewBox && Numbers(viewBox.Groups[1].Value) is { Count: 4 } box && box[2] > 0 && box[3] > 0)
                scale = Math.Max(width / box[2], height / box[3]);

            foreach (Match blur in Blur.Matches(text))
                if (Numbers(blur.Groups[1].Value).Any(deviation => !(deviation * scale <= MaxBlur)))
                    throw new ResourceLimitExceededException("The SVG has a blur larger than this library draws.");
            foreach (Match morphology in Morphology.Matches(text))
                if (Numbers(morphology.Groups[1].Value).Any(radius => !(radius * scale <= MaxMorphology)))
                    throw new ResourceLimitExceededException("The SVG has a dilation larger than this library draws.");

            // the largest region any filter declares, in pictures; every primitive holds a surface of its filter's region
            var region = 1.0;
            foreach (Match filter in Filter.Matches(text))
            {
                double w = 1.2, h = 1.2;
                var userSpace = false;
                foreach (Match attribute in Attribute.Matches(filter.Groups[1].Value))
                {
                    var value = attribute.Groups[2].Value.Trim();
                    switch (attribute.Groups[1].Value.ToLowerInvariant())
                    {
                        case "filterunits": userSpace = value.Equals("userSpaceOnUse", StringComparison.OrdinalIgnoreCase); break;
                        case "width": w = Length(value) ?? w; break;
                        case "height": h = Length(value) ?? h; break;
                    }
                }
                var size = userSpace ? w * scale * h * scale / canvas : Math.Max(1, w) * Math.Max(1, h);
                if (!(size <= MaxFilterRegion)) throw new ResourceLimitExceededException("The SVG has a filter region larger than this library draws.");
                region = Math.Max(region, size);
            }

            var layers = Isolating.Matches(text).Count + Primitive.Matches(text).Count * region;

            // how deep containers nest: no more layers than that are alive at once (and no more than there are layers)
            int depth = 0, deepest = 0;
            foreach (Match container in Container.Matches(text))
            {
                if (container.Groups[1].Length > 0) depth = Math.Max(0, depth - 1);
                else if (container.Groups[2].Length == 0) deepest = Math.Max(deepest, ++depth);
            }
            if (Math.Min(deepest, layers) * repeats * canvas > MaxNestedPixels)
                throw new ResourceLimitExceededException("The SVG nests more translucent, masked or filtered layers than this library draws.");
            if (layers * repeats * canvas > MaxLayerPixels)
                throw new ResourceLimitExceededException("The SVG has more translucent, masked or filtered layers than this library draws.");
        }
        catch (RegexMatchTimeoutException e)
        {
            throw new ResourceLimitExceededException("The SVG takes too long to check.", e);
        }
    }

    /// <summary>A length of a filter region: a fraction of the bounding box ("1.2", "120%"), or user units.</summary>
    private static double? Length(string value)
    {
        var percent = value.EndsWith('%');
        var digits = percent ? value[..^1] : value.TrimEnd('p', 'x', 't', 'm', 'c', 'i', 'n', 'e');
        if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return null;
        return Math.Abs(percent ? number / 100 : number);
    }

    private static List<double> Numbers(string value)
    {
        var numbers = new List<double>(4);
        foreach (var part in value.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            numbers.Add(double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? Math.Abs(number) : double.NaN);
        return numbers;
    }
}
