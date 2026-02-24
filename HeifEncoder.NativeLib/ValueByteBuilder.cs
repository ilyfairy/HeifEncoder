using System.Buffers;
using System.Buffers.Binary;

namespace HeifEncoder;

internal ref struct ValueByteBuilder
{
    private Span<byte> _buffer;
    private byte[]? _pooled;
    private int _pos;

    public ValueByteBuilder(Span<byte> initialBuffer)
    {
        _buffer = initialBuffer;
        _pooled = null;
        _pos = 0;
    }

    public int Length => _pos;

    public ReadOnlySpan<byte> WrittenSpan => _buffer[.._pos];

    public void Dispose()
    {
        if (_pooled != null)
        {
            ArrayPool<byte>.Shared.Return(_pooled);
            _pooled = null;
        }
    }

    public byte[] ToArray()
    {
        var arr = new byte[_pos];
        WrittenSpan.CopyTo(arr);
        return arr;
    }

    public void WriteByte(byte b)
    {
        Ensure(1);
        _buffer[_pos++] = b;
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        Ensure(bytes.Length);
        bytes.CopyTo(_buffer[_pos..]);
        _pos += bytes.Length;
    }

    public void WriteUInt16(ushort v)
    {
        Ensure(2);
        BinaryPrimitives.WriteUInt16BigEndian(_buffer.Slice(_pos, 2), v);
        _pos += 2;
    }

    public void WriteUInt32(uint v)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32BigEndian(_buffer.Slice(_pos, 4), v);
        _pos += 4;
    }

    public void WriteInt32(int v)
    {
        Ensure(4);
        BinaryPrimitives.WriteInt32BigEndian(_buffer.Slice(_pos, 4), v);
        _pos += 4;
    }

    public void WriteUInt32At(int offset, uint v)
    {
        if ((uint)offset > (uint)(_pos - 4)) throw new ArgumentOutOfRangeException(nameof(offset));
        BinaryPrimitives.WriteUInt32BigEndian(_buffer.Slice(offset, 4), v);
    }

    public void WriteFourCC(string fourcc)
    {
        if (fourcc.Length != 4) throw new ArgumentException("fourcc must be 4 chars", nameof(fourcc));
        Ensure(4);
        _buffer[_pos++] = (byte)fourcc[0];
        _buffer[_pos++] = (byte)fourcc[1];
        _buffer[_pos++] = (byte)fourcc[2];
        _buffer[_pos++] = (byte)fourcc[3];
    }

    public void WriteCString(string s)
    {
        // ASCII + trailing NUL.
        if (s.Length <= 128)
        {
            Span<byte> tmp = stackalloc byte[128];
            int n = System.Text.Encoding.ASCII.GetBytes(s.AsSpan(), tmp);
            Ensure(n);
            tmp[..n].CopyTo(_buffer[_pos..]);
            _pos += n;
        }
        else
        {
            byte[] bytes = System.Text.Encoding.ASCII.GetBytes(s);
            Write(bytes);
        }
        WriteByte(0);
    }

    private void Ensure(int additional)
    {
        int required = checked(_pos + additional);
        if (required <= _buffer.Length) return;

        int newSize = Math.Max(required, _buffer.Length * 2);
        byte[] rented = ArrayPool<byte>.Shared.Rent(newSize);
        _buffer[.._pos].CopyTo(rented);

        if (_pooled != null)
        {
            ArrayPool<byte>.Shared.Return(_pooled);
        }

        _pooled = rented;
        _buffer = rented;
    }
}
