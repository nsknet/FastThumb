using System.Globalization;
using System.Text;
using System.Xml;

namespace FastThumb.Images;

/// <summary>
/// Streaming single-pass XML gate that refuses an SVG before librsvg draws it when the markup would exhaust
/// memory or keep librsvg busy past the deadline (uninterruptible intermediate surfaces, large filters, CSS/use
/// amplification, embedded data: raster bombs, entity expansion). Uses <see cref="XmlReader"/> directly: zero
/// backtracking regexes, zero DOM allocation, comments ignored, and XML character references decoded natively.
/// </summary>
internal static class SvgLimits
{
    /// <summary>Largest uncompressed SVG accepted (caps .svgz inflation and avoids gigabyte buffers).</summary>
    public const long MaxSvgBytes = 32L << 20;

    /// <summary>Megapixels of surfaces one picture may ask for: about twenty seconds of drawing.</summary>
    private const double MaxLayerPixels = 4096.0 * 1024 * 1024;

    /// <summary>Megapixels of surfaces alive at once (four bytes a pixel).</summary>
    private const double MaxNestedPixels = 512.0 * 1024 * 1024;

    /// <summary>Largest blur, in pixels of the picture.</summary>
    private const double MaxBlur = 500;

    /// <summary>Largest dilation or erosion, in pixels.</summary>
    private const double MaxMorphology = 100;

    /// <summary>A filter region may be this many pictures large (the default region is 1.44).</summary>
    private const double MaxFilterRegion = 9;

    /// <summary>Hard element cap per SVG to bound ordinary shapes, gradients, and CSS selector matching.</summary>
    private const int MaxElements = 100_000;

    /// <summary>Hard cap on &lt;use&gt; elements to prevent subtree amplification bombs.</summary>
    private const int MaxUseElements = 2_000;

    /// <summary>Hard cap on CSS rules x elements to prevent librsvg style-matching stalls.</summary>
    private const long MaxCssRuleElementProduct = 5_000_000;

    /// <summary>Maximum encoded base64 payload allowed inside data: image URIs in SVG.</summary>
    private const int MaxDataUriBytes = 8 << 20;

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        MaxCharactersInDocument = MaxSvgBytes,
    };

    /// <summary>Authoritative check using libvips' own chosen loader metadata (zero sniffer differential).</summary>
    public static bool IsSvgLoader(NetVips.Image image) =>
        image.GetTypeOf("vips-loader") != 0
        && image.Get("vips-loader") is string loader
        && loader.Contains("svg", StringComparison.OrdinalIgnoreCase);

    /// <summary>Fast case-insensitive pre-check for SVG bytes before libvips parses markup/CSS.</summary>
    public static bool IsSvg(ReadOnlySpan<byte> data)
    {
        var headLen = Math.Min(data.Length, 65_536);
        var head = data[..headLen];
        return IndexOfAsciiIgnoreCase(head, "<svg"u8) >= 0 || IndexOfAsciiIgnoreCase(head, ":svg"u8) >= 0;
    }

    /// <summary>Pre-screen markup before libvips opens the SVG (blocks CSS/XML/entity bombs during Inspect too).</summary>
    public static void CheckMarkup(byte[] data) => CheckCore(data, 0, 0, haveCanvas: false);

    /// <param name="width">Width of the picture as libvips will draw it, in pixels.</param>
    /// <param name="height">Height, in pixels.</param>
    public static void Check(byte[] data, int width, int height) => CheckCore(data, width, height, haveCanvas: true);

    private static void CheckCore(byte[] data, int width, int height, bool haveCanvas)
    {
        Guard.Check();
        if (data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B)
            throw new ResourceLimitExceededException("Doubly gzip-compressed SVG files are not supported.");
        if (data.Length > MaxSvgBytes)
            throw new ResourceLimitExceededException($"The SVG is larger than {MaxSvgBytes >> 20} MB.");

        CheckDtdEntities(data);

        var canvas = haveCanvas ? Math.Max(1.0, (double)width * height) : 1.0;
        var scale = 1.0;
        var foundRootSvg = false;
        var elements = 0;
        var useElements = 0;
        var patternCount = 0;
        var isolatingAttrs = 0.0;
        var primitiveWeight = 0.0;
        var maxRegion = 1.0;
        var cssRules = 0;
        var cssIsolatingRules = 0;
        var containerDepth = 0;
        var maxContainerDepth = 0;
        var pendingBlur = new List<double>();
        var pendingMorph = new List<double>();
        var pendingUserFilters = new List<(double W, double H)>();
        var pendingDataUriPixels = 0L;

        // Track container nesting with a small stack of booleans (whether each depth pushed a container).
        var depthFlags = new bool[Guard.MaxXmlDepth + 2];

        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var reader = XmlReader.Create(stream, ReaderSettings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement)
                {
                    var d = reader.Depth;
                    if ((uint)d < (uint)depthFlags.Length && depthFlags[d])
                    {
                        depthFlags[d] = false;
                        containerDepth = Math.Max(0, containerDepth - 1);
                    }
                    continue;
                }

                if (reader.NodeType != XmlNodeType.Element) continue;

                elements++;
                if ((elements & 255) == 0) Guard.Check();
                if (elements > MaxElements)
                    throw new ResourceLimitExceededException("The SVG contains too many elements.");
                if (reader.Depth > Guard.MaxXmlDepth)
                    throw new ResourceLimitExceededException($"The SVG is nested deeper than {Guard.MaxXmlDepth} levels.");

                var local = reader.LocalName;
                var isEmpty = reader.IsEmptyElement;
                var depth = reader.Depth;

                if (!foundRootSvg && local.Equals("svg", StringComparison.OrdinalIgnoreCase))
                {
                    foundRootSvg = true;
                    if (haveCanvas && reader.GetAttribute("viewBox") is { } vb && Numbers(vb) is { Count: 4 } box && box[2] > 0 && box[3] > 0)
                        scale = Math.Max(width / box[2], height / box[3]);
                }

                if (local.Equals("style", StringComparison.OrdinalIgnoreCase))
                {
                    var css = reader.ReadElementContentAsString();
                    InspectStyle(css, ref cssRules, ref cssIsolatingRules);
                    continue;
                }

                if (IsContainer(local) && !isEmpty)
                {
                    if ((uint)depth < (uint)depthFlags.Length) depthFlags[depth] = true;
                    if (++containerDepth > maxContainerDepth) maxContainerDepth = containerDepth;
                }

                if (local.Equals("use", StringComparison.OrdinalIgnoreCase))
                {
                    if (++useElements > MaxUseElements)
                        throw new ResourceLimitExceededException("The SVG contains too many <use> references.");
                }
                else if (local.Equals("pattern", StringComparison.OrdinalIgnoreCase))
                {
                    patternCount++;
                    isolatingAttrs += 4.0;
                    var pw = Length(reader.GetAttribute("width")) ?? 0;
                    var ph = Length(reader.GetAttribute("height")) ?? 0;
                    if (haveCanvas && pw * ph > MaxNestedPixels)
                        throw new ResourceLimitExceededException("The SVG defines a pattern larger than this library draws.");
                }
                else if (local.Equals("filter", StringComparison.OrdinalIgnoreCase))
                {
                    double w = 1.2, h = 1.2;
                    var userSpace = false;
                    if (reader.MoveToFirstAttribute())
                    {
                        do
                        {
                            var an = reader.LocalName;
                            var av = reader.Value.Trim();
                            if (an.Equals("filterUnits", StringComparison.OrdinalIgnoreCase))
                                userSpace = av.Equals("userSpaceOnUse", StringComparison.OrdinalIgnoreCase);
                            else if (an.Equals("width", StringComparison.OrdinalIgnoreCase))
                                w = Length(av) ?? w;
                            else if (an.Equals("height", StringComparison.OrdinalIgnoreCase))
                                h = Length(av) ?? h;
                        } while (reader.MoveToNextAttribute());
                        reader.MoveToElement();
                    }
                    if (userSpace)
                    {
                        pendingUserFilters.Add((w, h));
                    }
                    else
                    {
                        var size = Math.Max(1.0, w) * Math.Max(1.0, h);
                        if (!(size <= MaxFilterRegion))
                            throw new ResourceLimitExceededException("The SVG has a filter region larger than this library draws.");
                        if (size > maxRegion) maxRegion = size;
                    }
                }
                else if (local.Length >= 3 && (local[0] is 'f' or 'F') && (local[1] is 'e' or 'E'))
                {
                    var weight = FilterPrimitiveWeight(local);
                    primitiveWeight += weight;
                    if (local.Equals("feMorphology", StringComparison.OrdinalIgnoreCase) && reader.GetAttribute("radius") is { } rad)
                    {
                        foreach (var r in Numbers(rad)) pendingMorph.Add(r);
                    }
                    else if (local.Equals("feConvolveMatrix", StringComparison.OrdinalIgnoreCase) && reader.GetAttribute("order") is { } ord)
                    {
                        var nums = Numbers(ord);
                        var k = nums.Count >= 2 ? nums[0] * nums[1] : nums.Count == 1 ? nums[0] * nums[0] : 9;
                        if (!(k <= 100)) throw new ResourceLimitExceededException("The SVG has a convolution kernel larger than this library draws.");
                    }
                    else if (local.Equals("feTurbulence", StringComparison.OrdinalIgnoreCase) && reader.GetAttribute("numOctaves") is { } oct)
                    {
                        if (Numbers(oct).Any(v => !(v <= 10)))
                            throw new ResourceLimitExceededException("The SVG has a turbulence filter more complex than this library draws.");
                    }
                }
                else if (local.Equals("image", StringComparison.OrdinalIgnoreCase))
                {
                    var href = reader.GetAttribute("href") ?? reader.GetAttribute("href", "http://www.w3.org/1999/xlink");
                    if (href != null && href.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (href.Length > MaxDataUriBytes)
                            throw new ResourceLimitExceededException("The SVG embeds a data: image larger than this library decodes.");
                        pendingDataUriPixels += EstimateDataUriImagePixels(href);
                        if (pendingDataUriPixels > 64L << 20)
                            throw new ResourceLimitExceededException("The SVG embeds raster images exceeding the pixel limit.");
                    }
                }

                // Scan attributes of this element for isolating properties and stdDeviation.
                if (reader.MoveToFirstAttribute())
                {
                    var elementIsolated = false;
                    do
                    {
                        var an = reader.LocalName;
                        var av = reader.Value;
                        if (an.Equals("stdDeviation", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var d in Numbers(av)) pendingBlur.Add(d);
                        }
                        else if (IsIsolatingAttribute(an))
                        {
                            elementIsolated = true;
                        }
                        else if (an.Equals("style", StringComparison.OrdinalIgnoreCase))
                        {
                            if (StyleHasIsolatingProperty(av)) elementIsolated = true;
                            if (TryExtractStyleProperty(av, "stdDeviation", out var sd))
                                foreach (var d in Numbers(sd)) pendingBlur.Add(d);
                        }
                    } while (reader.MoveToNextAttribute());
                    reader.MoveToElement();
                    if (elementIsolated) isolatingAttrs += 1.0;
                }
            }
        }
        catch (XmlException)
        {
            if (haveCanvas)
                throw new InvalidDocumentException("The SVG markup is not well-formed XML.");
            return;
        }

        if ((long)cssRules * elements > MaxCssRuleElementProduct)
            throw new ResourceLimitExceededException("The SVG stylesheet is too complex for this library.");

        if (!haveCanvas) return;

        foreach (var d in pendingBlur)
            if (!(d * scale <= MaxBlur))
                throw new ResourceLimitExceededException("The SVG has a blur larger than this library draws.");
        foreach (var r in pendingMorph)
            if (!(r * scale <= MaxMorphology))
                throw new ResourceLimitExceededException("The SVG has a dilation larger than this library draws.");
        foreach (var (fw, fh) in pendingUserFilters)
        {
            var size = fw * scale * fh * scale / canvas;
            if (!(size <= MaxFilterRegion))
                throw new ResourceLimitExceededException("The SVG has a filter region larger than this library draws.");
            if (size > maxRegion) maxRegion = size;
        }

        // CSS rules with isolating properties can apply to every element; <use> elements can amplify layers.
        var cssLayers = cssIsolatingRules > 0 ? (double)elements * Math.Min(cssIsolatingRules, 4) : 0.0;
        var baseLayers = isolatingAttrs + cssLayers + primitiveWeight * maxRegion;
        var useFactor = useElements > 0 ? 1.0 + Math.Min(useElements, MaxUseElements) * 0.5 : 1.0;
        var effectiveLayers = baseLayers * useFactor;

        if (patternCount > 0 && patternCount * canvas > MaxLayerPixels)
            throw new ResourceLimitExceededException("The SVG has more pattern layers than this library draws.");
        if (Math.Min(maxContainerDepth, effectiveLayers) * canvas > MaxNestedPixels)
            throw new ResourceLimitExceededException("The SVG nests more translucent, masked or filtered layers than this library draws.");
        if (effectiveLayers * canvas > MaxLayerPixels)
            throw new ResourceLimitExceededException("The SVG has more translucent, masked or filtered layers than this library draws.");
        // Bound ordinary shapes/gradients at large canvas sizes.
        if (elements * Math.Min(canvas, 64.0 * 1024 * 1024) > 256_000.0 * 1024 * 1024)
            throw new ResourceLimitExceededException("The SVG has too many elements for its canvas size.");
    }

    private static void CheckDtdEntities(byte[] data)
    {
        var span = data.AsSpan();
        var entityIdx = IndexOfAsciiIgnoreCase(span, "<!entity"u8);
        if (entityIdx < 0) return;

        // Allow tiny harmless legacy namespace entities, but refuse any DTD entity that embeds markup,
        // isolating properties, or is referenced excessively (billion-laughs / layer-hiding in librsvg).
        var dtdEnd = span[entityIdx..].IndexOf("]>"u8);
        var dtdSlice = dtdEnd >= 0 ? span.Slice(entityIdx, Math.Min(dtdEnd + 2, 65_536)) : span.Slice(entityIdx, Math.Min(span.Length - entityIdx, 65_536));
        if (dtdSlice.IndexOf((byte)'<') >= 0 && IndexOfAsciiIgnoreCase(dtdSlice[8..], "<"u8) >= 0)
        {
            // Check whether any entity value contains markup (a '<' inside quotes) or isolating words.
            var text = Encoding.ASCII.GetString(dtdSlice);
            if (text.Contains("opacity", StringComparison.OrdinalIgnoreCase)
                || text.Contains("filter", StringComparison.OrdinalIgnoreCase)
                || text.Contains("mask", StringComparison.OrdinalIgnoreCase)
                || text.Contains("clip-path", StringComparison.OrdinalIgnoreCase)
                || text.Contains("mix-blend-mode", StringComparison.OrdinalIgnoreCase)
                || text.Contains("<g", StringComparison.OrdinalIgnoreCase)
                || text.Contains("<fe", StringComparison.OrdinalIgnoreCase)
                || text.Contains("<use", StringComparison.OrdinalIgnoreCase)
                || text.Contains("<rect", StringComparison.OrdinalIgnoreCase)
                || text.Contains("<path", StringComparison.OrdinalIgnoreCase)
                || text.Contains("<style", StringComparison.OrdinalIgnoreCase)
                || text.Contains("&", StringComparison.Ordinal))
            {
                throw new ResourceLimitExceededException("The SVG defines XML entities that expand markup or layers.");
            }
        }

        // Count '&' entity references; excessive use with <!ENTITY is an amplification vector.
        var refs = 0;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] == (byte)'&' && ++refs > 64)
                throw new ResourceLimitExceededException("The SVG expands too many XML entity references.");
        }
    }

    private static bool IsContainer(string local) =>
        local.Equals("g", StringComparison.OrdinalIgnoreCase)
        || local.Equals("svg", StringComparison.OrdinalIgnoreCase)
        || local.Equals("mask", StringComparison.OrdinalIgnoreCase)
        || local.Equals("symbol", StringComparison.OrdinalIgnoreCase)
        || local.Equals("a", StringComparison.OrdinalIgnoreCase)
        || local.Equals("switch", StringComparison.OrdinalIgnoreCase)
        || local.Equals("pattern", StringComparison.OrdinalIgnoreCase)
        || local.Equals("clipPath", StringComparison.OrdinalIgnoreCase)
        || local.Equals("marker", StringComparison.OrdinalIgnoreCase);

    private static bool IsIsolatingAttribute(string name) =>
        name.Equals("opacity", StringComparison.OrdinalIgnoreCase)
        || name.Equals("mask", StringComparison.OrdinalIgnoreCase)
        || name.Equals("clip-path", StringComparison.OrdinalIgnoreCase)
        || name.Equals("filter", StringComparison.OrdinalIgnoreCase)
        || name.Equals("mix-blend-mode", StringComparison.OrdinalIgnoreCase);

    private static double FilterPrimitiveWeight(string local)
    {
        if (local.Equals("feMorphology", StringComparison.OrdinalIgnoreCase)
            || local.Equals("feConvolveMatrix", StringComparison.OrdinalIgnoreCase)
            || local.Equals("feTurbulence", StringComparison.OrdinalIgnoreCase))
            return 16.0;
        if (local.Equals("feGaussianBlur", StringComparison.OrdinalIgnoreCase)
            || local.Equals("feDropShadow", StringComparison.OrdinalIgnoreCase)
            || local.Equals("feDiffuseLighting", StringComparison.OrdinalIgnoreCase)
            || local.Equals("feSpecularLighting", StringComparison.OrdinalIgnoreCase))
            return 4.0;
        return 1.0;
    }

    private static void InspectStyle(string css, ref int cssRules, ref int cssIsolatingRules)
    {
        var i = 0;
        while (i < css.Length)
        {
            if ((i & 4095) == 0) Guard.Check();
            var open = css.IndexOf('{', i);
            if (open < 0) break;
            cssRules++;
            if (cssRules > 10_000)
                throw new ResourceLimitExceededException("The SVG contains too many CSS rules.");
            var close = css.IndexOf('}', open + 1);
            var end = close < 0 ? css.Length : close;
            var body = css.AsSpan(open + 1, end - open - 1);
            if (StyleHasIsolatingProperty(body)) cssIsolatingRules++;
            i = close < 0 ? css.Length : close + 1;
        }
    }

    private static bool StyleHasIsolatingProperty(ReadOnlySpan<char> style)
    {
        var i = 0;
        while (i < style.Length)
        {
            var semi = style[i..].IndexOf(';');
            var decl = semi < 0 ? style[i..] : style.Slice(i, semi);
            var colon = decl.IndexOf(':');
            if (colon > 0)
            {
                var prop = decl[..colon].Trim();
                if (prop.Equals("opacity", StringComparison.OrdinalIgnoreCase)
                    || prop.Equals("mask", StringComparison.OrdinalIgnoreCase)
                    || prop.Equals("clip-path", StringComparison.OrdinalIgnoreCase)
                    || prop.Equals("filter", StringComparison.OrdinalIgnoreCase)
                    || prop.Equals("mix-blend-mode", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            if (semi < 0) break;
            i += semi + 1;
        }
        return false;
    }

    private static bool TryExtractStyleProperty(string style, string property, out string value)
    {
        var span = style.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            var semi = span[i..].IndexOf(';');
            var decl = semi < 0 ? span[i..] : span.Slice(i, semi);
            var colon = decl.IndexOf(':');
            if (colon > 0 && decl[..colon].Trim().Equals(property, StringComparison.OrdinalIgnoreCase))
            {
                value = decl[(colon + 1)..].Trim().ToString();
                return true;
            }
            if (semi < 0) break;
            i += semi + 1;
        }
        value = "";
        return false;
    }

    private static long EstimateDataUriImagePixels(string href)
    {
        var comma = href.IndexOf(',');
        if (comma < 0 || comma + 1 >= href.Length) return 0;
        var header = href.AsSpan(0, comma);
        if (header.IndexOf("svg", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new ResourceLimitExceededException("Nested data: SVG images are not supported.");
        var payload = href.AsSpan(comma + 1).Trim();
        // Decode just the first 64 base64 chars (~48 bytes) to inspect PNG/GIF/BMP header dimensions cheaply.
        var sampleLen = Math.Min(payload.Length, 64) & ~3;
        if (sampleLen < 16) return 0;
        try
        {
            var raw = Convert.FromBase64String(payload[..sampleLen].ToString());
            if (raw.Length >= 24 && raw[0] == 137 && raw[1] == 80 && raw[2] == 78 && raw[3] == 71)
            {
                var w = (long)((uint)(raw[16] << 24) | (uint)(raw[17] << 16) | (uint)(raw[18] << 8) | raw[19]);
                var h = (long)((uint)(raw[20] << 24) | (uint)(raw[21] << 16) | (uint)(raw[22] << 8) | raw[23]);
                return w > 0 && h > 0 ? Math.Min(w * h, long.MaxValue / 2) : 0;
            }
            if (raw.Length >= 10 && raw[0] == 'G' && raw[1] == 'I' && raw[2] == 'F')
            {
                var w = (long)(raw[6] | (raw[7] << 8));
                var h = (long)(raw[8] | (raw[9] << 8));
                return w * h;
            }
            // Fallback conservative estimate for JPEG/WebP data URI: decode header with SKCodec if payload is small enough.
            if (header.IndexOf("base64", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var full = Convert.FromBase64String(payload.ToString());
                using var skData = SkiaSharp.SKData.CreateCopy(full);
                using var codec = SkiaSharp.SKCodec.Create(skData);
                if (codec != null && codec.Info.Width > 0 && codec.Info.Height > 0)
                    return (long)codec.Info.Width * codec.Info.Height;
            }
        }
        catch (FormatException) { }
        return 0;
    }

    private static int IndexOfAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needleLower)
    {
        if (needleLower.Length == 0 || haystack.Length < needleLower.Length) return -1;
        var first = needleLower[0];
        var firstUpper = first is >= (byte)'a' and <= (byte)'z' ? (byte)(first - 32) : first;
        var limit = haystack.Length - needleLower.Length;
        for (var i = 0; i <= limit; i++)
        {
            var b = haystack[i];
            if (b != first && b != firstUpper) continue;
            var match = true;
            for (var j = 1; j < needleLower.Length; j++)
            {
                var c = haystack[i + j];
                if (c is >= (byte)'A' and <= (byte)'Z') c = (byte)(c + 32);
                if (c != needleLower[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    /// <summary>A length of a filter region: a fraction of the bounding box ("1.2", "120%"), or user units.</summary>
    private static double? Length(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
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
