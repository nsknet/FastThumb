using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FastThumb.Images;

/// <summary>
/// Unmanaged memory for pixels and for the scratch of the decoders and the resizer, which reach it through pointers.
/// <para>
/// With <see cref="Guarded"/> set, which only the tests do, a block ends exactly where a page that can be neither read
/// nor written begins, and is kept unreadable for a while once freed: one byte read or written past the end of a
/// block, or anywhere in a block that was freed, stops the process there and then, where it would otherwise have read
/// a neighbour's memory or damaged it without a sign. The bytes just before a block are checked when it is freed.
/// A block is filled with 0xCD instead of whatever the allocator left, so that a result which depends on memory that
/// was never written is the same wrong result every time.
/// </para>
/// </summary>
internal static unsafe class NativeBuffers
{
    private const byte Fresh = 0xCD;
    private const byte Before = 0xA5;
    private const int Quarantine = 64;

    private readonly record struct Block(nint Base, nuint Total, nuint Bytes);

    private static volatile bool s_guarded;
    private static ConcurrentDictionary<nint, Block>? s_blocks;
    private static ConcurrentQueue<Block>? s_freed;

    /// <summary>Whether blocks are allocated against a guard page. Blocks handed out before it changed are freed as they were made.</summary>
    internal static bool Guarded
    {
        get => s_guarded;
        set
        {
            if (value)
            {
                Interlocked.CompareExchange(ref s_blocks, new ConcurrentDictionary<nint, Block>(), null);
                Interlocked.CompareExchange(ref s_freed, new ConcurrentQueue<Block>(), null);
            }
            s_guarded = value;
        }
    }

    /// <summary><paramref name="bytes"/> of memory, as <c>malloc</c> gives them (or zeroed), to be returned to <see cref="Free"/>.</summary>
    public static void* Alloc(nuint bytes, bool zeroed = false)
    {
        if (s_guarded && AllocGuarded(bytes, zeroed) is var guarded && guarded != null) return guarded;
#if NET6_0_OR_GREATER
        return zeroed ? NativeMemory.AllocZeroed(bytes) : NativeMemory.Alloc(bytes);
#else
        var block = (void*)Marshal.AllocHGlobal((nint)bytes);
        if (zeroed) Unsafe.InitBlockUnaligned(block, 0, checked((uint)bytes));
        return block;
#endif
    }

    /// <summary>Frees a block of <see cref="Alloc"/>; null is ignored.</summary>
    public static void Free(void* block)
    {
        if (block == null) return;
        if (s_blocks is { } blocks && blocks.TryRemove((nint)block, out var guarded))
        {
            FreeGuarded(guarded, (byte*)block);
            return;
        }
#if NET6_0_OR_GREATER
        NativeMemory.Free(block);
#else
        Marshal.FreeHGlobal((nint)block);
#endif
    }

    private static void* AllocGuarded(nuint bytes, bool zeroed)
    {
        var page = (nuint)Environment.SystemPageSize;
        var body = ((bytes == 0 ? 1 : bytes) + page - 1) / page * page;
        var total = body + 2 * page;
        var start = (byte*)Map(total);
        if (start == null) return null;
        if (!Protect(start, page, access: false) || !Protect(start + page + body, page, access: false))
        {
            Unmap(start, total);
            return null;
        }
        var block = start + page + (body - bytes);
        Unsafe.InitBlockUnaligned(start + page, Before, (uint)(body - bytes));
        for (nuint done = 0; done < bytes;)
        {
            var part = bytes - done > 1u << 30 ? 1u << 30 : (uint)(bytes - done);
            Unsafe.InitBlockUnaligned(block + done, zeroed ? (byte)0 : Fresh, part);
            done += part;
        }
        s_blocks![(nint)block] = new Block((nint)start, total, bytes);
        return block;
    }

    private static void FreeGuarded(Block guarded, byte* block)
    {
        var page = (nuint)Environment.SystemPageSize;
        for (var p = (byte*)guarded.Base + page; p < block; p++)
            if (*p != Before)
                Environment.FailFast($"FastThumb guarded memory: byte {block - p} before a block of {guarded.Bytes} bytes was overwritten.");

        // unreadable from now on, and given back only after the blocks freed after it: a pointer kept too long faults
        Protect((byte*)guarded.Base, guarded.Total, access: false);
        var freed = s_freed!;
        freed.Enqueue(guarded);
        while (freed.Count > Quarantine && freed.TryDequeue(out var old))
            Unmap((byte*)old.Base, old.Total);
    }

    private static readonly bool s_windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    private static readonly bool s_mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

    private static void* Map(nuint bytes)
    {
        if (s_windows) return (void*)VirtualAlloc(IntPtr.Zero, bytes, 0x3000, 4);                      // MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE
        var mapped = mmap(IntPtr.Zero, bytes, 3, s_mac ? 0x1002 : 0x22, -1, IntPtr.Zero);              // PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON
        return mapped == new IntPtr(-1) ? null : (void*)mapped;
    }

    private static bool Protect(byte* start, nuint bytes, bool access) =>
        s_windows ? VirtualProtect((IntPtr)start, bytes, access ? 4u : 1u, out _) : mprotect((IntPtr)start, bytes, access ? 3 : 0) == 0;

    private static void Unmap(byte* start, nuint bytes)
    {
        if (s_windows) VirtualFree((IntPtr)start, 0, 0x8000);                                          // MEM_RELEASE
        else _ = munmap((IntPtr)start, bytes);
    }

    [DllImport("kernel32")] private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protect);
    [DllImport("kernel32")] private static extern bool VirtualProtect(IntPtr address, nuint size, uint protect, out uint old);
    [DllImport("kernel32")] private static extern bool VirtualFree(IntPtr address, nuint size, uint type);
    [DllImport("libc")] private static extern IntPtr mmap(IntPtr address, nuint length, int protection, int flags, int file, IntPtr offset);
    [DllImport("libc")] private static extern int mprotect(IntPtr address, nuint length, int protection);
    [DllImport("libc")] private static extern int munmap(IntPtr address, nuint length);
}
