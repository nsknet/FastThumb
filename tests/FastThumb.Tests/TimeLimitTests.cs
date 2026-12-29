using System.Text;
using FastThumb.Tests.Fixtures;
using Xunit;

namespace FastThumb.Tests;

/// <summary>
/// The time limit of a call, and the SVG check that stands in for it where the renderer cannot be stopped.
/// </summary>
[Collection(Timed.Name)]   // the timer behind a time limit runs on the thread pool, which the other tests can keep busy for seconds
public class TimeLimitTests
{
    private static readonly ThumbnailOptions Options = ThumbnailOptions.Default with { Sizes = [200] };
    private static readonly ThumbnailGenerator Generator = new(Options);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private static byte[] Svg(int side, string body, string attributes = "") =>
        Encoding.UTF8.GetBytes($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{side}\" height=\"{side}\" {attributes}>{body}</svg>");

    [Fact]
    public void The_default_time_limit_is_a_minute_and_can_be_turned_off()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), ResourceLimits.Default.Timeout);
        _ = new ThumbnailGenerator(Options with { Limits = new ResourceLimits { Timeout = null } });
        Assert.Throws<ArgumentException>(() => new ThumbnailGenerator(Options with { Limits = new ResourceLimits { Timeout = TimeSpan.Zero } }));
        Assert.Throws<ArgumentException>(() => new ThumbnailGenerator(Options with { Limits = new ResourceLimits { Timeout = TimeSpan.FromSeconds(-1) } }));
    }

    [Fact]
    public void A_call_that_runs_out_of_time_says_so()
    {
        // a long plain document and a limit no layout can meet: the limit is checked between its steps
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("a line of text that fills part of a page\n", 400_000)));
        var hurried = new ThumbnailGenerator(Options with { Limits = new ResourceLimits { Timeout = TimeSpan.FromMilliseconds(1) } });
        var e = Assert.Throws<TimeoutException>(() => hurried.Generate(text, "long.txt"));
        Assert.Contains("ResourceLimits.Timeout", e.Message);
        // the caller's own cancellation is still a cancellation, not a timeout
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Generator.Generate(text, "long.txt", cancelled.Token));
    }

    [Fact]
    public void An_image_conversion_that_runs_out_of_time_says_so()
    {
        var before = Guard.Cancellation;
        var hurried = new ImageConvertOptions { Limits = new ResourceLimits { Timeout = TimeSpan.FromMilliseconds(1) } };
        var e = Assert.Throws<TimeoutException>(() => ImageConverter.Convert(ImageFiles.Png(4000, 3000), options: hurried));
        Assert.Contains("ResourceLimits.Timeout", e.Message);
        Assert.True(Guard.Cancellation == before);
    }

    [Theory]
    // thousands of translucent groups, each a layer the size of the picture
    [InlineData(16000, 5000, "<g opacity=\"0.9\"><rect width=\"16000\" height=\"16000\" fill=\"red\"/></g>", "")]
    // the same as a style property, and as a mask
    [InlineData(16000, 5000, "<g style=\"opacity:0.9\"><rect width=\"16000\" height=\"16000\"/></g>", "")]
    [InlineData(16000, 5000, "<rect width=\"16000\" height=\"16000\" mask=\"url(#m)\"/>", "")]
    public void An_svg_with_too_many_layers_is_refused(int side, int count, string element, string attributes) =>
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Generator.Generate(Svg(side, string.Concat(Enumerable.Repeat(element, count)), attributes), "layers.svg"));

    [Fact]
    public void An_svg_whose_layers_nest_is_refused_before_they_are_all_alive_at_once()
    {
        var nested = string.Concat(Enumerable.Repeat("<g opacity=\"0.9\">", 60)) + "<rect width=\"8\" height=\"8\"/>" + string.Concat(Enumerable.Repeat("</g>", 60));
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Generator.Generate(Svg(8000, nested, "viewBox=\"0 0 8 8\""), "nested.svg"));
    }

    [Theory]
    [InlineData("<filter id=\"f\" x=\"-10\" y=\"-10\" width=\"30\" height=\"30\"><feGaussianBlur stdDeviation=\"3\"/></filter>")]   // a region of 900 pictures
    [InlineData("<filter id=\"f\"><feGaussianBlur stdDeviation=\"3000\"/></filter>")]
    [InlineData("<filter id=\"f\"><feMorphology operator=\"dilate\" radius=\"2000\"/></filter>")]
    public void An_svg_with_an_enormous_filter_is_refused(string filter) =>
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Generator.Generate(Svg(8000, filter + "<rect width=\"8000\" height=\"8000\" filter=\"url(#f)\"/>"), "filter.svg"));

    [Fact]
    public void An_entity_that_stands_for_layers_counts_as_often_as_it_is_used()
    {
        var layer = "<g opacity='0.9'><rect width='16000' height='16000'/></g>";
        var svg = $"<?xml version=\"1.0\"?><!DOCTYPE svg [<!ENTITY a \"{string.Concat(Enumerable.Repeat(layer, 10))}\">]>"
            + $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"16000\" height=\"16000\">{string.Concat(Enumerable.Repeat("&a;", 500))}</svg>";
        TestUtil.Throws<ResourceLimitExceededException>(Limit, () => Generator.Generate(Encoding.UTF8.GetBytes(svg), "entity.svg"));
    }

    [Fact]
    public void An_ordinary_svg_is_still_drawn()
    {
        // translucent groups, a soft shadow, nested clips, fill-opacity on every shape: what a design tool writes
        var body = "<defs><filter id=\"s\"><feDropShadow dx=\"4\" dy=\"4\" stdDeviation=\"6\"/></filter><clipPath id=\"c\"><rect width=\"1200\" height=\"1200\"/></clipPath></defs>"
            + "<g clip-path=\"url(#c)\"><g clip-path=\"url(#c)\"><g opacity=\"0.8\"><rect x=\"100\" y=\"100\" width=\"1000\" height=\"1000\" fill=\"teal\" filter=\"url(#s)\"/></g></g></g>"
            + string.Concat(Enumerable.Range(0, 300).Select(i => $"<circle cx=\"{i * 4}\" cy=\"{i * 3}\" r=\"20\" fill=\"orange\" fill-opacity=\"0.5\" stroke-opacity=\"0.5\"/>"));
        var result = Generator.Generate(Svg(1200, body), "fine.svg");
        Assert.Equal(DocumentFormat.Image, result.Format);
        Assert.NotEmpty(result.Images);
    }
}
