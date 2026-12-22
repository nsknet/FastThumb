using System.Buffers;
using System.Runtime.InteropServices;

namespace FastThumb.Images;

/// <summary>
/// <see cref="IMemoryOwner{T}"/> backed directly by unmanaged memory (<c>NativeMemory</c> on .NET 6+,
/// <c>Marshal.AllocHGlobal</c> on .NET Framework), keeping multi-megabyte encoded outputs completely off the
/// .NET Large Object Heap and releasing them deterministically on <see cref="IDisposable.Dispose"/>.
/// Uses a <see cref="SafeHandle"/> rather than a direct finalizer on <see cref="MemoryManager{T}"/> (CA2015).
/// </summary>
internal sealed unsafe class UnmanagedMemoryOwner : MemoryManager<byte>
{
    private sealed class NativeHandle : SafeHandle
    {
        public NativeHandle(IntPtr ptr) : base(IntPtr.Zero, ownsHandle: true) => SetHandle(ptr);

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            var ptr = Interlocked.Exchange(ref handle, IntPtr.Zero);
            if (ptr == IntPtr.Zero) return true;
#if NET6_0_OR_GREATER
            NativeMemory.Free((void*)ptr);
#else
            Marshal.FreeHGlobal(ptr);
#endif
            return true;
        }
    }

    private readonly NativeHandle? _handle;
    private readonly int _length;
    private int _disposed;

    public UnmanagedMemoryOwner(int length)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        _length = length;
        if (length == 0) return;
#if NET6_0_OR_GREATER
        var ptr = (IntPtr)NativeMemory.Alloc((nuint)length);
#else
        var ptr = Marshal.AllocHGlobal(length);
#endif
        try
        {
            _handle = new NativeHandle(ptr);
        }
        catch
        {
#if NET6_0_OR_GREATER
            NativeMemory.Free((void*)ptr);
#else
            Marshal.FreeHGlobal(ptr);
#endif
            throw;
        }
    }

    public int Length => _length;

    public override Span<byte> GetSpan()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(UnmanagedMemoryOwner));
        if (_length == 0) return Span<byte>.Empty;
        return new Span<byte>((void*)_handle!.DangerousGetHandle(), _length);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(UnmanagedMemoryOwner));
        if ((uint)elementIndex > (uint)_length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
        if (_length == 0) return new MemoryHandle(null);
        return new MemoryHandle((byte*)_handle!.DangerousGetHandle() + elementIndex);
    }

    public override void Unpin() { }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (disposing) _handle?.Dispose();
    }
}

/// <summary>Wraps a managed <see cref="byte"/> array as an <see cref="IMemoryOwner{T}"/> (no-op dispose).</summary>
internal sealed class ArrayMemoryOwner(byte[] array) : IMemoryOwner<byte>
{
    public Memory<byte> Memory => array;
    public void Dispose() { }
}
