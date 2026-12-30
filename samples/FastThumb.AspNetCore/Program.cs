// FastThumb in an ASP.NET Core minimal API (local demo sample: add authentication and CSRF protection before exposing publicly).
//
//   POST /files            multipart upload (field "file"): stores a 400 px WebP thumbnail and a square 160 px tile,
//                          returns the id, format, page count, placeholder and the start of the text
//   GET  /files/{id}/thumbnail   the thumbnail      GET /files/{id}/tile   the square tile
//   POST /inspect          multipart upload: format, pages, size and document properties, nothing rendered
//   GET  /                 a test page with an upload form
//
// Run:  dotnet run --project samples/FastThumb.AspNetCore     then open the URL it prints.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FastThumb;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);

// Cap uploads and decoded pixel counts for a multi-tenant web service.
const long MaxUpload = 100L << 20;
const long MaxWebPixels = 4096L * 4096;
const int MaxCachedFiles = 100;
var webLimits = ResourceLimits.Default with
{
    MaxInputBytes = MaxUpload,
    MaxPixels = MaxWebPixels,
    Timeout = TimeSpan.FromSeconds(15),
};
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = MaxUpload);
builder.Services.Configure<FormOptions>(form => form.MultipartBodyLengthLimit = MaxUpload);

// DocumentFormat and the other enums as names in JSON, and no null fields
builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    json.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

// One generator for the whole application: it is thread-safe and holds no per-call state.
builder.Services.AddSingleton<IThumbnailGenerator>(new ThumbnailGenerator(ThumbnailOptions.Default with
{
    Sizes = [400, 160],
    IncludeFullSize = false,
    Format = ThumbnailFormat.WebP,
    Quality = 75,
    MaxPages = 20,                       // thumbnails need page 1; 20 pages of text are plenty for a preview
    EncodeInParallel = false,            // the server already runs several requests at once
    Outputs = ThumbnailOutputs.Images | ThumbnailOutputs.Text | ThumbnailOutputs.Placeholder,
    Limits = webLimits,
}));

// The 160 px size is cut as a square tile; a second generator with Fit = Cover does it from the same upload.
builder.Services.AddKeyedSingleton<IThumbnailGenerator>("tile", new ThumbnailGenerator(ThumbnailOptions.Default with
{
    Sizes = [160],
    IncludeFullSize = false,
    Format = ThumbnailFormat.WebP,
    Fit = ThumbnailFit.Cover,
    MaxPages = 1,
    EncodeInParallel = false,
    Outputs = ThumbnailOutputs.Images,
    Limits = webLimits,
}));

// Rendering is CPU-bound: run at most one document per core and reject excess traffic before buffering uploads.
builder.Services.AddSingleton(new SemaphoreSlim(Environment.ProcessorCount));

// Bounded in-memory cache with a per-process HMAC key so file ids cannot be probed across deployments.
builder.Services.AddSingleton(new BoundedFileStore(MaxCachedFiles));

// Tracing and metrics: the library reports to ThumbnailGenerator.TelemetryName ("FastThumb"). With the
// OpenTelemetry.Extensions.Hosting package:
//   builder.Services.AddOpenTelemetry()
//       .WithTracing(t => t.AddSource(ThumbnailGenerator.TelemetryName).AddAspNetCoreInstrumentation())
//       .WithMetrics(m => m.AddMeter(ThumbnailGenerator.TelemetryName));
// Without any package: dotnet-counters monitor --counters FastThumb -n FastThumb.AspNetCore

var app = builder.Build();

app.MapGet("/", () => Results.Content(Page.Html, "text/html; charset=utf-8"));

app.MapPost("/files", async (HttpRequest request, IThumbnailGenerator thumbnails, [FromKeyedServices("tile")] IThumbnailGenerator tiles,
    SemaphoreSlim gate, BoundedFileStore store, CancellationToken cancellationToken) =>
{
    if (IsCrossSiteRequest(request)) return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken))
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    string id;
    StoredFile stored;
    try
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var file = form.Files.GetFile("file");
        if (file is null) return Results.BadRequest("Missing form field 'file'.");
        var data = await ReadAsync(file, cancellationToken);
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        id = store.KeyFor(ext, data);
        if (!store.TryGet(id, out stored!))
        {
            var result = await Task.Run(() => thumbnails.Generate(data, file.FileName, cancellationToken), cancellationToken);
            var tile = await Task.Run(() => tiles.Generate(data, file.FileName, cancellationToken), cancellationToken);
            var previewText = result.Text ?? "";
            if (previewText.Length > 500) previewText = previewText[..500] + "…";
            stored = new StoredFile(result.Format, result.PageCount, result.HasMorePages, result.Find(400)?.Data, tile.Find(160)?.Data,
                result.Placeholder, previewText);
            store.Set(id, stored);
        }
    }
    finally { gate.Release(); }
    return Results.Ok(new
    {
        id,
        format = stored.Format.ToString(),
        pages = stored.Pages,
        morePages = stored.MorePages,
        thumbnail = stored.Thumbnail is null ? null : $"/files/{id}/thumbnail",
        tile = stored.Tile is null ? null : $"/files/{id}/tile",
        thumbHash = stored.Placeholder?.ThumbHashBase64,
        color = stored.Placeholder?.AverageColor,
        text = stored.Text,
    });
}).DisableAntiforgery();

app.MapGet("/files/{id}/thumbnail", (string id, HttpContext http, BoundedFileStore store) =>
    Image(http, id, store.TryGet(id, out var stored) ? stored.Thumbnail : null));

app.MapGet("/files/{id}/tile", (string id, HttpContext http, BoundedFileStore store) =>
    Image(http, id, store.TryGet(id, out var stored) ? stored.Tile : null));

app.MapPost("/inspect", async (HttpRequest request, IThumbnailGenerator thumbnails, SemaphoreSlim gate, CancellationToken cancellationToken) =>
{
    if (IsCrossSiteRequest(request)) return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken))
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    try
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var file = form.Files.GetFile("file");
        if (file is null) return Results.BadRequest("Missing form field 'file'.");
        var data = await ReadAsync(file, cancellationToken);
        return Results.Ok(await Task.Run(() => thumbnails.Inspect(data, file.FileName, cancellationToken), cancellationToken));
    }
    finally { gate.Release(); }
}).DisableAntiforgery();

// The library reports bad input with its own exception types: map them to status codes once, here.
app.Use(async (http, next) =>
{
    try { await next(http); }
    catch (Exception e) when (StatusFor(e) is { } status && !http.Response.HasStarted)
    {
        // messages can quote native decoders: neutralise control characters before logging, and give the client only the error type
        app.Logger.LogWarning("Upload rejected ({Type}): {Message}", e.GetType().Name, SanitizeLog(e.Message));
        await Results.Problem(statusCode: status, title: e.GetType().Name).ExecuteAsync(http);
    }
});

app.Run();

static bool IsCrossSiteRequest(HttpRequest request)
{
    var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
    if (fetchSite.Equals("cross-site", StringComparison.OrdinalIgnoreCase)) return true;
    var origin = request.Headers.Origin.ToString();
    if (origin.Length > 0 && Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        return !string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    return false;
}

static string SanitizeLog(string text)
{
    var sb = new StringBuilder(text.Length);
    foreach (var ch in text) sb.Append(ch is < ' ' or '\x7f' ? ' ' : ch);
    return sb.ToString();
}

static int? StatusFor(Exception e) => e switch
{
    UnsupportedFormatException => StatusCodes.Status415UnsupportedMediaType,
    ResourceLimitExceededException => StatusCodes.Status413PayloadTooLarge,
    InvalidDocumentException => StatusCodes.Status422UnprocessableEntity,
    TimeoutException => StatusCodes.Status422UnprocessableEntity,
    _ => null,
};

static async Task<byte[]> ReadAsync(IFormFile file, CancellationToken cancellationToken)
{
    using var buffer = new MemoryStream((int)Math.Min(file.Length, 65_536));
    await file.CopyToAsync(buffer, cancellationToken);
    return buffer.ToArray();
}

// Thumbnails never change for an id: the browser may cache them privately.
static IResult Image(HttpContext http, string id, byte[]? data)
{
    if (data is null) return Results.NotFound();
    http.Response.Headers.CacheControl = "private, max-age=3600";
    return Results.Bytes(data, "image/webp", entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{id}\""));
}

sealed record StoredFile(DocumentFormat Format, int Pages, bool MorePages, byte[]? Thumbnail, byte[]? Tile, ThumbnailPlaceholder? Placeholder, string Text);

sealed class BoundedFileStore(int capacity)
{
    private readonly byte[] _hmacKey = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, StoredFile> _items = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    public string KeyFor(string extension, byte[] data)
    {
        using var hmac = new HMACSHA256(_hmacKey);
        var extBytes = Encoding.UTF8.GetBytes(extension);
        hmac.TransformBlock(extBytes, 0, extBytes.Length, null, 0);
        hmac.TransformBlock([0], 0, 1, null, 0);
        hmac.TransformFinalBlock(data, 0, data.Length);
        return Convert.ToHexStringLower(hmac.Hash!)[..32];
    }

    public bool TryGet(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out StoredFile? value) => _items.TryGetValue(key, out value);

    public void Set(string key, StoredFile value)
    {
        if (_items.TryAdd(key, value))
        {
            _order.Enqueue(key);
            while (_items.Count > capacity && _order.TryDequeue(out var oldest)) _items.TryRemove(oldest, out _);
        }
        else _items[key] = value;
    }
}

static class Page
{
    // The placeholder colour shows at once; the thumbhash package would decode a blurred preview (see docs/options.md).
    public const string Html =
        """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>FastThumb sample</title>
        <style>
          body { font: 15px system-ui, sans-serif; margin: 2rem auto; max-width: 52rem; padding: 0 1rem; }
          #out { display: grid; grid-template-columns: repeat(auto-fill, minmax(160px, 1fr)); gap: 1rem; margin-top: 1.5rem; }
          figure { margin: 0; } figure div { aspect-ratio: 1; border-radius: 6px; overflow: hidden; }
          figure img { width: 100%; height: 100%; display: block; } figcaption { font-size: 12px; margin-top: .3rem; overflow-wrap: anywhere; }
        </style></head>
        <body>
          <h1>FastThumb sample</h1>
          <p>Choose documents, PDFs, images or videos. Each one is uploaded to <code>POST /files</code>.</p>
          <input type="file" id="files" multiple>
          <div id="out"></div>
          <script>
            document.getElementById("files").addEventListener("change", async e => {
              for (const file of e.target.files) {
                const figure = document.createElement("figure");
                figure.innerHTML = "<div></div><figcaption></figcaption>";
                figure.querySelector("figcaption").textContent = file.name + " …";
                document.getElementById("out").append(figure);
                const form = new FormData();
                form.append("file", file);
                const response = await fetch("/files", { method: "POST", body: form });
                const body = await response.json();
                if (!response.ok) { figure.querySelector("figcaption").textContent = file.name + ": " + body.title; continue; }
                figure.querySelector("div").style.background = body.color ?? "#eee";
                if (body.tile) {
                  const img = new Image();
                  img.src = body.tile;
                  img.alt = file.name;
                  figure.querySelector("div").append(img);
                }
                figure.querySelector("figcaption").textContent = `${file.name}: ${body.format}, ${body.pages} page(s)`;
                figure.title = body.text;
              }
            });
          </script>
        </body></html>
        """;
}
