using System.Buffers.Binary;
using System.Text;

namespace MediaCommentEditor.Core.Metadata;

internal readonly record struct IsoBoxHeader(
    long Offset,
    long TotalSize,
    long HeaderSize,
    string Type)
{
    public long PayloadOffset => Offset + HeaderSize;
    public long PayloadSize => TotalSize - HeaderSize;
    public long EndOffset => Offset + TotalSize;
}

internal static class IsoBoxUtils
{
    public const long HeaderSize32 = 8L;
    public const long HeaderSize64 = 16L;
    public const long Max32BitSize = 0xFFFF_FFFFL;

    public static List<IsoBoxHeader>? ScanTopLevelBoxes(ISeekableBoxChannel channel, long fileSize)
    {
        List<IsoBoxHeader> boxes = [];
        long offset = 0L;
        while (offset < fileSize)
        {
            IsoBoxHeader? header = ReadBoxHeader(channel, offset, fileSize);
            if (header is not { } h || h.TotalSize < h.HeaderSize || h.EndOffset > fileSize)
            {
                return null;
            }
            boxes.Add(h);
            offset = h.EndOffset;
        }
        return boxes;
    }

    public static IsoBoxHeader? ReadBoxHeader(ISeekableBoxChannel channel, long offset, long limit)
    {
        if (offset + HeaderSize32 > limit)
        {
            return null;
        }

        Span<byte> headerBytes = stackalloc byte[(int)HeaderSize32];
        if (channel.ReadAt(offset, headerBytes) < (int)HeaderSize32)
        {
            return null;
        }

        long size32 = BinaryPrimitives.ReadUInt32BigEndian(headerBytes[..4]);
        string type = Encoding.Latin1.GetString(headerBytes[4..8]);
        return ResolveBoxHeaderSize(channel, offset, limit, size32, type);
    }

    private static IsoBoxHeader? ResolveBoxHeaderSize(
        ISeekableBoxChannel channel,
        long offset,
        long limit,
        long size32,
        string type)
    {
        long headerSize;
        long totalSize;
        switch (size32)
        {
            case 0L:
                headerSize = HeaderSize32;
                totalSize = limit - offset;
                break;
            case 1L:
                if (offset + HeaderSize64 > limit)
                {
                    return null;
                }
                Span<byte> extBytes = stackalloc byte[8];
                if (channel.ReadAt(offset + HeaderSize32, extBytes) < 8)
                {
                    return null;
                }
                headerSize = HeaderSize64;
                totalSize = BinaryPrimitives.ReadInt64BigEndian(extBytes);
                break;
            default:
                headerSize = HeaderSize32;
                totalSize = size32;
                break;
        }

        return totalSize >= headerSize
            ? new IsoBoxHeader(offset, totalSize, headerSize, type)
            : null;
    }

    public static byte[] ReadRange(ISeekableBoxChannel channel, long offset, int length)
    {
        byte[] buf = new byte[length];
        channel.ReadAt(offset, buf);
        return buf;
    }

    public static byte[] BuildBoxHeaderBytes(string type, long payloadSize)
    {
        byte[] typeBytes = Encoding.Latin1.GetBytes(type);
        long total32 = HeaderSize32 + payloadSize;
        if (total32 <= Max32BitSize)
        {
            byte[] buf = new byte[(int)HeaderSize32];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)total32);
            typeBytes.AsSpan(0, 4).CopyTo(buf.AsSpan(4, 4));
            return buf;
        }
        else
        {
            long total64 = HeaderSize64 + payloadSize;
            byte[] buf = new byte[(int)HeaderSize64];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 1U);
            typeBytes.AsSpan(0, 4).CopyTo(buf.AsSpan(4, 4));
            BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(8, 8), total64);
            return buf;
        }
    }
}
