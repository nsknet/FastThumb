using System.Diagnostics;
using FastThumb.Tests.Fixtures;

namespace FastThumb.Tests;

/// <summary>How soon a call stops once it is cancelled.</summary>
[Collection(Timed.Name)]   // a CI runner busy with the other tests can hold a thread up for many seconds
public class CancellationTimeTests
{
    private static readonly ThumbnailGenerator Generator = new(ThumbnailOptions.Default with { Sizes = [300] });

    /// <summary>
    /// Cancels a long document while it is being laid out. The document grows until the cancellation lands mid-way (a fast
    /// machine may finish a small one first), so the test does not depend on how fast the machine is.
    /// </summary>
    [Fact]
    public void Cancelling_a_large_document_mid_way_stops_it_quickly()
    {
        for (var paragraphs = 3000; ; paragraphs *= 4)
        {
            var docx = OfficeFiles.LargeDocx(paragraphs);
            using var source = new CancellationTokenSource();
            var sinceCancel = new Stopwatch();
            using var registration = source.Token.Register(sinceCancel.Start);
            source.CancelAfter(TimeSpan.FromMilliseconds(30));

            var error = TestUtil.Within(TestUtil.Seconds(30), () => Generator.Generate(docx, "large.docx", source.Token));
            var stoppedAfter = sinceCancel.Elapsed;

            if (error == null)
            {
                // finished before the 30 ms were over: try a longer document
                Assert.True(paragraphs < 200_000, "the document was never slow enough to be cancelled mid-way");
                continue;
            }
            var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.Equal(source.Token, cancelled.CancellationToken);
            Assert.True(stoppedAfter < TimeSpan.FromSeconds(3), $"stopped {stoppedAfter.TotalMilliseconds:0} ms after the cancellation");
            return;
        }
    }

    [Fact]
    public async Task Cancelling_an_async_call_mid_way_stops_it_quickly()
    {
        for (var paragraphs = 3000; ; paragraphs *= 4)
        {
            var docx = OfficeFiles.LargeDocx(paragraphs);
            using var source = new CancellationTokenSource();
            using var stream = new MemoryStream(docx, false);
            // measured from the cancellation, not from the start: a loaded CI machine may take seconds to get there
            var sinceCancel = new Stopwatch();
            using var registration = source.Token.Register(sinceCancel.Start);
            source.CancelAfter(TimeSpan.FromMilliseconds(30));
            try
            {
                await Generator.GenerateAsync(stream, "large.docx", source.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.True(sinceCancel.Elapsed < TimeSpan.FromSeconds(3), $"stopped {sinceCancel.ElapsedMilliseconds} ms after the cancellation");
                return;
            }
            Assert.True(paragraphs < 200_000, "the document was never slow enough to be cancelled mid-way");
        }
    }
}
