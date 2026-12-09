using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace MediaCommentEditor.Core.Metadata;

public static class JxlMetadataCodec
{
    private const string TypeJxlSig = "JXL ";
    private const string TypeFtyp = "ftyp";
    private const string TypeJxll = "jxll";
    private const string TypeJxlc = "jxlc";
    private const string TypeExif = "Exif";
    private const string TypeBrob = "brob";
    private const int ExifOffsetPrefixSize = 4;
    private const int MaxMetadataBoxBytes = 16 * 1024 * 1024;
    private const int StreamBufferSize = 65536;
    private const long InMemoryRewriteLimit = 4L * 1024L * 1024L;

    internal static readonly byte[] JxlSignatureBox =
    [
        0x00, 0x00, 0x00, 0x0C,
        (byte)'J', (byte)'X', (byte)'L', (byte)' ',
        0x0D, 0x0A, 0x87, 0x0A
    ];

    private static readonly byte[] JxlFtypBox =
    [
        0x00, 0x00, 0x00, 0x14,
        (byte)'f', (byte)'t', (byte)'y', (byte)'p',
        (byte)'j', (byte)'x', (byte)'l', (byte)' ',
        0x00, 0x00, 0x00, 0x00,
        (byte)'j', (byte)'x', (byte)'l', (byte)' '
    ];

    public static bool IsJxl(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }
        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return IsJxl(new FileStreamBoxChannel(fs));
        }
        catch
        {
            return false;
        }
    }

    public static bool IsJxl(ISeekableBoxChannel channel)
    {
        long size = channel.Size;
        if (size < 2L)
        {
            return false;
        }
        byte[] head = new byte[(int)Math.Min(size, JxlSignatureBox.Length)];
        return channel.ReadAt(0L, head) >= 2 &&
               (IsBareCodestream(head) || IsContainerSignature(head));
    }

    public static string? ReadComment(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }
        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadComment(new FileStreamBoxChannel(fs));
        }
        catch
        {
            return null;
        }
    }

    public static string? ReadComment(ISeekableBoxChannel channel)
    {
        byte[]? tiffBytes = ExtractExifTiffBytes(channel);
        return tiffBytes is null ? null : TiffExifCodec.ReadUserComment(tiffBytes);
    }

    public static bool WriteComment(ISeekableBoxChannel channel, string? comment, string? tempDir = null)
    {
        long fileSize = channel.Size;
        if (fileSize < 2L)
        {
            return false;
        }

        byte[] head = new byte[(int)Math.Min(fileSize, JxlSignatureBox.Length)];
        channel.ReadAt(0L, head);
        string? normalized = TiffExifCodec.NormalizeComment(comment);

        if (!IsBareCodestream(head) && !IsContainerSignature(head))
        {
            throw new InvalidOperationException("Not a valid JXL file.");
        }

        return IsBareCodestream(head)
            ? WriteBareCodestreamComment(channel, fileSize, normalized, tempDir)
            : WriteContainerComment(channel, fileSize, normalized, tempDir);
    }

    private static bool WriteBareCodestreamComment(
        ISeekableBoxChannel channel,
        long fileSize,
        string? normalizedComment,
        string? tempDir)
    {
        if (normalizedComment is null)
        {
            return true;
        }

        byte[] updatedTiff = TiffExifCodec.UpdateTiffUserComment(null, normalizedComment);
        if (updatedTiff.Length == 0)
        {
            return false;
        }

        byte[] exifBox = BuildExifBox(updatedTiff);
        byte[] jxlcHeader = IsoBoxUtils.BuildBoxHeaderBytes(TypeJxlc, fileSize);
        WriteStreamedOrInMemory(channel, fileSize + JxlSignatureBox.Length + JxlFtypBox.Length + exifBox.Length + jxlcHeader.Length, tempDir, outStream =>
        {
            outStream.Write(JxlSignatureBox);
            outStream.Write(JxlFtypBox);
            outStream.Write(exifBox);
            outStream.Write(jxlcHeader);
            CopyChannelRangeToStream(channel, 0L, fileSize, outStream);
        });
        return true;
    }

    private static bool WriteContainerComment(
        ISeekableBoxChannel channel,
        long fileSize,
        string? normalizedComment,
        string? tempDir)
    {
        List<IsoBoxHeader> boxes = IsoBoxUtils.ScanTopLevelBoxes(channel, fileSize)
            ?? throw new InvalidOperationException("Corrupt JXL box structure.");

        byte[]? existingTiff = ExtractExifFromBoxes(channel, boxes);
        if (existingTiff is null && normalizedComment is null)
        {
            return true;
        }

        byte[] updatedTiff = TiffExifCodec.UpdateTiffUserComment(existingTiff, normalizedComment);
        byte[] newExifBox = updatedTiff.Length == 0 ? [] : BuildExifBox(updatedTiff);
        List<IsoBoxHeader> filteredBoxes = boxes.Where(b => !IsExifOrBrobExifBox(channel, b)).ToList();

        int insertAfterIndex = -1;
        for (int i = 0; i < filteredBoxes.Count; i++)
        {
            string t = filteredBoxes[i].Type;
            if (t is TypeJxlSig or TypeFtyp or TypeJxll)
            {
                insertAfterIndex = i;
            }
        }
        insertAfterIndex = Math.Max(insertAfterIndex, 0);

        WriteStreamedOrInMemory(channel, fileSize + newExifBox.Length, tempDir, outStream =>
        {
            for (int i = 0; i < filteredBoxes.Count; i++)
            {
                IsoBoxHeader box = filteredBoxes[i];
                CopyChannelRangeToStream(channel, box.Offset, box.TotalSize, outStream);
                if (i == insertAfterIndex && newExifBox.Length > 0)
                {
                    outStream.Write(newExifBox);
                }
            }
        });
        return true;
    }

    private static byte[]? ExtractExifTiffBytes(ISeekableBoxChannel channel)
    {
        long fileSize = channel.Size;
        if (fileSize < JxlSignatureBox.Length)
        {
            return null;
        }
        byte[] head = IsoBoxUtils.ReadRange(channel, 0L, JxlSignatureBox.Length);
        if (!IsContainerSignature(head))
        {
            return null;
        }
        List<IsoBoxHeader>? boxes = IsoBoxUtils.ScanTopLevelBoxes(channel, fileSize);
        return boxes is null ? null : ExtractExifFromBoxes(channel, boxes);
    }

    private static byte[]? ExtractExifFromBoxes(ISeekableBoxChannel channel, List<IsoBoxHeader> boxes)
    {
        foreach (IsoBoxHeader box in boxes)
        {
            if (box.Type == TypeExif &&
                box.PayloadSize >= ExifOffsetPrefixSize + 8L &&
                box.PayloadSize <= MaxMetadataBoxBytes)
            {
                byte[] payload = IsoBoxUtils.ReadRange(channel, box.PayloadOffset, (int)box.PayloadSize);
                byte[]? stripped = StripExifOffsetPrefix(payload);
                if (stripped is not null)
                {
                    return stripped;
                }
            }
            else if (box.Type == TypeBrob &&
                     box.PayloadSize >= 12L &&
                     box.PayloadSize <= MaxMetadataBoxBytes)
            {
                byte[]? stripped = ExtractExifFromBrob(channel, box);
                if (stripped is not null)
                {
                    return stripped;
                }
            }
        }
        return null;
    }

    private static byte[]? ExtractExifFromBrob(ISeekableBoxChannel channel, IsoBoxHeader box)
    {
        byte[] innerTypeBytes = IsoBoxUtils.ReadRange(channel, box.PayloadOffset, 4);
        if (Encoding.Latin1.GetString(innerTypeBytes) != TypeExif)
        {
            return null;
        }

        byte[] compressed = IsoBoxUtils.ReadRange(channel, box.PayloadOffset + 4L, (int)(box.PayloadSize - 4L));
        try
        {
            using MemoryStream compressedStream = new(compressed);
            using BrotliStream brotli = new(compressedStream, CompressionMode.Decompress);
            using MemoryStream decompressed = new();
            brotli.CopyTo(decompressed);
            return StripExifOffsetPrefix(decompressed.ToArray());
        }
        catch
        {
            return null;
        }
    }

    private static bool IsBareCodestream(ReadOnlySpan<byte> head) =>
        head.Length >= 2 && head[0] == 0xFF && head[1] == 0x0A;

    private static bool IsContainerSignature(ReadOnlySpan<byte> head) =>
        head.Length >= JxlSignatureBox.Length && head[..JxlSignatureBox.Length].SequenceEqual(JxlSignatureBox);

    private static byte[]? StripExifOffsetPrefix(byte[] payload)
    {
        if (payload.Length <= ExifOffsetPrefixSize)
        {
            return null;
        }
        uint tiffOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(0, ExifOffsetPrefixSize));
        long startLong = ExifOffsetPrefixSize + tiffOffset;
        if (startLong < ExifOffsetPrefixSize || startLong >= payload.Length)
        {
            return null;
        }
        return payload[(int)startLong..];
    }

    private static bool IsExifOrBrobExifBox(ISeekableBoxChannel channel, IsoBoxHeader box)
    {
        if (box.Type == TypeExif)
        {
            return true;
        }
        if (box.Type != TypeBrob || box.PayloadSize < 4L)
        {
            return false;
        }
        byte[] innerType = IsoBoxUtils.ReadRange(channel, box.PayloadOffset, 4);
        return Encoding.Latin1.GetString(innerType) == TypeExif;
    }

    private static byte[] BuildExifBox(byte[] tiffBytes)
    {
        byte[] header = IsoBoxUtils.BuildBoxHeaderBytes(TypeExif, ExifOffsetPrefixSize + tiffBytes.Length);
        byte[] output = new byte[header.Length + ExifOffsetPrefixSize + tiffBytes.Length];
        header.CopyTo(output, 0);
        tiffBytes.CopyTo(output, header.Length + ExifOffsetPrefixSize);
        return output;
    }

    private static void WriteStreamedOrInMemory(
        ISeekableBoxChannel channel,
        long estimatedSize,
        string? tempDir,
        Action<Stream> producer)
    {
        if (estimatedSize <= InMemoryRewriteLimit)
        {
            using MemoryStream ms = new((int)Math.Max(estimatedSize, 256));
            producer(ms);
            byte[] result = ms.ToArray();
            channel.WriteAt(0L, result);
            channel.Truncate(result.Length);
            channel.Flush();
            return;
        }

        string dir = string.IsNullOrEmpty(tempDir) ? Path.GetTempPath() : tempDir;
        string tmpFile = Path.Combine(dir, $"jxl_meta_{Guid.NewGuid():N}.jxl");
        try
        {
            using (FileStream fs = new(tmpFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamBufferSize))
            {
                producer(fs);
                fs.Flush();
            }
            CopyFileToChannel(tmpFile, channel);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpFile))
                {
                    File.Delete(tmpFile);
                }
            }
            catch
            {
            }
        }
    }

    private static void CopyChannelRangeToStream(
        ISeekableBoxChannel channel,
        long startOffset,
        long length,
        Stream outStream)
    {
        long remaining = length;
        long offset = startOffset;
        byte[] buf = new byte[StreamBufferSize];
        while (remaining > 0L)
        {
            int toRead = (int)Math.Min(remaining, buf.Length);
            int read = channel.ReadAt(offset, buf.AsSpan(0, toRead));
            if (read <= 0)
            {
                break;
            }
            outStream.Write(buf, 0, read);
            offset += read;
            remaining -= read;
        }
    }

    private static void CopyFileToChannel(string sourcePath, ISeekableBoxChannel channel)
    {
        long newLength = new FileInfo(sourcePath).Length;
        using (FileStream fis = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize))
        {
            byte[] buf = new byte[StreamBufferSize];
            long offset = 0L;
            while (true)
            {
                int read = fis.Read(buf, 0, buf.Length);
                if (read <= 0)
                {
                    break;
                }
                channel.WriteAt(offset, buf.AsSpan(0, read));
                offset += read;
            }
        }
        channel.Truncate(newLength);
        channel.Flush();
    }
}
