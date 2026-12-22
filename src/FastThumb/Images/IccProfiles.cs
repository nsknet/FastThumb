using System.Buffers.Binary;

namespace FastThumb.Images;

/// <summary>
/// The one rule for an ICC colour profile found in an image file, whichever decoder found it. The profile is copied as it
/// is into every PNG produced from the picture, so what is kept must be a profile, must be small and must describe the
/// pixels that are handed on: a block that does not start with a profile header, one that declares more bytes than
/// there are, one larger than <see cref="ResourceLimits.MaxIccProfileBytes"/>, and one for another kind of pixel (the
/// print profile of a CMYK picture, whose pixels are RGB by the time they leave the decoder) are dropped. The picture is
/// still produced, in the colours of its pixels as they are.
/// </summary>
internal static class IccProfiles
{
    /// <summary>The default of <see cref="ResourceLimits.MaxIccProfileBytes"/>.</summary>
    public const int DefaultMaxBytes = 4 << 20;

    private const int HeaderBytes = 128;

    /// <summary>
    /// The length of the profile that <paramref name="block"/> starts with, or 0 when there is none to keep. The length
    /// is the one the header declares: bytes a file puts after it (padding, or anything else) are not part of the profile.
    /// <paramref name="bands"/> is the layout of the decoded pixels: 1 or 2 take a grey profile, 3 or 4 an RGB one.
    /// </summary>
    public static int UsableLength(ReadOnlySpan<byte> block, int maxBytes, int bands)
    {
        if (block.Length < HeaderBytes) return 0;
        if (block[36] != 'a' || block[37] != 'c' || block[38] != 's' || block[39] != 'p') return 0;
        var space = bands <= 2 ? "GRAY" : "RGB ";
        for (var i = 0; i < 4; i++)
            if (block[16 + i] != space[i]) return 0;
        var declared = BinaryPrimitives.ReadUInt32BigEndian(block);
        if (declared < HeaderBytes || declared > (uint)block.Length || declared > (uint)Math.Max(0, maxBytes)) return 0;
        return (int)declared;
    }

    /// <summary>The profile in <paramref name="block"/> in an array of its own length, or null when there is none to keep.</summary>
    public static byte[]? Keep(ReadOnlySpan<byte> block, int maxBytes, int bands)
    {
        var length = UsableLength(block, maxBytes, bands);
        return length == 0 ? null : block.Slice(0, length).ToArray();
    }

    /// <summary><paramref name="block"/> itself when all of it is a profile to keep, else as <see cref="Keep(ReadOnlySpan{byte}, int, int)"/>.</summary>
    public static byte[]? Keep(byte[]? block, int maxBytes, int bands)
    {
        if (block == null) return null;
        var length = UsableLength(block, maxBytes, bands);
        return length == block.Length ? block : length == 0 ? null : block.AsSpan(0, length).ToArray();
    }
}
