# Security

FastThumb is meant to process files uploaded by users, inside your own process. This page describes what it
defends against, the limits it enforces, what it cannot defend against, and how to deploy it for untrusted input.
To report a vulnerability, see [SECURITY.md](../SECURITY.md).

## Threat model

Every byte of the input is assumed to be written by an attacker. The file name, the extension, every size, count,
offset and nesting level declared in the file, and every embedded font and picture are untrusted.

FastThumb aims to prevent three kinds of harm:

- **Resource exhaustion**: a file of a few kilobytes that declares huge sizes and exhausts memory or disk, or runs
  forever.
- **Process termination**: stack overflow or other failures that `try`/`catch` cannot handle and that would take
  down every request in the process.
- **Reaching outside the input**: a document that points at a URL, a network share or another file on the machine.

Out of the threat model: the options and the caller are trusted, and FastThumb does not sanitise its output for a
specific consumer. Thumbnails are freshly encoded images. The preview PDF is written by FastThumb's own writer and
contains only page content (text, vector shapes, fonts and images; no scripts, links, forms or attachments), but two
kinds of data derived from the input do end up in it: JPEG pictures embedded in the document are copied through
without re-encoding, and fonts embedded in the document (XPS, DOCX) are written as subsets. Whatever displays the
preview PDF therefore still decodes JPEG and font data that originated in the upload.

## What is never done

- **No code from the input is executed.** Macros, scripts, OLE objects, field codes and formulas are never run. VBA
  parts are not read. Formula cells show the value cached in the file.
- **No network and no file access.** Readers resolve relationships and references (`r:id`, `href`, `src`) only inside
  the package or compound file being read. External targets are ignored. HTML is laid out without loading any
  resource.
- **No DTD processing.** Every XML reader runs with `DtdProcessing.Ignore` and no resolver: no external entities and
  no entity expansion ("billion laughs").
- **Nothing is extracted to disk.** Archives are read into memory with `System.IO.Compression`; no entry name is ever
  used as a path. The library writes no files at all; the command-line tool writes only into its output directory,
  with output names that contain no directory separators.
- **No child processes** and no temporary files.

## Limits

A file that exceeds a limit fails with `ResourceLimitExceededException` (which derives from
`InvalidDocumentException`), except where the table says it is scaled down or truncated instead. The process keeps
running.

| Limit | Value | Applies to | Configurable |
|---|---|---|---|
| Pixels decoded or produced | 16384 x 16384 | Image files and video frames: rejected. Document pages, PDF pages and the full-size image: scaled down to fit | `ResourceLimits.MaxPixels` |
| Input read into memory | 1 GiB (at most 2 GiB) | Every input except a seekable video stream, which is read in place | `ResourceLimits.MaxInputBytes` |
| Time per call | 60 seconds | Every call. Exceeding it throws `TimeoutException` | `ResourceLimits.Timeout` (`null` for none) |
| ICC colour profile | 4 MiB | The profile of an image file, which is copied into every PNG produced from it. Larger, not a well-formed profile (no profile header, fewer bytes than the header declares), or not a profile for the pixels of the thumbnails (a CMYK print profile): left out, and the picture is still produced | `ResourceLimits.MaxIccProfileBytes` (0 keeps none) |
| Clipping path mask | 50 billion row crossings: the rows each path segment spans, times the segments one row can meet | Photoshop clipping paths drawn by `ClippingPath` and `ImageConverter`. Skia cannot be stopped inside one call, so a path that could keep it busy for minutes (65,535 knots running from the top of the picture to the bottom and back) is rejected before it is drawn; the limit is about 15 times what the heaviest outline of that many knots needs at 16384 x 16384. A lighter path that is still heavy is drawn in bands of rows, with the time limit and the cancellation checked between bands | No |
| PDF page work | 2,000,000 operators per page, nested content counted each time it runs, painting the whole page counted as 1,000; triangles and patches of a shading by their size, images by their pixels, colour functions by their length | Every PDF page PDFium loads, measured before PDFium is given the file: form XObjects, tiling patterns, soft masks, Type 3 glyphs and annotation appearances. PDFium expands these without a work limit and cannot be interrupted while it does | No |
| Nested transparent PDF forms | 16 transparency groups; the page is drawn with at most 134 million pixels divided by how deep forms nest | PDFium keeps a bitmap of the page for each level. The page is scaled down to fit | No |
| PDF tiling patterns | 50 million cells over the page; 50,000 where cells are drawn one by one, counted by the share of the page each path covers, and 500,000 around the paths themselves | Patterns PDFium would repeat in a loop that cannot be interrupted | No |
| SVG layers | 4,096 megapixels of layers in all, 512 megapixels alive at once | Groups with an opacity, a mask, a clip path, a filter or a blend mode, and filter primitives, each drawn by librsvg into a surface of its own; also blurs above 500 px and filter regions above 9 times the picture | No |
| One decompressed part | 256 MB (512 MB total per call) | ZIP entries (DOCX, XLSX, PPTX, ODF, EPUB, XPS, ...), OLE streams, deflate and LZX sections. Both the declared size and the bytes that actually come out are checked, plus a 65,536-entry limit on ZIP central directories | No |
| XML nesting, nodes and attributes | 256 levels; 2,000,000 nodes and 4,000,000 attributes per call | Nesting: every XML part. Nodes and attributes: the parts kept as a tree. Worksheets and shared strings are read node by node and not kept, so only their size and the cell limits bound them | No |
| XML names | 200,000 in one tag (an attribute has one, or two with a prefix); 500,000 different ones and 16,000,000 characters of them in one part | Every XML part and SVG file. Counted while a tag is parsed, before the reader holds all of it | No |
| Recursion in readers and layout | While enough stack remains | Every recursive function checks the remaining stack before going deeper | No |
| Embedded pictures | 64 megapixels per image; 384 MB held and 4,096 megapixels decoded in total per call | Larger: a JPEG is decoded at 1/2, 1/4 or 1/8 scale; images beyond the total budget are left out. A picture that is decoded only while it is drawn counts with its encoded size | No |
| Pages and drawing operations | 3000 pages (flow documents), 1000 slides, 500 XPS pages, 200 spreadsheet pages; 100,000 ops per page, 2,000,000 total | Content beyond the page limit is left out, and a flow document also ends at the page where 1,800,000 ops are used up; excessive drawing ops on a page or overdraw are rejected | No |
| Spreadsheet cells | 20000 rows x 500 columns per sheet, 2,000,000 cells per workbook, 256 sheets | Cells beyond per-sheet bounds are not read; past the total cell budget the rest of the workbook is left out | No |
| Page size | 1 to 14400 points per side | Sizes from the file are clamped (14400 pt is the PDF limit) | No |
| Video frame | 8192 x 4352 pixels (about 35.7 megapixels), at most 16384 per side | Checked in the stream header, during stream probing and by the decoder before it allocates. Reported as `InvalidDocumentException` | No |
| Video reading time | 60 seconds | Checked for every packet and at every point where FFmpeg polls for interruption. Exceeding it throws `TimeoutException` | `VideoOptions.Timeout` (must be positive) |
| Video packets | 4000 packets per attempt | Bounds the work for damaged files | No |
| Video memory | 512 MB of MP4 tables over all tracks, 1.5 GB of decoded pictures held at once, 64 pictures in one AV1 packet | A few bytes can declare a table of millions of samples, or a packet of pictures that are never shown. The video is reported as undecodable, or an earlier picture is used | No |
| Drawing time of a page | An estimated 5 seconds in one call, 20 seconds a page | Laid-out pages, XPS and Illustrator artwork. Estimated from the pixel rows the edges of a path cross, the edges side by side and the area painted, before the call is made, because a call cannot be interrupted. Dashes too many to draw in a second become a solid line | No |
| Path points of an XPS document | 10,000,000 | A path counts each time it is placed, also when pages share it | No |
| Memory of a JPEG 2000 tile | 2 GB | Samples and wavelet bands of the four components that can be shown (a single tile of about 120 megapixels in RGB); the others are not decoded | No |
| Process-wide caches | 1024 typefaces | Cache keys come from documents (font names), so the caches stop growing | No |

Other loops whose length comes from the file (glyph clusters in XPS, HTML tag stacks, RTF groups, nested field
codes, merged cell ranges, table column spans) are bounded as well, and regular expressions applied to input use the
non-backtracking engine.

Damaged input that trips a reader in some other way (an index out of range, a number that does not parse, malformed
XML) is reported as `InvalidDocumentException`, with the original error as `InnerException`.

## What is not compiled in

Attack surface is reduced by leaving code out:

- **FFmpeg** (inside `thumbvideo`) is built with `--disable-everything --disable-network`: no protocols, no
  encoders, no muxers, no filters, no audio decoders, no hardware acceleration and no devices. Only the demuxers,
  video decoders and parsers listed in [native/thumbvideo/build.sh](../native/thumbvideo/build.sh) exist in the
  binary. Input bytes reach it only through read and seek callbacks on the .NET stream.
- **libvips**: loaders that libvips itself marks as unsuitable for untrusted input are blocked, for the whole process,
  by the first call that uses libvips, or earlier by `ThumbnailGenerator.ApplyProcessSettings()` (call it at start-up
  if the process also uses libvips for its own work, so libvips behaves the same from the start). SVG is
  the one exception: it is read from memory with no base URI, so it cannot reach other files, and its declared size
  goes through the `MaxPixels` check like any other image. libvips' operation cache is turned off.
- **Managed image readers** for PSD, TGA, EPS, camera RAW and JPEG 2000 replace native loaders the bundled libvips
  does not have (no ImageMagick, LibRaw or OpenJPEG is shipped). They are bounds-checked .NET code: every offset and
  length is checked against the input, the declared size against `MaxPixels` before pixels are allocated, TIFF
  directories are read once each, and a JPEG 2000 file is limited in tiles, precincts, packets and code-blocks.
  Embedded JPEG and TIFF previews then go through libvips like any image.
- **PDFium**: the build used has no V8 and no XFA, and FastThumb does not initialise form filling, so JavaScript in a
  PDF never runs. No password is ever supplied.
- **thumbvideo** exports three functions only; all FFmpeg symbols are hidden. The Linux builds are compiled with
  `-fstack-protector-strong -D_FORTIFY_SOURCE=2` (the toolchain
  does not support these flags for the Windows targets).

## Residual risks

The limits stop the cheap attacks. Three things cannot be solved from inside the process:

1. **Memory-safety bugs in native code can crash the process, or worse.** FFmpeg, dav1d, PDFium, libvips and the
   image codecs it bundles, FreeType (embedded fonts in XPS and DOCX) and Skia are native code. A crash there cannot
   be caught, and a memory-corruption bug may be exploitable. Keep FastThumb up to date: releases update these
   components when security fixes are published. The FFmpeg and dav1d versions are pinned in `build.sh`.
2. **Native calls cannot always be interrupted mid-call.** `ResourceLimits.Timeout` (default 60 seconds) and the caller's
   `CancellationToken` apply to every call (documents, PDFs, images and video): managed readers, layout, PDF pre-flight,
   PDFium progressive rendering, libvips progress/kill callbacks, and FFmpeg packet/interrupt callbacks all check it, and
   callers waiting for the process-wide PDFium lock respect cancellation. Even so, a single synchronous native draw call
   inside Skia, FreeType, PDFium or a codec runs until its next checkpoint before stopping.
3. **Native allocations are not bounded by a single process-wide ceiling.** Per-call aggregate budgets cap total
   decompressed bytes, XML nodes, embedded decoded image memory, spreadsheet cells, drawing operations and work units,
   but native libraries still maintain their own internal buffers and caches, so public-facing services should enforce
   an OS-level memory cap around worker processes.

## Recommended deployment

For a service that accepts files from the public, **run thumbnail generation in a separate worker process or
container with resource limits, and kill it when it runs too long**:

- One worker process (or container) per input or per small batch. The parent sets a deadline (for example two
  minutes); when it passes, the parent kills the worker and reports the input as failed.
- Limit memory, CPU and the number of processes: cgroups or container limits on Linux, a Job Object on Windows.
- No network access, a non-root user, a read-only file system, and a size-limited tmpfs for `/tmp`:

  ```bash
  docker run --rm --network none --read-only --tmpfs /tmp:size=512m --memory 2g --pids-limit 256 \
    -v "$PWD/in:/in:ro" -v "$PWD/out:/out" fastthumb run /in --out /out
  ```

  The image built from the repository's [Dockerfile](../Dockerfile) already runs as a non-root user.
- Set `ResourceLimits.MaxInputBytes` and `ResourceLimits.MaxPixels` to what your service actually needs; the
  defaults are generous.
- Consider `ThumbnailOptions.EncodeInParallel = false` when many inputs are processed concurrently, to bound CPU
  use per input.
- Exception messages can contain text from native decoders and names from inside the file. Log them, but do not
  return them verbatim to end users.
- Treat the outputs as data derived from untrusted input: serve thumbnails and preview PDFs with the correct content
  type and, ideally, from a separate origin.

## Testing

The test suite ([tests/FastThumb.Tests](../tests/FastThumb.Tests)) generates hostile inputs in code, including ZIP
bombs, XML nested 100,000 levels deep, entity-expansion and external-entity documents, compound files whose header
claims more sectors than the file holds, RTF with a million unclosed groups, and random garbage, and requires each
of them to fail cleanly or finish quickly. Contributions of new hostile cases are welcome; see
[CONTRIBUTING.md](../CONTRIBUTING.md).
