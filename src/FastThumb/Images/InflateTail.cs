namespace FastThumb.Images;

/// <summary>
/// Where zlib may write the next part of a buffer it inflates into: straight into the buffer, except for its last bytes.
/// <para>
/// The zlib-ng in the Windows builds of .NET 10 and 11 reads up to five bytes past the output it was given, on processors
/// with AVX-512: a match of distance 10, 12 or 14 is loaded as 16 bytes (zlib-ng's source masks that load, the compiled
/// code does not). The bytes are not used, but where a buffer ends with its memory page the read stops the process, and
/// the size of a picture is up to the file. The last <see cref="Margin"/> bytes therefore go through a small buffer that
/// has room behind them; nothing changes for the rest.
/// </para>
/// </summary>
internal static unsafe class InflateTail
{
    /// <summary>The bytes at the end of a buffer that zlib does not write itself; more than it reads too far.</summary>
    public const int Margin = 16;

    /// <summary>The length of the caller's small buffer: the margin, and room to read past it.</summary>
    public const int Scratch = 64;

    private const int Part = 262_144;   // a cancellation is looked for between parts

    /// <summary>
    /// The span to inflate into when <paramref name="done"/> of <paramref name="length"/> bytes are there.
    /// <paramref name="viaTail"/>: it lies in <paramref name="tail"/>, and what is written there is to be copied on.
    /// </summary>
    public static Span<byte> Target(byte* buffer, int done, int length, Span<byte> tail, out bool viaTail)
    {
        var next = Next(done, length, out viaTail);
        return viaTail ? tail.Slice(0, next) : new Span<byte>(buffer + done, next);
    }

    /// <summary>How many bytes the next part has, and whether it goes through the small buffer.</summary>
    internal static int Next(int done, int length, out bool viaTail)
    {
        var direct = length - done - Margin;
        viaTail = direct <= 0;
        return viaTail ? length - done : Math.Min(Part, direct);
    }
}
