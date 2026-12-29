using System.Buffers.Binary;
using FastThumb.Images;
using FastThumb.Tests.Fixtures;
using NetVips;

namespace FastThumb.Tests;

/// <summary><see cref="ImageConverter"/>, step by step: clipping path, background, trim, resize, pad, encode.</summary>
public class ImageConverterTests
{
    private static readonly ImageColor Red = new(200, 0, 0);
    private static readonly ImageColor Green = new(0, 200, 0);

    // ---- helpers ---------------------------------------------------------------------------------

    /// <summary>An RGB picture of one colour with a box of another.</summary>
    private static byte[] Pixels(int width, int height, ImageColor back, ImageColor box, int x, int y, int boxWidth, int boxHeight)
    {
        var pixels = new byte[width * height * 3];
        for (int i = 0, at = 0; i < width * height; i++, at += 3)
        {
            int px = i % width, py = i / width;
            var color = px >= x && px < x + boxWidth && py >= y && py < y + boxHeight ? box : back;
            (pixels[at], pixels[at + 1], pixels[at + 2]) = (color.R, color.G, color.B);
        }
        return pixels;
    }

    private static byte[] Png(byte[] pixels, int width, int height, int bands)
    {
        VipsInit.Ensure();
        using var image = Image.NewFromMemory(pixels, width, height, bands, Enums.BandFormat.Uchar);
        using var typed = image.Copy(interpretation: bands >= 3 ? Enums.Interpretation.Srgb : Enums.Interpretation.Bw);
        return typed.PngsaveBuffer();
    }

    private sealed record Decoded(int Width, int Height, int Bands, byte[] Data)
    {
        public ImageColor this[int x, int y]
        {
            get
            {
                var p = Data.AsSpan((y * Width + x) * Bands, Bands);
                var alpha = Bands is 2 or 4 ? p[Bands - 1] : (byte)255;
                return Bands >= 3 ? new ImageColor(p[0], p[1], p[2], alpha) : new ImageColor(p[0], p[0], p[0], alpha);
            }
        }
    }

    private static Decoded Decode(ConvertedImage image)
    {
        using var pixels = Thumbnailer.DecodeToBuffer(image.Data, image.Format == ImageFormat.Tga ? ".tga" : null,
            DecodeRequest.Full(1 << 28), parallel: false, dropOpaqueAlpha: false);
        Assert.Equal((image.Width, image.Height), (pixels.Width, pixels.Height));
        return new Decoded(pixels.Width, pixels.Height, pixels.Bands, pixels.AsSpan().ToArray());
    }

    private static Decoded Convert(byte[] file, ImageConvertOptions options) => Decode(ImageConverter.Convert(file, null, options));

    private static void AssertNear(ImageColor expected, ImageColor actual, int tolerance = 12)
    {
        var near = Math.Abs(expected.R - actual.R) <= tolerance && Math.Abs(expected.G - actual.G) <= tolerance
            && Math.Abs(expected.B - actual.B) <= tolerance && Math.Abs(expected.A - actual.A) <= tolerance;
        Assert.True(near, $"expected about {expected}, got {actual}");
    }

    // ---- clipping path ---------------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void The_clipping_path_is_turned_with_the_picture(int orientation)
    {
        var converted = ImageConverter.Convert(ImageFiles.ClippedJpeg(120, 80, orientation), "a.jpg", new ImageConvertOptions { ApplyClippingPath = true });
        Assert.True(converted.Clipped);
        var picture = Decode(converted);
        Assert.Equal(orientation >= 5 ? (80, 120) : (120, 80), (picture.Width, picture.Height));
        int red = 0, cut = 0;
        for (var y = 0; y < picture.Height; y++)
            for (var x = 0; x < picture.Width; x++)
            {
                if (picture[x, y] == ImageColor.Transparent) cut++;
                else { AssertNear(Red, picture[x, y], 40); red++; }
            }
        Assert.Equal((2400, 7200), (red, cut));
    }

    [Fact]
    public void A_picture_without_a_clipping_path_is_left_as_it_is()
    {
        var file = ImageFiles.Png(64, 40);
        var converted = ImageConverter.Convert(file, options: new ImageConvertOptions { ApplyClippingPath = true });
        Assert.False(converted.Clipped);
        Assert.Equal(ImageFiles.Rgb(64, 40), Decode(converted).Data);
    }

    [Fact]
    public void The_clipping_path_is_only_applied_when_asked_for()
    {
        var converted = ImageConverter.Convert(ImageFiles.ClippedJpeg(120, 80));
        Assert.False(converted.Clipped);
        AssertNear(Green, Decode(converted)[100, 60]);
    }

    [Fact]
    public void Nothing_from_outside_the_path_bleeds_into_the_edge_when_the_picture_is_resized()
    {
        var picture = Convert(ImageFiles.ClippedJpeg(1200, 800), new ImageConvertOptions { ApplyClippingPath = true, MaxWidth = 170 });
        Assert.Equal((170, 113, 4), (picture.Width, picture.Height, picture.Bands));
        for (var y = 0; y < picture.Height; y++)
            for (var x = 0; x < picture.Width; x++)
                if (picture[x, y].A > 16) Assert.True(picture[x, y].G < 40, $"{x},{y}: {picture[x, y]}");
        AssertNear(Red, picture[20, 20]);
        Assert.Equal(0, picture[150, 100].A);
    }

    // ---- background ------------------------------------------------------------------------------

    [Theory]
    [InlineData(ImageFormat.Png)]
    [InlineData(ImageFormat.Tiff)]
    [InlineData(ImageFormat.Jpeg)]
    [InlineData(ImageFormat.Bmp)]
    [InlineData(ImageFormat.Tga)]
    [InlineData(ImageFormat.WebP)]
    [InlineData(ImageFormat.Gif)]
    public void The_background_goes_under_the_transparent_parts(ImageFormat format)
    {
        var background = new ImageColor(0, 0, 200);
        var options = new ImageConvertOptions { ApplyClippingPath = true, Background = background, Format = format, Quality = 95 };
        var picture = Convert(ImageFiles.ClippedJpeg(120, 80), options);
        AssertNear(Red, picture[20, 20], 20);
        AssertNear(background, picture[100, 60], 20);
    }

    [Theory]
    [InlineData(ImageFormat.Png, true)]
    [InlineData(ImageFormat.Tiff, true)]
    [InlineData(ImageFormat.Tga, true)]
    [InlineData(ImageFormat.WebP, true)]
    [InlineData(ImageFormat.Gif, true)]
    [InlineData(ImageFormat.Jpeg, false)]
    [InlineData(ImageFormat.Bmp, false)]
    public void Without_a_background_transparency_is_kept_where_the_format_has_it_and_white_elsewhere(ImageFormat format, bool transparent)
    {
        var picture = Convert(ImageFiles.ClippedJpeg(120, 80), new ImageConvertOptions { ApplyClippingPath = true, Format = format, Quality = 95 });
        AssertNear(Red, picture[20, 20], 20);
        if (transparent) Assert.Equal(0, picture[100, 60].A);
        else AssertNear(ImageColor.White, picture[100, 60], 4);
    }

    [Fact]
    public void Half_transparent_pixels_are_blended()
    {
        var file = Png([200, 100, 0, 128, 200, 100, 0, 0, 200, 100, 0, 255], 3, 1, 4);
        var onBlue = Convert(file, new ImageConvertOptions { Background = new ImageColor(0, 0, 255) });
        Assert.Equal(3, onBlue.Bands);
        Assert.Equal(new byte[] { 100, 50, 127, 0, 0, 255, 200, 100, 0 }, onBlue.Data);

        // half on half covers three quarters, and the front counts twice as much as what shows through it
        var onHalfBlue = Convert(file, new ImageConvertOptions { Background = new ImageColor(0, 0, 255, 128) });
        AssertNear(new ImageColor(133, 67, 85, 192), onHalfBlue[0, 0], 1);
        Assert.Equal(new ImageColor(0, 0, 255, 128), onHalfBlue[1, 0]);
        Assert.Equal(new ImageColor(200, 100, 0), onHalfBlue[2, 0]);
    }

    [Fact]
    public void A_grey_picture_stays_grey_until_a_colour_is_put_under_it()
    {
        var file = Png([10, 255, 90, 0], 2, 1, 2);
        Assert.Equal(new byte[] { 10, 255 }, Convert(file, new ImageConvertOptions { Background = ImageColor.White }).Data);
        Assert.Equal(new byte[] { 10, 10, 10, 200, 0, 0 }, Convert(file, new ImageConvertOptions { Background = Red }).Data);
    }

    // ---- trim ------------------------------------------------------------------------------------

    [Theory]
    [InlineData(300, 200, 40, 30, 100, 80)]
    [InlineData(300, 200, 0, 0, 100, 80)]           // the content touches two sides; the border colour has to be given
    [InlineData(300, 200, 299, 0, 1, 200)]          // a line one pixel wide
    [InlineData(3000, 2000, 1234, 567, 891, 1011)]  // found on the small copy first, exact all the same
    [InlineData(1700, 2900, 3, 2890, 1690, 7)]
    public void Trim_finds_the_exact_box(int width, int height, int x, int y, int boxWidth, int boxHeight)
    {
        var file = Png(Pixels(width, height, ImageColor.White, Red, x, y, boxWidth, boxHeight), width, height, 3);
        var picture = Convert(file, new ImageConvertOptions { Trim = new TrimOptions { Color = ImageColor.White } });
        Assert.Equal((boxWidth, boxHeight), (picture.Width, picture.Height));
        Assert.Equal(Pixels(boxWidth, boxHeight, Red, Red, 0, 0, 0, 0), picture.Data);
    }

    [Fact]
    public void Trim_box_covers_content_whose_widest_rows_are_not_the_outer_ones()
    {
        // a cross: its first and last rows are narrow, and the last ones widen nothing
        var pixels = Pixels(100, 100, ImageColor.White, Red, 45, 10, 10, 80);
        for (var y = 40; y < 50; y++)
            for (var x = 20; x < 90; x++) (pixels[(y * 100 + x) * 3], pixels[(y * 100 + x) * 3 + 1], pixels[(y * 100 + x) * 3 + 2]) = (200, 0, 0);
        var picture = Convert(Png(pixels, 100, 100, 3), new ImageConvertOptions { Trim = new TrimOptions() });
        Assert.Equal((70, 80), (picture.Width, picture.Height));
    }

    [Fact]
    public void Trim_takes_the_top_left_pixel_as_the_border_and_leaves_a_margin_of_it()
    {
        var file = Png(Pixels(300, 200, Green, Red, 40, 30, 100, 80), 300, 200, 3);
        // wider than the border that was there on the left and at the top
        var picture = Convert(file, new ImageConvertOptions { Trim = new TrimOptions { Margin = 50 } });
        Assert.Equal((200, 180), (picture.Width, picture.Height));
        Assert.Equal(Pixels(200, 180, Green, Red, 50, 50, 100, 80), picture.Data);
    }

    [Fact]
    public void Trim_ignores_noise_within_the_tolerance_and_single_specks()
    {
        var pixels = Pixels(300, 200, ImageColor.White, Red, 40, 30, 100, 80);
        for (var i = 0; i < 300 * 20 * 3; i++) pixels[i] -= (byte)(i % 20);
        (pixels[(190 * 300 + 290) * 3], pixels[(190 * 300 + 290) * 3 + 1]) = (0, 0);
        var file = Png(pixels, 300, 200, 3);
        var border = new TrimOptions { Color = ImageColor.White };
        Assert.Equal((100, 80), Size(border));
        Assert.Equal(300, Size(border with { Tolerance = 0 }).Width);
        (int Width, int Height) Size(TrimOptions trim)
        {
            var picture = Convert(file, new ImageConvertOptions { Trim = trim });
            return (picture.Width, picture.Height);
        }
    }

    [Fact]
    public void Trim_ignores_dust_of_a_few_pixels_on_a_large_picture()
    {
        var pixels = Pixels(4000, 3000, ImageColor.White, Red, 1000, 900, 1500, 1200);
        for (var y = 100; y < 102; y++) pixels.AsSpan((y * 4000 + 200) * 3, 6).Fill(120);
        var picture = Convert(Png(pixels, 4000, 3000, 3), new ImageConvertOptions { Trim = new TrimOptions { Color = ImageColor.White, Tolerance = 0.2 } });
        Assert.Equal((1500, 1200), (picture.Width, picture.Height));
    }

    [Fact]
    public void Trim_cuts_to_what_the_clipping_path_leaves()
    {
        var clip = new ImageConvertOptions { ApplyClippingPath = true, Trim = new TrimOptions { Margin = 5 } };
        var picture = Convert(ImageFiles.ClippedJpeg(120, 80), clip with { Trim = new TrimOptions { Margin = 5, Color = ImageColor.Transparent } });
        Assert.Equal((70, 50), (picture.Width, picture.Height));
        Assert.Equal(0, picture[2, 25].A);
        AssertNear(Red, picture[35, 25]);

        picture = Convert(ImageFiles.ClippedJpeg(120, 80), clip with { Background = Green });
        Assert.Equal((70, 50, Green), (picture.Width, picture.Height, picture[2, 25]));
    }

    [Theory]
    [InlineData(50, 40)]
    [InlineData(1500, 1200)]
    public void A_picture_that_is_all_border_is_kept_whole(int width, int height)
    {
        var file = Png(Pixels(width, height, Green, Green, 0, 0, 0, 0), width, height, 3);
        var picture = Convert(file, new ImageConvertOptions { Trim = new TrimOptions() });
        Assert.Equal((width, height), (picture.Width, picture.Height));
    }

    // ---- resize ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null, false, 320, 200)]
    [InlineData(160, null, false, 160, 100)]
    [InlineData(null, 50, false, 80, 50)]
    [InlineData(160, 50, false, 80, 50)]
    [InlineData(100, 1000, false, 100, 63)]
    [InlineData(640, 640, false, 320, 200)]
    [InlineData(640, 640, true, 640, 400)]
    [InlineData(null, 1000, true, 1600, 1000)]
    [InlineData(null, null, true, 320, 200)]
    [InlineData(1, 1, false, 1, 1)]
    public void The_picture_is_fitted_into_the_box(int? maxWidth, int? maxHeight, bool enlarge, int width, int height)
    {
        var options = new ImageConvertOptions { MaxWidth = maxWidth, MaxHeight = maxHeight, AllowEnlarge = enlarge };
        foreach (var file in new[] { ImageFiles.Png(), ImageFiles.Jpeg() })
        {
            var converted = ImageConverter.Convert(file, options: options);
            Assert.Equal((width, height), (converted.Width, converted.Height));
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void An_enlarged_picture_matches_an_independent_lanczos_filter(int bands)
    {
        const int width = 60, height = 40;
        var source = new byte[width * height * bands];
        for (var i = 0; i < source.Length; i++)
        {
            int x = i / bands % width, y = i / bands / width, band = i % bands;
            source[i] = band == 3 ? (byte)255 : (byte)(128 + 100 * Math.Sin((x * (band + 1) + y * 2) / 9.0));
        }
        if (bands == 4) source[3] = 254;        // keeps the alpha band
        var picture = Convert(Png(source, width, height, bands), new ImageConvertOptions { MaxWidth = 420, MaxHeight = 420, AllowEnlarge = true });
        Assert.Equal((420, 280, bands), (picture.Width, picture.Height, picture.Bands));

        static double Sinc(double x) => x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
        static double Lanczos(double x) => Math.Abs(x) >= 3 ? 0 : Sinc(x) * Sinc(x / 3);
        var random = new Random(5);
        for (var n = 0; n < 500; n++)
        {
            int x = random.Next(420), y = random.Next(280), band = random.Next(3);
            double sx = (x + 0.5) / 7 - 0.5, sy = (y + 0.5) / 7 - 0.5, sum = 0, weights = 0;
            for (var j = Math.Max(0, (int)Math.Floor(sy) - 3); j <= Math.Min(height - 1, sy + 3); j++)
                for (var i = Math.Max(0, (int)Math.Floor(sx) - 3); i <= Math.Min(width - 1, sx + 3); i++)
                {
                    var weight = Lanczos(i - sx) * Lanczos(j - sy);
                    sum += weight * source[(j * width + i) * bands + band];
                    weights += weight;
                }
            var actual = picture.Data[(y * 420 + x) * bands + band];
            Assert.True(Math.Abs(sum / weights - actual) <= 3, $"{x},{y} band {band}: {sum / weights:0.0} and {actual}");
        }
    }

    [Fact]
    public void One_pixel_can_be_enlarged()
    {
        var picture = Convert(Png([200, 0, 0], 1, 1, 3), new ImageConvertOptions { MaxWidth = 500, MaxHeight = 300, AllowEnlarge = true });
        Assert.Equal((300, 300), (picture.Width, picture.Height));
        Assert.Equal(Pixels(300, 300, Red, Red, 0, 0, 0, 0), picture.Data);
    }

    [Fact]
    public void A_trimmed_picture_is_resized_with_its_margin()
    {
        var file = Png(Pixels(1000, 800, ImageColor.White, Red, 300, 200, 360, 160), 1000, 800, 3);
        var picture = Convert(file, new ImageConvertOptions { Trim = new TrimOptions { Margin = 20 }, MaxWidth = 100, MaxHeight = 100 });
        Assert.Equal((100, 50), (picture.Width, picture.Height));
        Assert.Equal(ImageColor.White, picture[3, 25]);
        AssertNear(Red, picture[6, 25], 1);
        AssertNear(Red, picture[93, 25], 1);
        Assert.Equal(ImageColor.White, picture[96, 25]);
    }

    // ---- pad -------------------------------------------------------------------------------------

    [Theory]
    [InlineData(100, 60, 20)]
    [InlineData(60, 100, 20)]
    [InlineData(100, 61, 19)]
    public void The_picture_is_centred_on_a_square(int width, int height, int before)
    {
        var file = Png(Pixels(width, height, Red, Red, 0, 0, 0, 0), width, height, 3);
        var picture = Convert(file, new ImageConvertOptions { PadToSquare = true, PadColor = Green });
        Assert.Equal((100, 100, 3), (picture.Width, picture.Height, picture.Bands));
        Assert.Equal(Pixels(100, 100, Green, Red, width < height ? before : 0, width < height ? 0 : before, width, height), picture.Data);
    }

    [Fact]
    public void Padding_follows_the_background_and_is_transparent_without_one()
    {
        var file = Png(Pixels(100, 60, Red, Red, 0, 0, 0, 0), 100, 60, 3);
        var padded = new ImageConvertOptions { PadToSquare = true };
        Assert.Equal(ImageColor.Transparent, Convert(file, padded)[50, 5]);
        Assert.Equal(Green, Convert(file, padded with { Background = Green })[50, 5]);
        Assert.Equal(Green, Convert(file, padded with { Background = Red, PadColor = Green })[50, 5]);
        AssertNear(ImageColor.White, Convert(file, padded with { Format = ImageFormat.Jpeg })[50, 5], 2);
        Assert.Equal(ImageColor.White, Convert(file, padded with { Format = ImageFormat.Bmp })[50, 5]);
        Assert.Equal(new ImageColor(200, 0, 0), Convert(file, padded)[50, 50]);
    }

    [Fact]
    public void A_grey_picture_can_be_padded_with_a_colour_or_with_nothing()
    {
        var file = Png(Enumerable.Repeat((byte)90, 40).ToArray(), 10, 4, 1);
        var padded = new ImageConvertOptions { PadToSquare = true };
        Assert.Equal((1, ImageColor.White), Of(Convert(file, padded with { PadColor = ImageColor.White })));
        Assert.Equal((2, ImageColor.Transparent), Of(Convert(file, padded)));
        var coloured = Convert(file, padded with { PadColor = Red });
        Assert.Equal((3, Red), Of(coloured));
        Assert.Equal(new ImageColor(90, 90, 90), coloured[5, 5]);
        static (int, ImageColor) Of(Decoded d) => (d.Bands, d[0, 0]);
    }

    // ---- formats ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(ImageFormat.Png)]
    [InlineData(ImageFormat.Tiff)]
    [InlineData(ImageFormat.Bmp)]
    [InlineData(ImageFormat.Tga)]
    public void Lossless_formats_give_back_every_pixel(ImageFormat format)
    {
        // 33 px: the rows of a BMP are padded
        var random = new Random(3);
        for (var bands = 1; bands <= 4; bands++)
        {
            var source = new byte[33 * 21 * bands];
            random.NextBytes(source);
            var converted = ImageConverter.Convert(Png(source, 33, 21, bands), options: new ImageConvertOptions { Format = format });
            Assert.Equal(format, converted.Format);
            var picture = Decode(converted);
            for (var i = 0; i < 33 * 21; i++)
            {
                var p = source.AsSpan(i * bands, bands);
                var expected = bands >= 3 ? new ImageColor(p[0], p[1], p[2]) : new ImageColor(p[0], p[0], p[0]);
                if (bands is 2 or 4)
                {
                    var alpha = p[bands - 1];
                    byte OnWhite(byte v) => (byte)((v * alpha + 255 * (255 - alpha) + 127) / 255);
                    expected = format == ImageFormat.Bmp
                        ? new ImageColor(OnWhite(expected.R), OnWhite(expected.G), OnWhite(expected.B))
                        : expected with { A = alpha };
                }
                Assert.Equal(expected, picture[i % 33, i / 33]);
            }
        }
    }

    [Theory]
    [InlineData(ImageFormat.Jpeg)]
    [InlineData(ImageFormat.WebP)]
    [InlineData(ImageFormat.Gif)]
    public void Lossy_formats_give_back_the_picture(ImageFormat format)
    {
        var converted = ImageConverter.Convert(ImageFiles.Png(), options: new ImageConvertOptions { Format = format, Quality = 95 });
        Assert.Equal(format, converted.Format);
        var picture = Decode(converted);
        var source = ImageFiles.Rgb();
        double error = 0;
        for (var i = 0; i < 320 * 200; i++) error += Math.Abs(source[i * 3] - picture.Data[i * picture.Bands]);
        Assert.True(error / (320 * 200) < 6, $"mean error {error / (320 * 200)}");
    }

    [Theory]
    [InlineData(ImageFormat.Jpeg)]
    [InlineData(ImageFormat.WebP)]
    [InlineData(ImageFormat.Gif)]
    public void Lossy_formats_take_grey_pictures_with_and_without_transparency(ImageFormat format)
    {
        var options = new ImageConvertOptions { Format = format, Quality = 95 };
        AssertNear(new ImageColor(90, 90, 90), Convert(Png(Enumerable.Repeat((byte)90, 32 * 32).ToArray(), 32, 32, 1), options)[16, 16], 4);

        var half = new byte[32 * 32 * 2];
        for (var i = 0; i < 32 * 32; i++) (half[i * 2], half[i * 2 + 1]) = (90, i % 32 < 16 ? (byte)255 : (byte)0);
        var picture = Convert(Png(half, 32, 32, 2), options);
        AssertNear(new ImageColor(90, 90, 90), picture[4, 16], 4);
        if (format == ImageFormat.Jpeg) AssertNear(ImageColor.White, picture[28, 16], 4);
        else Assert.Equal(0, picture[28, 16].A);
    }

    [Fact]
    public void Header_fields_nothing_is_written_to_are_zero()
    {
        var bmp = ImageConverter.Convert(ImageFiles.Png(33, 21), options: new ImageConvertOptions { Format = ImageFormat.Bmp }).Data;
        Assert.Equal(54 + 100 * 21, bmp.Length);
        Assert.All(bmp.AsSpan(6, 4).ToArray().Concat(bmp.AsSpan(30, 4).ToArray()).Concat(bmp.AsSpan(46, 8).ToArray()), b => Assert.Equal(0, b));
        for (var row = 0; row < 21; row++) Assert.Equal(0, bmp[54 + row * 100 + 99]);
        var tga = ImageConverter.Convert(ImageFiles.Png(33, 21), options: new ImageConvertOptions { Format = ImageFormat.Tga }).Data;
        Assert.Equal(new byte[] { 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 33, 0, 21, 0, 24, 0x20 }, tga.AsSpan(0, 18).ToArray());
    }

    [Theory]
    [InlineData(ImageFormat.Png)]
    [InlineData(ImageFormat.Jpeg)]
    [InlineData(ImageFormat.Tiff)]
    public void The_resolution_is_written(ImageFormat format)
    {
        foreach (var dpi in new[] { 72.0, 300 })
        {
            var file = ImageConverter.Convert(ImageFiles.Png(), options: new ImageConvertOptions { Format = format, Dpi = dpi }).Data;
            using var image = Image.NewFromBuffer(file);
            Assert.Equal(dpi, image.Xres * 25.4, 1);
            Assert.Equal(dpi, image.Yres * 25.4, 1);
            if (format == ImageFormat.Tiff) Assert.Equal("in", image.Get("resolution-unit"));
        }
    }

    [Fact]
    public void A_jpeg_has_one_jfif_header()
    {
        var jpeg = ImageConverter.Convert(ImageFiles.Png(), options: new ImageConvertOptions { Format = ImageFormat.Jpeg, Dpi = 300 }).Data;
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 0x4A, 0x46, 0x49, 0x46, 0, 1, 2, 1, 1, 44, 1, 44, 0, 0, 0xFF }, jpeg.AsSpan(0, 21).ToArray());
        Assert.NotEqual(0xE0, jpeg[21]);
    }

    [Fact]
    public void The_resolution_of_a_bmp_is_in_pixels_a_metre()
    {
        var bmp = ImageConverter.Convert(ImageFiles.Png(), options: new ImageConvertOptions { Format = ImageFormat.Bmp, Dpi = 300 }).Data;
        Assert.Equal(11811, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(38)));
        Assert.Equal(11811, BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(42)));
    }

    [Theory]
    [InlineData(ImageFormat.Png)]
    [InlineData(ImageFormat.Jpeg)]
    [InlineData(ImageFormat.Tiff)]
    [InlineData(ImageFormat.WebP)]
    public void The_colour_profile_is_the_only_metadata_kept(ImageFormat format)
    {
        VipsInit.Ensure();
        using var plain = Image.NewFromBuffer(ImageFiles.Png());
        using var tagged = plain.Mutate(m =>
        {
            m.Set(GValue.GIntType, "orientation", 6);
            m.Set(GValue.GStrType, "exif-ifd0-Artist", "somebody (somebody, ASCII, 9 components, 9 bytes)");
        });
        using var profiled = tagged.IccTransform("p3", inputProfile: "srgb");
        var source = profiled.TiffsaveBuffer();
        var options = new ImageConvertOptions { Format = format };
        using (var image = Image.NewFromBuffer(ImageConverter.Convert(source, options: options).Data))
        {
            Assert.Equal((200, 320), (image.Width, image.Height));
            Assert.NotEqual(0, (int)image.GetTypeOf("icc-profile-data"));
            Assert.DoesNotContain(image.GetFields(), field => field.Contains("Artist"));
            Assert.True(image.GetTypeOf("orientation") == 0 || image.Get("orientation") is 1);
        }
        var without = options with { Limits = new ResourceLimits { MaxIccProfileBytes = 0 } };
        using var bare = Image.NewFromBuffer(ImageConverter.Convert(source, options: without).Data);
        Assert.Equal(0, (int)bare.GetTypeOf("icc-profile-data"));
    }

    [Fact]
    public void A_picture_is_the_same_with_one_thread_and_with_several()
    {
        var options = new ImageConvertOptions
        {
            ApplyClippingPath = true,
            Trim = new TrimOptions { Margin = 30 },
            MaxWidth = 700,
            MaxHeight = 700,
            PadToSquare = true,
            Format = ImageFormat.Tga,
        };
        var file = ImageFiles.ClippedJpeg(1600, 1200);
        var serial = ImageConverter.Convert(file, options: options with { EncodeInParallel = false });
        Assert.Equal(serial.Data, ImageConverter.Convert(file, options: options).Data);
    }

    // ---- what is refused -------------------------------------------------------------------------

    [Fact]
    public void Options_out_of_range_are_refused()
    {
        var valid = ImageConvertOptions.Default;
        var file = ImageFiles.Png(8, 8);
        foreach (var options in new[]
        {
            valid with { MaxWidth = 0 }, valid with { MaxWidth = 65501 }, valid with { MaxHeight = 0 }, valid with { MaxHeight = 65501 },
            valid with { Trim = new TrimOptions { Tolerance = -0.1 } }, valid with { Trim = new TrimOptions { Tolerance = 1.1 } },
            valid with { Trim = new TrimOptions { Tolerance = double.NaN } }, valid with { Trim = new TrimOptions { Margin = -1 } },
            valid with { Trim = new TrimOptions { Margin = 65501 } }, valid with { Format = (ImageFormat)99 }, valid with { Quality = 0 },
            valid with { Quality = 101 }, valid with { PngCompressionLevel = -1 }, valid with { PngCompressionLevel = 10 }, valid with { Dpi = 0 },
            valid with { Dpi = double.NaN }, valid with { Dpi = 9601 }, valid with { Limits = null! },
            valid with { Limits = new ResourceLimits { MaxPixels = 0 } },
        })
            Assert.Throws<ArgumentException>(() => ImageConverter.Convert(file, options: options));
    }

    [Fact]
    public void An_input_that_is_not_an_image_is_refused()
    {
        foreach (var file in new[] { "%PDF-1.7\n"u8.ToArray(), "plain text"u8.ToArray(), [], [0x50, 0x4B, 3, 4, 1, 2, 3] })
            Assert.Throws<UnsupportedFormatException>(() => ImageConverter.Convert(file, "a.png"));
    }

    [Fact]
    public void A_damaged_image_is_refused()
    {
        var png = ImageFiles.Png();
        Assert.Throws<InvalidDocumentException>(() => ImageConverter.Convert(png.AsMemory(0, png.Length / 2)));
        var jpeg = ImageFiles.Jpeg();
        Assert.Throws<InvalidDocumentException>(() => ImageConverter.Convert(jpeg.AsMemory(0, jpeg.Length / 2)));
    }

    [Fact]
    public void The_limits_hold_for_the_input_and_for_the_result()
    {
        var file = ImageFiles.Png(100, 50);
        var tight = new ImageConvertOptions { Limits = new ResourceLimits { MaxPixels = 5000 } };
        Assert.Equal(100, ImageConverter.Convert(file, options: tight).Width);
        Refused(file, tight with { Limits = new ResourceLimits { MaxPixels = 4999 } });
        Refused(file, tight with { PadToSquare = true });
        Refused(file, tight with { AllowEnlarge = true, MaxWidth = 101 });
        Refused(file, tight with { Trim = new TrimOptions { Margin = 1 } });
        Refused(file, new ImageConvertOptions { Limits = new ResourceLimits { MaxInputBytes = 10 } });
        Refused(file, new ImageConvertOptions { Trim = new TrimOptions { Margin = 65500 } });
        Refused(ImageFiles.PngHeaderOnly(60000, 60000), new ImageConvertOptions { MaxWidth = 10 });

        static void Refused(byte[] file, ImageConvertOptions options) =>
            Assert.Throws<ResourceLimitExceededException>(() => ImageConverter.Convert(file, options: options));
    }

    [Theory]
    [InlineData(ImageFormat.WebP, 16383)]
    [InlineData(ImageFormat.Jpeg, 65500)]
    [InlineData(ImageFormat.Tga, 65535)]
    [InlineData(ImageFormat.Gif, 65535)]
    public void A_result_too_long_for_the_format_is_refused(ImageFormat format, int side)
    {
        // never another format than the one asked for
        var options = new ImageConvertOptions { Format = format };
        Assert.Equal(side, ImageConverter.Convert(Line(side), options: options).Width);
        Assert.Throws<ResourceLimitExceededException>(() => ImageConverter.Convert(Line(side + 1), options: options));
        Assert.Equal(1000, ImageConverter.Convert(Line(side + 1), options: options with { MaxWidth = 1000 }).Width);
        static byte[] Line(int width) => Png(new byte[width * 2], width, 2, 1);
    }

    [Fact]
    public void A_call_can_be_cancelled_and_leaves_no_token_behind()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var before = Guard.Cancellation;
        Assert.ThrowsAny<OperationCanceledException>(() => ImageConverter.Convert(ImageFiles.Png(), cancellationToken: cancelled.Token));
        Assert.Throws<TimeoutException>(() => ImageConverter.Convert(Png(new byte[4000 * 3000 * 3], 4000, 3000, 3),
            options: new ImageConvertOptions { Limits = new ResourceLimits { Timeout = TimeSpan.FromMilliseconds(1) } }));
        Assert.True(Guard.Cancellation == before);
    }

    [Fact]
    public void Damaged_files_only_fail_with_the_documented_exceptions()
    {
        var random = new Random(11);
        var pixels = Pixels(90, 70, ImageColor.White, Red, 20, 20, 30, 30);
        byte[][] files =
        [
            ImageFiles.ClippedJpeg(90, 70, 6),
            CraftedImages.Tiff(90, 70, 3, 1, 1, 70, [pixels], photoshop: ImageFiles.TopLeftPath()),
            Png(pixels, 90, 70, 3),
            ImageConverter.Convert(Png(pixels, 90, 70, 3), options: new ImageConvertOptions { Format = ImageFormat.Bmp }).Data,
        ];
        var formats = (ImageFormat[])Enum.GetValues(typeof(ImageFormat));
        for (var n = 0; n < 1200; n++)
        {
            var file = (byte[])files[n % files.Length].Clone();
            for (var flips = random.Next(1, 6); flips > 0; flips--)
            {
                // half of them in the headers
                var range = random.Next(2) == 0 ? Math.Min(file.Length, 600) : file.Length;
                file[random.Next(range)] = (byte)random.Next(256);
            }
            var options = new ImageConvertOptions
            {
                ApplyClippingPath = true,
                Trim = random.Next(2) == 0 ? null : new TrimOptions { Margin = random.Next(9) },
                PadToSquare = random.Next(2) == 0,
                MaxWidth = random.Next(1, 200),
                AllowEnlarge = random.Next(2) == 0,
                Format = formats[n % formats.Length],
                Limits = new ResourceLimits { MaxPixels = 4_000_000 },
            };
            try { ImageConverter.Convert(file, options: options); }
            catch (Exception e) when (e is ThumbnailException or TimeoutException) { }
        }
    }
}
