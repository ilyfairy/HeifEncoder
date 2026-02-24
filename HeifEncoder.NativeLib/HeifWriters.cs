using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace HeifEncoder.NativeLib;

internal unsafe interface IHeifWriter
{
    long BytesWritten { get; }
    bool TryWrite(ReadOnlySpan<byte> data);
}

internal unsafe sealed class CallbackHeifWriter : IHeifWriter
{
    private readonly delegate* unmanaged[Stdcall]<nint, byte*, int, int> _write;
    private readonly nint _user;
    private long _written;

    public CallbackHeifWriter(nint writeFn, nint user)
    {
        if (writeFn == 0) throw new ArgumentNullException(nameof(writeFn));
        _write = (delegate* unmanaged[Stdcall]<nint, byte*, int, int>)writeFn;
        _user = user;
    }

    public long BytesWritten => _written;

    public bool TryWrite(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return true;

        fixed (byte* p = data)
        {
            int rc = _write(_user, p, data.Length);
            if (rc != 0) return false;
        }

        _written += data.Length;
        return true;
    }
}

internal unsafe sealed class UnmanagedBufferHeifWriter : IHeifWriter
{
    private readonly byte* _dst;
    private readonly int _capacity;
    private int _pos;

    public UnmanagedBufferHeifWriter(byte* dst, int capacity)
    {
        if (dst == null) throw new ArgumentNullException(nameof(dst));
        _dst = dst;
        _capacity = capacity;
        _pos = 0;
    }

    public long BytesWritten => _pos;

    public bool TryWrite(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return true;
        if (_pos > _capacity - data.Length) return false;

        fixed (byte* src = data)
        {
            NativeMemory.Copy(src, _dst + _pos, (nuint)data.Length);
        }

        _pos += data.Length;
        return true;
    }
}

internal static class HeifWriterExtensions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteOrThrow(this IHeifWriter writer, ReadOnlySpan<byte> data)
    {
        if (!writer.TryWrite(data))
        {
            throw new InvalidOperationException("Writer refused data");
        }
    }
}

internal sealed class StreamHeifWriter : IHeifWriter, IDisposable
{
    private readonly Stream _stream;
    private long _written;

    public StreamHeifWriter(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public long BytesWritten => _written;

    public bool TryWrite(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return true;
        _stream.Write(data);
        _written += data.Length;
        return true;
    }

    public void Dispose()
    {
        // Do not dispose the underlying stream; caller owns it.
    }
}

internal sealed class PooledBufferHeifWriter : IHeifWriter, IDisposable
{
    private byte[]? _buf;
    private int _pos;
    private bool _disposed;

    public PooledBufferHeifWriter(int initialCapacity = 0)
    {
        if (initialCapacity < 0) throw new ArgumentOutOfRangeException(nameof(initialCapacity));
        if (initialCapacity > 0)
        {
            _buf = ArrayPool<byte>.Shared.Rent(initialCapacity);
        }
    }

    public long BytesWritten => _pos;

    public bool TryWrite(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return true;
        if (_disposed) throw new ObjectDisposedException(nameof(PooledBufferHeifWriter));

        int required = checked(_pos + data.Length);
        if (_buf == null)
        {
            _buf = ArrayPool<byte>.Shared.Rent(Math.Max(64 * 1024, required));
        }
        else if (required > _buf.Length)
        {
            int newCap = _buf.Length;
            while (newCap < required)
            {
                newCap = checked(newCap * 2);
            }

            var newBuf = ArrayPool<byte>.Shared.Rent(newCap);
            Buffer.BlockCopy(_buf, 0, newBuf, 0, _pos);
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = newBuf;
        }

        data.CopyTo(_buf.AsSpan(_pos));
        _pos = required;
        return true;
    }

    public byte[] ToArray()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PooledBufferHeifWriter));
        if (_pos == 0) return Array.Empty<byte>();
        var arr = GC.AllocateUninitializedArray<byte>(_pos);
        _buf!.AsSpan(0, _pos).CopyTo(arr);
        return arr;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_buf != null)
        {
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = null;
        }
        _pos = 0;
    }
}

internal unsafe sealed class CoTaskMemHeifWriter : IHeifWriter, IDisposable
{
    private nint _ptr;
    private int _capacity;
    private int _pos;
    private bool _detached;

    public CoTaskMemHeifWriter(int initialCapacity = 0)
    {
        if (initialCapacity < 0) throw new ArgumentOutOfRangeException(nameof(initialCapacity));
        if (initialCapacity > 0)
        {
            _ptr = Marshal.AllocCoTaskMem(initialCapacity);
            if (_ptr == 0) throw new OutOfMemoryException("AllocCoTaskMem failed");
            _capacity = initialCapacity;
        }
    }

    public long BytesWritten => _pos;

    public bool TryWrite(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return true;
        if (_detached) throw new ObjectDisposedException(nameof(CoTaskMemHeifWriter));

        int required = checked(_pos + data.Length);
        if (required > _capacity)
        {
            int newCap = _capacity <= 0 ? 64 * 1024 : _capacity;
            while (newCap < required)
            {
                newCap = checked(newCap * 2);
            }

            _ptr = _ptr == 0 ? Marshal.AllocCoTaskMem(newCap) : Marshal.ReAllocCoTaskMem(_ptr, newCap);
            if (_ptr == 0) throw new OutOfMemoryException("(Re)AllocCoTaskMem failed");
            _capacity = newCap;
        }

        fixed (byte* src = data)
        {
            NativeMemory.Copy(src, (byte*)_ptr + _pos, (nuint)data.Length);
        }

        _pos = required;
        return true;
    }

    public nint Detach(out int length)
    {
        if (_detached) throw new ObjectDisposedException(nameof(CoTaskMemHeifWriter));
        length = _pos;
        _detached = true;
        nint p = _ptr;
        _ptr = 0;
        _capacity = 0;
        _pos = 0;
        return p;
    }

    public void Dispose()
    {
        if (_detached) return;
        if (_ptr != 0)
        {
            Marshal.FreeCoTaskMem(_ptr);
            _ptr = 0;
        }
        _capacity = 0;
        _pos = 0;
        _detached = true;
    }
}
