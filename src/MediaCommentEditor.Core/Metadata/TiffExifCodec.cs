using System.Buffers.Binary;
using System.Text;

namespace MediaCommentEditor.Core.Metadata;

public static class TiffExifCodec
{
    private const ushort TagExifIfd = 0x8769;
    private const ushort TagUserComment = 0x9286;
    private const ushort TypeShort = 3;
    private const ushort TypeLong = 4;
    private const ushort TypeUndefined = 7;
    private const int EntrySize = 12;
    private const int HeaderSize = 8;
    private const int CharsetPrefixLen = 8;
    private const ushort TiffMagic = 0x002A;

    private static readonly int[] TypeUnitSizes = [0, 1, 1, 2, 4, 8, 1, 1, 2, 4, 8, 4, 8];
    private static readonly byte[] AsciiPrefix = "ASCII\0\0\0"u8.ToArray();
    private static readonly byte[] UnicodePrefix = "UNICODE\0"u8.ToArray();
    private static readonly byte[] ZeroPrefix = new byte[CharsetPrefixLen];

    public static string? NormalizeLineEndings(string? comment)
    {
        if (comment is null)
        {
            return null;
        }

        return comment.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
    }

    public static string? NormalizeComment(string? comment)
    {
        string? normalized = NormalizeLineEndings(comment)?.TrimEnd();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    public static string? ReadUserComment(ReadOnlySpan<byte> tiffBytes)
    {
        if (!TryParseHeader(tiffBytes, out TiffHeader header))
        {
            return null;
        }

        if (!TryReadIfd(tiffBytes, header.Ifd0Offset, header.IsLittleEndian, out TiffIfd ifd0))
        {
            return null;
        }

        TiffEntry? exifPtrEntry = FindEntry(ifd0.Entries, TagExifIfd);
        if (exifPtrEntry is null)
        {
            return null;
        }

        if (!TryReadPointerValue(tiffBytes, exifPtrEntry.Value.OffsetInFile, header.IsLittleEndian, out int exifIfdOffset))
        {
            return null;
        }

        if (!TryReadIfd(tiffBytes, exifIfdOffset, header.IsLittleEndian, out TiffIfd exifIfd))
        {
            return null;
        }

        TiffEntry? commentEntry = FindEntry(exifIfd.Entries, TagUserComment);
        if (commentEntry is null)
        {
            return null;
        }

        byte[]? payload = ReadEntryPayload(tiffBytes, commentEntry.Value.OffsetInFile, header.IsLittleEndian);
        return payload is null ? null : DecodeUserComment(payload, header.IsLittleEndian);
    }

    public static byte[] UpdateTiffUserComment(byte[]? existingTiff, string? comment)
    {
        string? normalized = NormalizeComment(comment);
        if (normalized is null)
        {
            return StripUserComment(existingTiff);
        }

        if (existingTiff is null || !TryParseHeader(existingTiff, out TiffHeader header))
        {
            return BuildMinimalTiff(normalized);
        }

        if (!TryReadIfd(existingTiff, header.Ifd0Offset, header.IsLittleEndian, out TiffIfd ifd0))
        {
            return BuildMinimalTiff(normalized);
        }

        return InsertOrReplaceUserComment(existingTiff, header, ifd0, normalized);
    }

    public static string? DecodeUserComment(ReadOnlySpan<byte> payload, bool isLittleEndian)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        if (payload.Length >= UnicodePrefix.Length && payload[..UnicodePrefix.Length].SequenceEqual(UnicodePrefix))
        {
            string decoded = DecodeUnicodePayload(payload, isLittleEndian);
            return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
        }

        int textStart = (payload.Length >= AsciiPrefix.Length && payload[..AsciiPrefix.Length].SequenceEqual(AsciiPrefix)) ||
                        (payload.Length >= ZeroPrefix.Length && payload[..ZeroPrefix.Length].SequenceEqual(ZeroPrefix))
            ? CharsetPrefixLen
            : 0;

        int end = textStart;
        while (end < payload.Length && payload[end] != 0)
        {
            end++;
        }

        string text = Encoding.UTF8.GetString(payload[textStart..end]);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string DecodeUnicodePayload(ReadOnlySpan<byte> payload, bool isLittleEndian)
    {
        int start = CharsetPrefixLen;
        int remaining = payload.Length - start;
        Encoding encoding;
        if (remaining >= 2 && payload[start] == 0xFE && payload[start + 1] == 0xFF)
        {
            start += 2;
            encoding = Encoding.BigEndianUnicode;
        }
        else if (remaining >= 2 && payload[start] == 0xFF && payload[start + 1] == 0xFE)
        {
            start += 2;
            encoding = Encoding.Unicode;
        }
        else
        {
            encoding = isLittleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode;
        }

        int evenLen = ((payload.Length - start) / 2) * 2;
        if (evenLen <= 0)
        {
            return string.Empty;
        }

        return encoding.GetString(payload.Slice(start, evenLen)).TrimEnd('\0');
    }

    private static byte[] StripUserComment(byte[]? existingTiff)
    {
        if (existingTiff is null || !TryParseHeader(existingTiff, out TiffHeader header))
        {
            return [];
        }

        if (!TryReadIfd(existingTiff, header.Ifd0Offset, header.IsLittleEndian, out TiffIfd ifd0))
        {
            return existingTiff;
        }

        TiffEntry? exifPtr = FindEntry(ifd0.Entries, TagExifIfd);
        if (exifPtr is null)
        {
            return existingTiff;
        }

        if (!TryReadPointerValue(existingTiff, exifPtr.Value.OffsetInFile, header.IsLittleEndian, out int exifOffset))
        {
            return existingTiff;
        }

        if (!TryReadIfd(existingTiff, exifOffset, header.IsLittleEndian, out TiffIfd exifIfd))
        {
            return existingTiff;
        }

        if (exifIfd.Entries.All(e => e.Tag != TagUserComment))
        {
            return existingTiff;
        }

        List<TiffEntry> remainingExif = exifIfd.Entries.Where(e => e.Tag != TagUserComment).ToList();
        if (remainingExif.Count == 0 && exifIfd.NextIfdOffset == 0)
        {
            List<TiffEntry> remainingIfd0 = ifd0.Entries.Where(e => e.Tag != TagExifIfd).ToList();
            if (remainingIfd0.Count == 0 && ifd0.NextIfdOffset == 0)
            {
                return [];
            }

            int newIfd0Offset = existingTiff.Length;
            using MemoryStream ms0 = new(existingTiff.Length + 64);
            ms0.Write(existingTiff);
            ms0.Write(SerializeIfd(remainingIfd0.Select(e => e.RawBytes).ToList(), ifd0.NextIfdOffset, header.IsLittleEndian));
            byte[] res0 = ms0.ToArray();
            WriteUInt32(res0, 4, (uint)newIfd0Offset, header.IsLittleEndian);
            return res0;
        }

        int newExifOffset = existingTiff.Length;
        using MemoryStream ms = new(existingTiff.Length + 64);
        ms.Write(existingTiff);
        ms.Write(SerializeIfd(remainingExif.Select(e => e.RawBytes).ToList(), exifIfd.NextIfdOffset, header.IsLittleEndian));
        byte[] result = ms.ToArray();
        WriteUInt32(result, exifPtr.Value.OffsetInFile + HeaderSize, (uint)newExifOffset, header.IsLittleEndian);
        return result;
    }

    private static byte[] InsertOrReplaceUserComment(
        byte[] existingTiff,
        TiffHeader header,
        TiffIfd ifd0,
        string comment)
    {
        byte[] encoded = EncodeUserComment(comment, header.IsLittleEndian);
        TiffEntry? exifPtr = FindEntry(ifd0.Entries, TagExifIfd);
        TiffIfd? existingExif = null;
        if (exifPtr is { } ptr &&
            TryReadPointerValue(existingTiff, ptr.OffsetInFile, header.IsLittleEndian, out int exifOffset) &&
            TryReadIfd(existingTiff, exifOffset, header.IsLittleEndian, out TiffIfd parsedExif))
        {
            existingExif = parsedExif;
        }

        if (exifPtr is { } foundPtr && existingExif is { } foundExif)
        {
            return AppendUpdatedExifIfd(existingTiff, header, foundPtr, foundExif, encoded);
        }

        return AppendIfd0AndExifIfd(existingTiff, header, ifd0, encoded);
    }

    private static byte[] AppendUpdatedExifIfd(
        byte[] existingTiff,
        TiffHeader header,
        TiffEntry exifPtr,
        TiffIfd existingExif,
        byte[] encodedComment)
    {
        List<TiffEntry> filtered = existingExif.Entries.Where(e => e.Tag != TagUserComment).ToList();
        int newExifOffset = existingTiff.Length;
        int ifdSize = 2 + (filtered.Count + 1) * EntrySize + 4;
        int dataOffset = newExifOffset + ifdSize;

        byte[] commentRawEntry = BuildEntry(
            TagUserComment,
            TypeUndefined,
            (uint)encodedComment.Length,
            encodedComment.Length <= 4 ? 0U : (uint)dataOffset,
            encodedComment.Length <= 4 ? encodedComment : null,
            header.IsLittleEndian);

        List<byte[]> sortedEntries = filtered
            .Select(e => (Tag: e.Tag, Raw: e.RawBytes))
            .Append((Tag: TagUserComment, Raw: commentRawEntry))
            .OrderBy(pair => pair.Tag)
            .Select(pair => pair.Raw)
            .ToList();

        using MemoryStream ms = new(existingTiff.Length + ifdSize + encodedComment.Length);
        ms.Write(existingTiff);
        ms.Write(SerializeIfd(sortedEntries, existingExif.NextIfdOffset, header.IsLittleEndian));
        if (encodedComment.Length > 4)
        {
            ms.Write(encodedComment);
        }

        byte[] result = ms.ToArray();
        WriteUInt32(result, exifPtr.OffsetInFile + HeaderSize, (uint)newExifOffset, header.IsLittleEndian);
        return result;
    }

    private static byte[] AppendIfd0AndExifIfd(
        byte[] existingTiff,
        TiffHeader header,
        TiffIfd ifd0,
        byte[] encodedComment)
    {
        List<TiffEntry> filteredIfd0 = ifd0.Entries.Where(e => e.Tag != TagExifIfd).ToList();
        int newIfd0Offset = existingTiff.Length;
        int ifd0Size = 2 + (filteredIfd0.Count + 1) * EntrySize + 4;
        int newExifOffset = newIfd0Offset + ifd0Size;
        int exifIfdSize = 2 + EntrySize + 4;
        int dataOffset = newExifOffset + exifIfdSize;

        byte[] exifPtrEntry = BuildEntry(
            TagExifIfd,
            TypeLong,
            1,
            (uint)newExifOffset,
            null,
            header.IsLittleEndian);

        List<byte[]> sortedIfd0 = filteredIfd0
            .Select(e => (Tag: e.Tag, Raw: e.RawBytes))
            .Append((Tag: TagExifIfd, Raw: exifPtrEntry))
            .OrderBy(pair => pair.Tag)
            .Select(pair => pair.Raw)
            .ToList();

        byte[] commentEntry = BuildEntry(
            TagUserComment,
            TypeUndefined,
            (uint)encodedComment.Length,
            encodedComment.Length <= 4 ? 0U : (uint)dataOffset,
            encodedComment.Length <= 4 ? encodedComment : null,
            header.IsLittleEndian);

        using MemoryStream ms = new(existingTiff.Length + ifd0Size + exifIfdSize + encodedComment.Length);
        ms.Write(existingTiff);
        ms.Write(SerializeIfd(sortedIfd0, ifd0.NextIfdOffset, header.IsLittleEndian));
        ms.Write(SerializeIfd([commentEntry], 0, header.IsLittleEndian));
        if (encodedComment.Length > 4)
        {
            ms.Write(encodedComment);
        }

        byte[] result = ms.ToArray();
        WriteUInt32(result, 4, (uint)newIfd0Offset, header.IsLittleEndian);
        return result;
    }

    private static byte[] BuildMinimalTiff(string comment)
    {
        const bool isLittleEndian = true;
        byte[] encoded = EncodeUserComment(comment, isLittleEndian);
        const int ifd0Offset = HeaderSize;
        const int ifd0Size = 2 + EntrySize + 4;
        const int exifIfdOffset = ifd0Offset + ifd0Size;
        const int exifIfdSize = 2 + EntrySize + 4;
        const int dataOffset = exifIfdOffset + exifIfdSize;

        byte[] exifPtrEntry = BuildEntry(TagExifIfd, TypeLong, 1, exifIfdOffset, null, isLittleEndian);
        byte[] commentEntry = BuildEntry(
            TagUserComment,
            TypeUndefined,
            (uint)encoded.Length,
            encoded.Length <= 4 ? 0U : (uint)dataOffset,
            encoded.Length <= 4 ? encoded : null,
            isLittleEndian);

        using MemoryStream ms = new(dataOffset + encoded.Length);
        ms.Write(BuildHeader(isLittleEndian, ifd0Offset));
        ms.Write(SerializeIfd([exifPtrEntry], 0, isLittleEndian));
        ms.Write(SerializeIfd([commentEntry], 0, isLittleEndian));
        if (encoded.Length > 4)
        {
            ms.Write(encoded);
        }
        return ms.ToArray();
    }

    private static byte[] EncodeUserComment(string comment, bool isLittleEndian)
    {
        bool isPureAscii = true;
        foreach (char ch in comment)
        {
            if (ch > 0x7F)
            {
                isPureAscii = false;
                break;
            }
        }

        if (isPureAscii)
        {
            byte[] asciiBytes = Encoding.ASCII.GetBytes(comment);
            byte[] output = new byte[AsciiPrefix.Length + asciiBytes.Length + 1];
            AsciiPrefix.CopyTo(output, 0);
            asciiBytes.CopyTo(output, AsciiPrefix.Length);
            output[^1] = 0;
            return output;
        }

        Encoding encoding = isLittleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode;
        byte[] utf16Bytes = encoding.GetBytes(comment);
        byte[] result = new byte[UnicodePrefix.Length + utf16Bytes.Length];
        UnicodePrefix.CopyTo(result, 0);
        utf16Bytes.CopyTo(result, UnicodePrefix.Length);
        return result;
    }

    private readonly record struct TiffHeader(bool IsLittleEndian, int Ifd0Offset);
    private readonly record struct TiffEntry(ushort Tag, int OffsetInFile, byte[] RawBytes);
    private readonly record struct TiffIfd(List<TiffEntry> Entries, uint NextIfdOffset);

    private static bool TryParseHeader(ReadOnlySpan<byte> data, out TiffHeader header)
    {
        header = default;
        if (data.Length < HeaderSize)
        {
            return false;
        }

        bool isLittleEndian;
        if (data[0] == (byte)'I' && data[1] == (byte)'I')
        {
            isLittleEndian = true;
        }
        else if (data[0] == (byte)'M' && data[1] == (byte)'M')
        {
            isLittleEndian = false;
        }
        else
        {
            return false;
        }

        if (ReadUInt16(data, 2, isLittleEndian) != TiffMagic)
        {
            return false;
        }

        uint ifd0Offset = ReadUInt32(data, 4, isLittleEndian);
        if (ifd0Offset < HeaderSize || ifd0Offset >= (uint)data.Length)
        {
            return false;
        }

        header = new TiffHeader(isLittleEndian, (int)ifd0Offset);
        return true;
    }

    private static bool TryReadIfd(ReadOnlySpan<byte> data, int offset, bool isLittleEndian, out TiffIfd ifd)
    {
        ifd = default;
        if (offset < HeaderSize || offset + 2 > data.Length)
        {
            return false;
        }

        ushort count = ReadUInt16(data, offset, isLittleEndian);
        long tableEnd = offset + 2L + (long)count * EntrySize + 4L;
        if (tableEnd > data.Length)
        {
            return false;
        }

        List<TiffEntry> entries = new(count);
        for (int i = 0; i < count; i++)
        {
            int entryOffset = offset + 2 + i * EntrySize;
            ushort tag = ReadUInt16(data, entryOffset, isLittleEndian);
            byte[] raw = data.Slice(entryOffset, EntrySize).ToArray();
            entries.Add(new TiffEntry(tag, entryOffset, raw));
        }

        uint nextOffset = ReadUInt32(data, offset + 2 + count * EntrySize, isLittleEndian);
        ifd = new TiffIfd(entries, nextOffset);
        return true;
    }

    private static TiffEntry? FindEntry(List<TiffEntry> entries, ushort tag)
    {
        foreach (TiffEntry entry in entries)
        {
            if (entry.Tag == tag)
            {
                return entry;
            }
        }
        return null;
    }

    private static bool TryReadPointerValue(ReadOnlySpan<byte> data, int entryOffset, bool isLittleEndian, out int offset)
    {
        offset = 0;
        ushort type = ReadUInt16(data, entryOffset + 2, isLittleEndian);
        uint count = ReadUInt32(data, entryOffset + 4, isLittleEndian);
        if (count != 1U)
        {
            return false;
        }

        long value = type switch
        {
            TypeShort => ReadUInt16(data, entryOffset + HeaderSize, isLittleEndian),
            TypeLong => ReadUInt32(data, entryOffset + HeaderSize, isLittleEndian),
            _ => -1L
        };

        if (value < HeaderSize || value >= data.Length)
        {
            return false;
        }

        offset = (int)value;
        return true;
    }

    private static byte[]? ReadEntryPayload(ReadOnlySpan<byte> data, int entryOffset, bool isLittleEndian)
    {
        ushort type = ReadUInt16(data, entryOffset + 2, isLittleEndian);
        uint count = ReadUInt32(data, entryOffset + 4, isLittleEndian);
        int unitSize = type < TypeUnitSizes.Length ? TypeUnitSizes[type] : 0;
        if (unitSize == 0)
        {
            return null;
        }

        long byteLenLong = count * (long)unitSize;
        if (byteLenLong <= 0L || byteLenLong > data.Length)
        {
            return null;
        }

        int byteLen = (int)byteLenLong;
        if (byteLen <= 4)
        {
            return data.Slice(entryOffset + HeaderSize, byteLen).ToArray();
        }

        uint valueOffset = ReadUInt32(data, entryOffset + HeaderSize, isLittleEndian);
        if ((long)valueOffset + byteLen > data.Length)
        {
            return null;
        }

        return data.Slice((int)valueOffset, byteLen).ToArray();
    }

    private static byte[] BuildHeader(bool isLittleEndian, int ifd0Offset)
    {
        byte[] buf = new byte[HeaderSize];
        byte endianByte = (byte)(isLittleEndian ? 'I' : 'M');
        buf[0] = endianByte;
        buf[1] = endianByte;
        WriteUInt16(buf, 2, TiffMagic, isLittleEndian);
        WriteUInt32(buf, 4, (uint)ifd0Offset, isLittleEndian);
        return buf;
    }

    private static byte[] BuildEntry(
        ushort tag,
        ushort type,
        uint count,
        uint valueOrOffset,
        byte[]? inlineBytes,
        bool isLittleEndian)
    {
        byte[] buf = new byte[EntrySize];
        WriteUInt16(buf, 0, tag, isLittleEndian);
        WriteUInt16(buf, 2, type, isLittleEndian);
        WriteUInt32(buf, 4, count, isLittleEndian);
        if (inlineBytes is not null)
        {
            inlineBytes.AsSpan(0, Math.Min(inlineBytes.Length, 4)).CopyTo(buf.AsSpan(8, 4));
        }
        else
        {
            WriteUInt32(buf, 8, valueOrOffset, isLittleEndian);
        }
        return buf;
    }

    private static byte[] SerializeIfd(List<byte[]> rawEntries, uint nextIfdOffset, bool isLittleEndian)
    {
        byte[] buf = new byte[2 + rawEntries.Count * EntrySize + 4];
        WriteUInt16(buf, 0, (ushort)rawEntries.Count, isLittleEndian);
        int pos = 2;
        foreach (byte[] raw in rawEntries)
        {
            raw.CopyTo(buf, pos);
            pos += EntrySize;
        }
        WriteUInt32(buf, pos, nextIfdOffset, isLittleEndian);
        return buf;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset, bool isLittleEndian) =>
        isLittleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool isLittleEndian) =>
        isLittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));

    private static void WriteUInt16(Span<byte> data, int offset, ushort value, bool isLittleEndian)
    {
        if (isLittleEndian)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.Slice(offset, 2), value);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(data.Slice(offset, 2), value);
        }
    }

    private static void WriteUInt32(Span<byte> data, int offset, uint value, bool isLittleEndian)
    {
        if (isLittleEndian)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(offset, 4), value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(data.Slice(offset, 4), value);
        }
    }
}
