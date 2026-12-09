using System.Buffers.Binary;
using System.Text;

namespace MediaCommentEditor.Core.Metadata;

public static class ImageExifCodec
{
    private const int HeaderPeekSize = 12;
    private const int MaxExifBytes = 16 * 1024 * 1024;

    public static string? ReadUserComment(byte[] bytes)
    {
        byte[]? tiff = ExtractTiffFromBytes(bytes);
        return tiff is null ? null : TiffExifCodec.ReadUserComment(tiff);
    }

    public static string? ReadUserComment(Stream input)
    {
        byte[]? tiff = ExtractTiffFromStream(input);
        return tiff is null ? null : TiffExifCodec.ReadUserComment(tiff);
    }

    public static byte[]? PatchComment(byte[] bytes, string? comment)
    {
        string? normalized = TiffExifCodec.NormalizeComment(comment);
        if (JpegExifCodec.Matches(bytes))
        {
            return JpegExifCodec.Patch(bytes, normalized);
        }
        if (PngExifCodec.Matches(bytes))
        {
            return PngExifCodec.Patch(bytes, normalized);
        }
        if (WebpExifCodec.Matches(bytes))
        {
            return WebpExifCodec.Patch(bytes, normalized);
        }
        return null;
    }

    public static byte[]? ExtractTiffFromBytes(byte[] bytes)
    {
        if (JpegExifCodec.Matches(bytes))
        {
            return JpegExifCodec.ExtractTiff(bytes);
        }
        if (PngExifCodec.Matches(bytes))
        {
            return PngExifCodec.ExtractTiff(bytes);
        }
        if (WebpExifCodec.Matches(bytes))
        {
            return WebpExifCodec.ExtractTiff(bytes);
        }
        return null;
    }

    private static byte[]? ExtractTiffFromStream(Stream input)
    {
        byte[] head = new byte[HeaderPeekSize];
        int firstRead = ReadExact(input, head, 0, 2);
        if (firstRead < 2)
        {
            return null;
        }
        if (head[0] == 0xFF && head[1] == 0xD8)
        {
            return JpegExifCodec.ExtractTiffFromStream(input);
        }
        if (ReadExact(input, head, 2, HeaderPeekSize - 2) < HeaderPeekSize - 2)
        {
            return null;
        }
        if (PngExifCodec.Matches(head))
        {
            byte[] pushBack = head[8..HeaderPeekSize];
            return PngExifCodec.ExtractTiffFromStream(pushBack, input);
        }
        if (WebpExifCodec.Matches(head))
        {
            return WebpExifCodec.ExtractTiffFromStream(input);
        }
        return null;
    }

    internal static int ReadExact(Stream input, byte[] dst, int offset, int len)
    {
        int total = 0;
        while (total < len)
        {
            int read = input.Read(dst, offset + total, len - total);
            if (read <= 0)
            {
                break;
            }
            total += read;
        }
        return total;
    }

    internal static bool SkipFully(Stream input, long count)
    {
        if (count <= 0L)
        {
            return count == 0L;
        }

        if (input.CanSeek)
        {
            long target = input.Position + count;
            if (target > input.Length)
            {
                return false;
            }
            input.Position = target;
            return true;
        }

        long remaining = count;
        byte[] scratch = new byte[4096];
        while (remaining > 0L)
        {
            int read = input.Read(scratch, 0, (int)Math.Min(remaining, scratch.Length));
            if (read <= 0)
            {
                return false;
            }
            remaining -= read;
        }
        return true;
    }

    internal static byte[]? ReadCappedBytes(Stream input, int len)
    {
        if (len < 0 || len > MaxExifBytes)
        {
            return null;
        }
        byte[] output = new byte[len];
        return ReadExact(input, output, 0, len) == len ? output : null;
    }

    internal static bool IsStandaloneJpegMarker(int marker) =>
        marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0xD8;

    private static class JpegExifCodec
    {
        private static readonly byte[] ExifApp1Id = "Exif\0\0"u8.ToArray();
        private const int MaxSegmentPayload = 0xFFFF;

        public static bool Matches(ReadOnlySpan<byte> bytes) =>
            bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8;

        public static byte[]? ExtractTiff(byte[] bytes)
        {
            SegmentLoc? loc = FindExifSegment(bytes);
            return loc is { } l ? bytes[l.TiffStart..l.End] : null;
        }

        public static byte[]? ExtractTiffFromStream(Stream input)
        {
            while (true)
            {
                int? marker = NextMarker(input);
                if (marker is null || marker == 0xDA || marker == 0xD9)
                {
                    return null;
                }
                if (IsStandaloneJpegMarker(marker.Value))
                {
                    continue;
                }

                int? payloadLen = ReadSegmentPayloadLength(input);
                if (payloadLen is null)
                {
                    return null;
                }

                if (marker == 0xE1 && payloadLen.Value > ExifApp1Id.Length)
                {
                    byte[] idBuf = new byte[ExifApp1Id.Length];
                    if (ReadExact(input, idBuf, 0, idBuf.Length) < idBuf.Length)
                    {
                        return null;
                    }
                    int remLen = payloadLen.Value - idBuf.Length;
                    if (idBuf.AsSpan().SequenceEqual(ExifApp1Id))
                    {
                        return ReadCappedBytes(input, remLen);
                    }
                    if (!SkipFully(input, remLen))
                    {
                        return null;
                    }
                }
                else
                {
                    if (!SkipFully(input, payloadLen.Value))
                    {
                        return null;
                    }
                }
            }
        }

        private static int? ReadSegmentPayloadLength(Stream input)
        {
            byte[] lenBytes = new byte[2];
            if (ReadExact(input, lenBytes, 0, 2) < 2)
            {
                return null;
            }
            int segLen = (lenBytes[0] << 8) | lenBytes[1];
            return segLen >= 2 ? segLen - 2 : null;
        }

        public static byte[]? Patch(byte[] bytes, string? normalizedComment)
        {
            SegmentLoc? loc = FindExifSegment(bytes);
            byte[]? existingTiff = loc is { } l ? bytes[l.TiffStart..l.End] : null;
            byte[] updatedTiff = TiffExifCodec.UpdateTiffUserComment(existingTiff, normalizedComment);

            if (updatedTiff.Length == 0)
            {
                if (loc is not { } existingLoc)
                {
                    return bytes;
                }
                byte[] stripped = new byte[existingLoc.Start + (bytes.Length - existingLoc.End)];
                bytes.AsSpan(0, existingLoc.Start).CopyTo(stripped);
                bytes.AsSpan(existingLoc.End).CopyTo(stripped.AsSpan(existingLoc.Start));
                return stripped;
            }

            int segmentLength = 2 + ExifApp1Id.Length + updatedTiff.Length;
            if (segmentLength > MaxSegmentPayload)
            {
                throw new InvalidOperationException("Comment exceeds JPEG EXIF APP1 64 KB segment limit.");
            }

            byte[] segmentBytes = new byte[2 + segmentLength];
            segmentBytes[0] = 0xFF;
            segmentBytes[1] = 0xE1;
            segmentBytes[2] = (byte)((segmentLength >> 8) & 0xFF);
            segmentBytes[3] = (byte)(segmentLength & 0xFF);
            ExifApp1Id.CopyTo(segmentBytes, 4);
            updatedTiff.CopyTo(segmentBytes, 4 + ExifApp1Id.Length);

            if (loc is { } replaceLoc)
            {
                byte[] output = new byte[replaceLoc.Start + segmentBytes.Length + (bytes.Length - replaceLoc.End)];
                bytes.AsSpan(0, replaceLoc.Start).CopyTo(output);
                segmentBytes.CopyTo(output, replaceLoc.Start);
                bytes.AsSpan(replaceLoc.End).CopyTo(output.AsSpan(replaceLoc.Start + segmentBytes.Length));
                return output;
            }
            else
            {
                int insertOffset = FindInsertOffset(bytes);
                byte[] output = new byte[bytes.Length + segmentBytes.Length];
                bytes.AsSpan(0, insertOffset).CopyTo(output);
                segmentBytes.CopyTo(output, insertOffset);
                bytes.AsSpan(insertOffset).CopyTo(output.AsSpan(insertOffset + segmentBytes.Length));
                return output;
            }
        }

        private static int? NextMarker(Stream input)
        {
            int b = input.ReadByte();
            while (b != 0xFF)
            {
                if (b < 0)
                {
                    return null;
                }
                b = input.ReadByte();
            }
            int marker = input.ReadByte();
            while (marker == 0xFF)
            {
                marker = input.ReadByte();
            }
            return marker >= 0 ? marker : null;
        }

        private static int FindInsertOffset(byte[] bytes)
        {
            if (bytes.Length >= 6 && bytes[2] == 0xFF && bytes[3] == 0xE0)
            {
                int app0Len = (bytes[4] << 8) | bytes[5];
                int app0End = 4 + app0Len;
                if (app0Len >= 2 && app0End <= bytes.Length)
                {
                    return app0End;
                }
            }
            return 2;
        }

        private readonly record struct SegmentLoc(int Start, int TiffStart, int End);

        private static SegmentLoc? FindExifSegment(byte[] bytes)
        {
            int pos = 2;
            while (pos + 2 <= bytes.Length)
            {
                if (bytes[pos] != 0xFF)
                {
                    pos++;
                    continue;
                }

                int markerPos = pos;
                while (pos < bytes.Length && bytes[pos] == 0xFF)
                {
                    pos++;
                }
                if (pos >= bytes.Length)
                {
                    break;
                }

                int marker = bytes[pos];
                pos++;
                if (marker == 0xDA || marker == 0xD9)
                {
                    break;
                }
                if (IsStandaloneJpegMarker(marker))
                {
                    continue;
                }
                if (pos + 2 > bytes.Length)
                {
                    break;
                }

                int len = (bytes[pos] << 8) | bytes[pos + 1];
                int end = pos + len;
                if (len < 2 || end > bytes.Length)
                {
                    break;
                }

                int payloadStart = pos + 2;
                if (marker == 0xE1 &&
                    len - 2 > ExifApp1Id.Length &&
                    bytes.AsSpan(payloadStart, ExifApp1Id.Length).SequenceEqual(ExifApp1Id))
                {
                    return new SegmentLoc(markerPos, payloadStart + ExifApp1Id.Length, end);
                }

                pos = end;
            }
            return null;
        }
    }

    private static class PngExifCodec
    {
        private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        private const string TypeExif = "eXIf";
        private const string TypeIdat = "IDAT";
        private const string TypeIend = "IEND";

        public static bool Matches(ReadOnlySpan<byte> bytes) =>
            bytes.Length >= Signature.Length && bytes[..Signature.Length].SequenceEqual(Signature);

        public static byte[]? ExtractTiff(byte[] bytes)
        {
            PngScan? scan = ScanChunks(bytes);
            return scan?.ExifLoc is { } loc ? bytes[loc.PayloadStart..loc.PayloadEnd] : null;
        }

        public static byte[]? ExtractTiffFromStream(byte[] pushedHeaderBytes, Stream input)
        {
            byte[] pending = pushedHeaderBytes;
            while (true)
            {
                byte[] header = new byte[8];
                int fromPending = Math.Min(pending.Length, 8);
                if (fromPending > 0)
                {
                    pending.AsSpan(0, fromPending).CopyTo(header);
                    pending = fromPending < pending.Length ? pending[fromPending..] : [];
                }

                int remaining = 8 - fromPending;
                if (fromPending < 8 && ReadExact(input, header, fromPending, remaining) < remaining)
                {
                    return null;
                }

                int dataLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
                string type = Encoding.ASCII.GetString(header, 4, 4);
                if (dataLen < 0)
                {
                    return null;
                }
                if (type == TypeExif)
                {
                    return ReadCappedBytes(input, dataLen);
                }
                if (type == TypeIend)
                {
                    return null;
                }
                if (!SkipFully(input, dataLen + 4L))
                {
                    return null;
                }
            }
        }

        public static byte[]? Patch(byte[] bytes, string? normalizedComment)
        {
            PngScan? scan = ScanChunks(bytes);
            if (scan is not { } s)
            {
                return null;
            }

            byte[]? existingTiff = s.ExifLoc is { } loc ? bytes[loc.PayloadStart..loc.PayloadEnd] : null;
            byte[] updatedTiff = TiffExifCodec.UpdateTiffUserComment(existingTiff, normalizedComment);
            byte[] newChunk = updatedTiff.Length == 0 ? [] : BuildExifChunk(updatedTiff);

            if (s.ExifLoc is { } existingLoc)
            {
                byte[] output = new byte[existingLoc.Start + newChunk.Length + (bytes.Length - existingLoc.End)];
                bytes.AsSpan(0, existingLoc.Start).CopyTo(output);
                newChunk.CopyTo(output, existingLoc.Start);
                bytes.AsSpan(existingLoc.End).CopyTo(output.AsSpan(existingLoc.Start + newChunk.Length));
                return output;
            }

            if (newChunk.Length > 0 && s.InsertOffset > 0)
            {
                byte[] output = new byte[bytes.Length + newChunk.Length];
                bytes.AsSpan(0, s.InsertOffset).CopyTo(output);
                newChunk.CopyTo(output, s.InsertOffset);
                bytes.AsSpan(s.InsertOffset).CopyTo(output.AsSpan(s.InsertOffset + newChunk.Length));
                return output;
            }

            return bytes;
        }

        private static byte[] BuildExifChunk(byte[] tiffBytes)
        {
            byte[] typeBytes = Encoding.ASCII.GetBytes(TypeExif);
            uint crc = Crc32Helper.Compute(typeBytes, tiffBytes);

            byte[] buf = new byte[12 + tiffBytes.Length];
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), tiffBytes.Length);
            typeBytes.CopyTo(buf, 4);
            tiffBytes.CopyTo(buf, 8);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8 + tiffBytes.Length, 4), crc);
            return buf;
        }

        private readonly record struct ChunkLoc(int Start, int PayloadStart, int PayloadEnd, int End);
        private readonly record struct PngScan(ChunkLoc? ExifLoc, int InsertOffset);

        private static PngScan? ScanChunks(byte[] bytes)
        {
            if (!Matches(bytes))
            {
                return null;
            }

            int pos = Signature.Length;
            ChunkLoc? exifLoc = null;
            int insertOffset = -1;
            while (pos + 12 <= bytes.Length)
            {
                int len = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(pos, 4));
                string type = Encoding.ASCII.GetString(bytes, pos + 4, 4);
                long totalEnd = pos + 12L + len;
                if (len < 0 || totalEnd > bytes.Length)
                {
                    return null;
                }

                int endInt = (int)totalEnd;
                if (type == TypeIdat && insertOffset < 0)
                {
                    insertOffset = pos;
                }
                if (type == TypeExif)
                {
                    exifLoc = new ChunkLoc(pos, pos + 8, pos + 8 + len, endInt);
                }
                pos = endInt;
                if (type == TypeIend)
                {
                    break;
                }
            }

            return new PngScan(exifLoc, insertOffset > 0 ? insertOffset : pos);
        }
    }

    private static class WebpExifCodec
    {
        private static readonly byte[] Riff = "RIFF"u8.ToArray();
        private static readonly byte[] Webp = "WEBP"u8.ToArray();
        private static readonly byte[] ExifApp1Id = "Exif\0\0"u8.ToArray();
        private const string TypeExif = "EXIF";
        private const string TypeVp8X = "VP8X";
        private const string TypeVp8 = "VP8 ";
        private const string TypeVp8L = "VP8L";
        private const byte Vp8XExifFlag = 0x08;
        private const byte Vp8XAlphaFlag = 0x10;

        public static bool Matches(ReadOnlySpan<byte> bytes) =>
            bytes.Length >= 12 &&
            bytes[..4].SequenceEqual(Riff) &&
            bytes.Slice(8, 4).SequenceEqual(Webp);

        public static byte[]? ExtractTiff(byte[] bytes)
        {
            ChunkLoc? loc = FindExifChunk(bytes);
            return loc is { } l ? StripOptionalExifPrefix(bytes[l.PayloadStart..l.PayloadEnd]) : null;
        }

        public static byte[]? ExtractTiffFromStream(Stream input)
        {
            byte[] hdr = new byte[8];
            while (ReadExact(input, hdr, 0, 8) == 8)
            {
                string type = Encoding.ASCII.GetString(hdr, 0, 4);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
                long padded = size + (size & 1L);
                if (type == TypeExif)
                {
                    if (size > int.MaxValue)
                    {
                        return null;
                    }
                    byte[]? payload = ReadCappedBytes(input, (int)size);
                    return payload is null ? null : StripOptionalExifPrefix(payload);
                }
                if (!SkipFully(input, padded))
                {
                    return null;
                }
            }
            return null;
        }

        public static byte[]? Patch(byte[] bytes, string? normalizedComment)
        {
            ChunkLoc? loc = FindExifChunk(bytes);
            if (loc is null)
            {
                if (normalizedComment is null)
                {
                    return bytes;
                }

                byte[] freshTiff = TiffExifCodec.UpdateTiffUserComment(null, normalizedComment);
                if (freshTiff.Length == 0)
                {
                    return bytes;
                }

                return InsertExifChunkWithVp8XBootstrap(bytes, freshTiff);
            }

            ChunkLoc existingLoc = loc.Value;
            byte[] existingTiff = StripOptionalExifPrefix(bytes[existingLoc.PayloadStart..existingLoc.PayloadEnd]);
            byte[] updatedTiff = TiffExifCodec.UpdateTiffUserComment(existingTiff, normalizedComment);
            byte[] newChunk = updatedTiff.Length == 0 ? [] : BuildExifChunk(updatedTiff);

            byte[] result = new byte[existingLoc.Start + newChunk.Length + (bytes.Length - existingLoc.End)];
            bytes.AsSpan(0, existingLoc.Start).CopyTo(result);
            newChunk.CopyTo(result, existingLoc.Start);
            bytes.AsSpan(existingLoc.End).CopyTo(result.AsSpan(existingLoc.Start + newChunk.Length));

            if (updatedTiff.Length == 0)
            {
                ClearVp8XExifFlagIfPresent(result);
            }
            else
            {
                SetVp8XExifFlagIfPresent(result);
            }

            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4, 4), result.Length - 8);
            return result;
        }

        private static byte[]? InsertExifChunkWithVp8XBootstrap(byte[] bytes, byte[] tiffBytes)
        {
            if (bytes.Length < 20)
            {
                return null;
            }

            byte[] exifChunk = BuildExifChunk(tiffBytes);
            string firstType = Encoding.ASCII.GetString(bytes, 12, 4);

            if (firstType == TypeVp8X)
            {
                byte[] output = new byte[bytes.Length + exifChunk.Length];
                bytes.CopyTo(output, 0);
                exifChunk.CopyTo(output, bytes.Length);
                SetVp8XExifFlagIfPresent(output);
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), output.Length - 8);
                return output;
            }

            if (!TryExtractSimpleCanvasInfo(bytes, out int width, out int height, out bool hasAlpha))
            {
                return null;
            }

            byte[] vp8xChunk = BuildVp8XChunk(width, height, hasAlpha, hasExif: true);
            byte[] result = new byte[12 + vp8xChunk.Length + (bytes.Length - 12) + exifChunk.Length];
            bytes.AsSpan(0, 12).CopyTo(result);
            vp8xChunk.CopyTo(result, 12);
            bytes.AsSpan(12).CopyTo(result.AsSpan(12 + vp8xChunk.Length));
            exifChunk.CopyTo(result, result.Length - exifChunk.Length);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4, 4), result.Length - 8);
            return result;
        }

        private static bool TryExtractSimpleCanvasInfo(byte[] bytes, out int width, out int height, out bool hasAlpha)
        {
            width = 0;
            height = 0;
            hasAlpha = false;

            int pos = 12;
            while (pos + 8 <= bytes.Length)
            {
                string type = Encoding.ASCII.GetString(bytes, pos, 4);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
                long paddedEnd = pos + 8L + size + (size & 1L);
                if (pos + 8L + size > bytes.Length)
                {
                    return false;
                }

                int payloadStart = pos + 8;
                if (type == TypeVp8 && size >= 10)
                {
                    // VP8 keyframe start code at payload offset 3..5: 0x9D 0x01 0x2A
                    if (bytes[payloadStart + 3] == 0x9D &&
                        bytes[payloadStart + 4] == 0x01 &&
                        bytes[payloadStart + 5] == 0x2A)
                    {
                        width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(payloadStart + 6, 2)) & 0x3FFF;
                        height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(payloadStart + 8, 2)) & 0x3FFF;
                        return width > 0 && height > 0;
                    }
                    return false;
                }

                if (type == TypeVp8L && size >= 5)
                {
                    if (bytes[payloadStart] == 0x2F)
                    {
                        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(payloadStart + 1, 4));
                        width = (int)(bits & 0x3FFF) + 1;
                        height = (int)((bits >> 14) & 0x3FFF) + 1;
                        hasAlpha = ((bits >> 28) & 1U) != 0U;
                        return width > 0 && height > 0;
                    }
                    return false;
                }

                pos = (int)Math.Min(paddedEnd, bytes.Length);
            }

            return false;
        }

        private static byte[] BuildVp8XChunk(int width, int height, bool hasAlpha, bool hasExif)
        {
            byte[] chunk = new byte[18]; // 8-byte RIFF header + 10-byte VP8X payload
            Encoding.ASCII.GetBytes(TypeVp8X).CopyTo(chunk, 0);
            BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4, 4), 10);

            byte flags = 0;
            if (hasExif) flags |= Vp8XExifFlag;
            if (hasAlpha) flags |= Vp8XAlphaFlag;
            chunk[8] = flags;
            // chunk[9..11] remain 0 (reserved 24 bits)

            int wMinus1 = width - 1;
            int hMinus1 = height - 1;
            chunk[12] = (byte)(wMinus1 & 0xFF);
            chunk[13] = (byte)((wMinus1 >> 8) & 0xFF);
            chunk[14] = (byte)((wMinus1 >> 16) & 0xFF);
            chunk[15] = (byte)(hMinus1 & 0xFF);
            chunk[16] = (byte)((hMinus1 >> 8) & 0xFF);
            chunk[17] = (byte)((hMinus1 >> 16) & 0xFF);
            return chunk;
        }

        private static byte[] StripOptionalExifPrefix(byte[] payload)
        {
            bool hasPrefix = payload.Length > ExifApp1Id.Length &&
                             payload.AsSpan(0, ExifApp1Id.Length).SequenceEqual(ExifApp1Id);
            return hasPrefix ? payload[ExifApp1Id.Length..] : payload;
        }

        private static byte[] BuildExifChunk(byte[] tiffBytes)
        {
            int pad = tiffBytes.Length & 1;
            byte[] buf = new byte[8 + tiffBytes.Length + pad];
            Encoding.ASCII.GetBytes(TypeExif).CopyTo(buf, 0);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), tiffBytes.Length);
            tiffBytes.CopyTo(buf, 8);
            return buf;
        }

        private static void ClearVp8XExifFlagIfPresent(byte[] webp)
        {
            if (webp.Length >= 24 && Encoding.ASCII.GetString(webp, 12, 4) == TypeVp8X)
            {
                webp[20] = (byte)(webp[20] & ~Vp8XExifFlag);
            }
        }

        private static void SetVp8XExifFlagIfPresent(byte[] webp)
        {
            if (webp.Length >= 24 && Encoding.ASCII.GetString(webp, 12, 4) == TypeVp8X)
            {
                webp[20] = (byte)(webp[20] | Vp8XExifFlag);
            }
        }

        private readonly record struct ChunkLoc(int Start, int PayloadStart, int PayloadEnd, int End);

        private static ChunkLoc? FindExifChunk(byte[] bytes)
        {
            int pos = 12;
            while (pos + 8 <= bytes.Length)
            {
                string type = Encoding.ASCII.GetString(bytes, pos, 4);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
                long paddedEnd = pos + 8L + size + (size & 1L);
                if (pos + 8L + size > bytes.Length)
                {
                    return null;
                }
                int safeEnd = (int)Math.Min(paddedEnd, bytes.Length);
                if (type == TypeExif)
                {
                    return new ChunkLoc(pos, pos + 8, pos + 8 + (int)size, safeEnd);
                }
                pos = safeEnd;
            }
            return null;
        }
    }

    private static class Crc32Helper
    {
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int j = 0; j < 8; j++)
                {
                    c = (c & 1) != 0 ? (0xEDB88320U ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }

        public static uint Compute(ReadOnlySpan<byte> typeBytes, ReadOnlySpan<byte> payload)
        {
            uint crc = 0xFFFF_FFFFU;
            foreach (byte b in typeBytes)
            {
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }
            foreach (byte b in payload)
            {
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            }
            return crc ^ 0xFFFF_FFFFU;
        }
    }
}
