using System.Runtime.InteropServices;

namespace FastThumb;

/// <summary>The native libraries are shipped for Windows and Linux only.</summary>
internal static class SupportedPlatform
{
    // Android is not "Linux" here: .NET reports it as a platform of its own
    private static readonly bool s_supported =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    /// <summary>Says so up front, instead of a missing native library halfway through a file.</summary>
    /// <exception cref="PlatformNotSupportedException">The system is neither Windows nor Linux.</exception>
    public static void Require()
    {
        if (!s_supported) throw new PlatformNotSupportedException("FastThumb runs on Windows and Linux only.");
    }
}
