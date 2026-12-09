namespace MediaCommentEditor.Core.Metadata;

public interface ISeekableBoxChannel
{
    long Size { get; }
    int ReadAt(long offset, Span<byte> buffer);
    void WriteAt(long offset, ReadOnlySpan<byte> buffer);
    void Truncate(long size);
    void Flush();
}

public sealed class FileStreamBoxChannel(FileStream stream) : ISeekableBoxChannel
{
    public long Size => stream.Length;

    public int ReadAt(long offset, Span<byte> buffer)
    {
        int total = 0;
        stream.Position = offset;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read <= 0)
            {
                break;
            }
            total += read;
        }
        return total;
    }

    public void WriteAt(long offset, ReadOnlySpan<byte> buffer)
    {
        stream.Position = offset;
        stream.Write(buffer);
    }

    public void Truncate(long size)
    {
        stream.SetLength(size);
    }

    public void Flush()
    {
        stream.Flush(flushToDisk: true);
    }
}

public sealed class MemoryBoxChannel : ISeekableBoxChannel
{
    private byte[] _buffer;
    private long _length;

    public MemoryBoxChannel(byte[]? initialData = null)
    {
        if (initialData is null || initialData.Length == 0)
        {
            _buffer = [];
            _length = 0;
        }
        else
        {
            _buffer = (byte[])initialData.Clone();
            _length = _buffer.Length;
        }
    }

    public long Size => _length;

    public int ReadAt(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset >= _length || buffer.Length == 0)
        {
            return 0;
        }

        int available = (int)Math.Min(buffer.Length, _length - offset);
        _buffer.AsSpan((int)offset, available).CopyTo(buffer);
        return available;
    }

    public void WriteAt(long offset, ReadOnlySpan<byte> buffer)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        long required = offset + buffer.Length;
        EnsureCapacity(required);
        buffer.CopyTo(_buffer.AsSpan((int)offset, buffer.Length));
        if (required > _length)
        {
            _length = required;
        }
    }

    public void Truncate(long size)
    {
        if (size < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }

        if (size > _length)
        {
            EnsureCapacity(size);
        }
        _length = size;
    }

    public void Flush()
    {
    }

    public byte[] ToArray()
    {
        byte[] result = new byte[_length];
        if (_length > 0)
        {
            Array.Copy(_buffer, result, (int)_length);
        }
        return result;
    }

    private void EnsureCapacity(long required)
    {
        if (required <= _buffer.Length)
        {
            return;
        }

        int newCap = Math.Max((int)required, Math.Max(256, _buffer.Length * 2));
        Array.Resize(ref _buffer, newCap);
    }
}
