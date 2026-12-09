using System.Buffers.Binary;
using System.Text;

namespace MediaCommentEditor.Core.Metadata;

public static class Mp4MetadataCodec
{
    private const int InternalFreePadBytes = 256;
    private const long MinBoxSize = 8L;
    private const long MaxMoovSizeBytes = 32L * 1024L * 1024L;

    private const string TypeFtyp = "ftyp";
    private const string TypeMoov = "moov";
    private const string TypeMoof = "moof";
    private const string TypeMvex = "mvex";
    private const string TypeMfra = "mfra";
    private const string TypeSidx = "sidx";
    private const string TypeFree = "free";
    private const string TypeSkip = "skip";

    public static bool IsIsoBmff(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }
        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return IsIsoBmff(new FileStreamBoxChannel(fs));
        }
        catch
        {
            return false;
        }
    }

    public static bool IsIsoBmff(ISeekableBoxChannel channel)
    {
        long size = channel.Size;
        IsoBoxHeader? header = IsoBoxUtils.ReadBoxHeader(channel, 0L, size);
        return header?.Type == TypeFtyp;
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
        long fileSize = channel.Size;
        List<IsoBoxHeader>? topBoxes = IsoBoxUtils.ScanTopLevelBoxes(channel, fileSize);
        if (topBoxes is null || topBoxes.Count == 0 || topBoxes[0].Type != TypeFtyp)
        {
            return null;
        }

        IsoBoxHeader? moov = null;
        foreach (IsoBoxHeader box in topBoxes)
        {
            if (box.Type == TypeMoov)
            {
                moov = box;
                break;
            }
        }

        if (moov is not { } m || m.PayloadSize < 1 || m.PayloadSize > MaxMoovSizeBytes)
        {
            return null;
        }

        byte[] moovBytes = IsoBoxUtils.ReadRange(channel, m.PayloadOffset, (int)m.PayloadSize);
        return Mp4MoovCodec.ExtractCommentFromMoov(moovBytes);
    }

    public static bool WriteComment(ISeekableBoxChannel channel, string? comment)
    {
        long fileSize = channel.Size;
        List<IsoBoxHeader> topBoxes = IsoBoxUtils.ScanTopLevelBoxes(channel, fileSize)
            ?? throw new InvalidOperationException("Invalid MP4 container.");

        if (topBoxes.Count == 0 || topBoxes[0].Type != TypeFtyp)
        {
            throw new InvalidOperationException("Not an ISOBMFF file.");
        }

        if (topBoxes.Any(b => b.Type is TypeMoof or TypeMfra or TypeSidx))
        {
            throw new InvalidOperationException("Fragmented MP4 files are not supported.");
        }

        int moovIndex = topBoxes.FindIndex(b => b.Type == TypeMoov);
        if (moovIndex < 0)
        {
            throw new InvalidOperationException("Missing moov box.");
        }

        IsoBoxHeader oldMoov = topBoxes[moovIndex];
        if (oldMoov.PayloadSize < 1 || oldMoov.PayloadSize > MaxMoovSizeBytes)
        {
            throw new InvalidOperationException("Unsupported moov size.");
        }

        byte[] oldMoovPayload = IsoBoxUtils.ReadRange(channel, oldMoov.PayloadOffset, (int)oldMoov.PayloadSize);
        List<Mp4MoovCodec.SliceBox> moovChildren = Mp4MoovCodec.ParseChildBoxes(oldMoovPayload, 0, oldMoovPayload.Length)
            ?? throw new InvalidOperationException("Corrupt moov children.");

        if (moovChildren.Any(c => c.Type == TypeMvex))
        {
            throw new InvalidOperationException("Fragmented MP4 files are not supported.");
        }

        string? normalizedComment = TiffExifCodec.NormalizeComment(comment);
        bool isMoovLast = moovIndex == topBoxes.Count - 1 && oldMoov.EndOffset == fileSize;
        long availableInPlace = oldMoov.TotalSize + Mp4MoovWriter.CountAdjacentFreeBytes(topBoxes, moovIndex);

        byte[] compactMoov = Mp4MoovBuilder.BuildMoovBox(moovChildren, normalizedComment, internalFreeBytes: 0);
        long remaining = availableInPlace - compactMoov.Length;
        bool fitsInPlace = isMoovLast || remaining == 0L || remaining >= MinBoxSize;

        if (fitsInPlace)
        {
            Mp4MoovWriter.WriteMoovInPlace(channel, oldMoov.Offset, compactMoov, availableInPlace, isMoovLast);
        }
        else
        {
            byte[] paddedMoov = Mp4MoovBuilder.BuildMoovBox(moovChildren, normalizedComment, InternalFreePadBytes);
            Mp4MoovWriter.AppendMoovAndFreeOld(channel, fileSize, oldMoov.Offset, paddedMoov);
        }

        return true;
    }

    private static class Mp4MoovWriter
    {
        public static void WriteMoovInPlace(
            ISeekableBoxChannel channel,
            long moovOffset,
            byte[] newMoovBytes,
            long availableSpace,
            bool isMoovLast)
        {
            channel.WriteAt(moovOffset, newMoovBytes);
            if (isMoovLast)
            {
                channel.Truncate(moovOffset + newMoovBytes.Length);
            }
            else
            {
                long remaining = availableSpace - newMoovBytes.Length;
                if (remaining >= MinBoxSize)
                {
                    channel.WriteAt(moovOffset + newMoovBytes.Length, Mp4MoovBuilder.BuildFreeBox((int)remaining));
                }
            }
            channel.Flush();
        }

        public static void AppendMoovAndFreeOld(
            ISeekableBoxChannel channel,
            long fileSize,
            long oldMoovOffset,
            byte[] newMoovBytes)
        {
            channel.WriteAt(fileSize, newMoovBytes);
            channel.Flush();

            // Flip old 'moov' 4CC to 'free' only after the new moov is safely flushed at EOF.
            channel.WriteAt(oldMoovOffset + 4L, Encoding.Latin1.GetBytes(TypeFree));
            channel.Flush();
        }

        public static long CountAdjacentFreeBytes(List<IsoBoxHeader> topBoxes, int moovIndex)
        {
            long total = 0L;
            for (int i = moovIndex + 1; i < topBoxes.Count; i++)
            {
                IsoBoxHeader box = topBoxes[i];
                if (box.Type is TypeFree or TypeSkip)
                {
                    total += box.TotalSize;
                }
                else
                {
                    break;
                }
            }
            return total;
        }
    }

    private static class Mp4MoovCodec
    {
        private const int FullBoxHeaderSize = 4;
        private const int DataBoxHeaderSize = 8;
        private const int DataTypeUtf16Be = 2;

        private const string TypeUdta = "udta";
        private const string TypeMeta = "meta";
        private const string TypeIlst = "ilst";
        private const string TypeData = "data";
        private const string TypeDesc = "desc";
        private static readonly string TypeCmt = Encoding.Latin1.GetString([0xA9, (byte)'c', (byte)'m', (byte)'t']);

        public readonly record struct SliceBox(string Type, byte[] Payload);

        public static string? ExtractCommentFromMoov(byte[] moovPayload)
        {
            List<SliceBox>? moovChildren = ParseChildBoxes(moovPayload, 0, moovPayload.Length);
            SliceBox? udta = FindFirst(moovChildren, TypeUdta);
            if (udta is null) return null;

            List<SliceBox>? udtaChildren = ParseChildBoxes(udta.Value.Payload, 0, udta.Value.Payload.Length);
            SliceBox? meta = FindFirst(udtaChildren, TypeMeta);
            if (meta is null) return null;

            List<SliceBox>? metaChildren = ParseMetaChildren(meta.Value.Payload);
            SliceBox? ilst = FindFirst(metaChildren, TypeIlst);
            if (ilst is null) return null;

            List<SliceBox>? ilstChildren = ParseChildBoxes(ilst.Value.Payload, 0, ilst.Value.Payload.Length);
            SliceBox? targetBox = FindFirst(ilstChildren, TypeCmt) ?? FindFirst(ilstChildren, TypeDesc);
            return targetBox is null ? null : ExtractTextFromItemBox(targetBox.Value.Payload);
        }

        private static SliceBox? FindFirst(List<SliceBox>? list, string type)
        {
            if (list is null) return null;
            foreach (SliceBox box in list)
            {
                if (box.Type == type)
                {
                    return box;
                }
            }
            return null;
        }

        private static string? ExtractTextFromItemBox(byte[] itemPayload)
        {
            List<SliceBox>? itemChildren = ParseChildBoxes(itemPayload, 0, itemPayload.Length);
            SliceBox? dataBox = FindFirst(itemChildren, TypeData);
            if (dataBox is null || dataBox.Value.Payload.Length <= DataBoxHeaderSize)
            {
                return null;
            }

            byte[] payload = dataBox.Value.Payload;
            int typeIndicator = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0, 4));
            ReadOnlySpan<byte> textBytes = payload.AsSpan(DataBoxHeaderSize);
            string decoded = typeIndicator == DataTypeUtf16Be
                ? Encoding.BigEndianUnicode.GetString(textBytes)
                : Encoding.UTF8.GetString(textBytes);

            return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
        }

        public static List<SliceBox>? ParseMetaChildren(byte[] metaPayload)
        {
            if (metaPayload.Length < FullBoxHeaderSize)
            {
                return null;
            }
            return ParseChildBoxes(metaPayload, FullBoxHeaderSize, metaPayload.Length)
                ?? ParseChildBoxes(metaPayload, 0, metaPayload.Length);
        }

        public static List<SliceBox>? ParseChildBoxes(byte[] data, int start, int end)
        {
            List<SliceBox> boxes = [];
            int pos = start;
            while (pos < end)
            {
                (SliceBox Box, int NextPos)? parsed = ReadNextSliceBox(data, pos, end);
                if (parsed is null)
                {
                    return null;
                }
                boxes.Add(parsed.Value.Box);
                pos = parsed.Value.NextPos;
            }
            return boxes;
        }

        private static (SliceBox Box, int NextPos)? ReadNextSliceBox(byte[] data, int pos, int end)
        {
            int headerBase = (int)IsoBoxUtils.HeaderSize32;
            if (pos + headerBase > end)
            {
                return null;
            }

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            string type = Encoding.Latin1.GetString(data, pos + 4, 4);

            int headerSize;
            long totalSize;
            switch (size32)
            {
                case 1U:
                    if (pos + (int)IsoBoxUtils.HeaderSize64 > end)
                    {
                        return null;
                    }
                    headerSize = (int)IsoBoxUtils.HeaderSize64;
                    totalSize = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(pos + headerBase, 8));
                    break;
                case 0U:
                    headerSize = headerBase;
                    totalSize = end - pos;
                    break;
                default:
                    headerSize = headerBase;
                    totalSize = size32;
                    break;
            }

            if (totalSize < headerSize || pos + totalSize > end)
            {
                return null;
            }

            byte[] payload = data[(pos + headerSize)..(int)(pos + totalSize)];
            return (new SliceBox(type, payload), (int)(pos + totalSize));
        }
    }

    private static class Mp4MoovBuilder
    {
        private const int FullBoxHeaderSize = 4;
        private const int DataBoxHeaderSize = 8;
        private const int DataTypeUtf8 = 1;

        private const string TypeUdta = "udta";
        private const string TypeMeta = "meta";
        private const string TypeHdlr = "hdlr";
        private const string TypeIlst = "ilst";
        private const string TypeData = "data";
        private const string TypeDesc = "desc";
        private static readonly string TypeCmt = Encoding.Latin1.GetString([0xA9, (byte)'c', (byte)'m', (byte)'t']);

        public static byte[] BuildMoovBox(
            List<Mp4MoovCodec.SliceBox> moovChildren,
            string? comment,
            int internalFreeBytes)
        {
            List<Mp4MoovCodec.SliceBox> updatedChildren = new(moovChildren.Count + 1);
            bool handledUdta = false;
            foreach (Mp4MoovCodec.SliceBox child in moovChildren)
            {
                if (child.Type == TypeUdta && !handledUdta)
                {
                    handledUdta = true;
                    byte[]? updatedUdta = BuildUpdatedUdta(child.Payload, comment, internalFreeBytes);
                    if (updatedUdta is not null)
                    {
                        updatedChildren.Add(new Mp4MoovCodec.SliceBox(TypeUdta, updatedUdta));
                    }
                }
                else
                {
                    updatedChildren.Add(child);
                }
            }

            if (!handledUdta && (comment is not null || internalFreeBytes > 0))
            {
                byte[]? freshUdta = BuildUpdatedUdta([], comment, internalFreeBytes);
                if (freshUdta is not null)
                {
                    updatedChildren.Add(new Mp4MoovCodec.SliceBox(TypeUdta, freshUdta));
                }
            }

            return SerializeBox(TypeMoov, SerializeBoxes(updatedChildren));
        }

        private static byte[]? BuildUpdatedUdta(byte[] udtaPayload, string? comment, int internalFreeBytes)
        {
            List<Mp4MoovCodec.SliceBox> existingChildren = udtaPayload.Length == 0
                ? []
                : Mp4MoovCodec.ParseChildBoxes(udtaPayload, 0, udtaPayload.Length) ?? [];

            List<Mp4MoovCodec.SliceBox> updated = new(existingChildren.Count + 2);
            bool handledMeta = false;
            foreach (Mp4MoovCodec.SliceBox child in existingChildren)
            {
                if (child.Type == TypeMeta && !handledMeta)
                {
                    handledMeta = true;
                    byte[]? updatedMeta = BuildUpdatedMeta(child.Payload, comment);
                    if (updatedMeta is not null)
                    {
                        updated.Add(new Mp4MoovCodec.SliceBox(TypeMeta, updatedMeta));
                    }
                }
                else if (child.Type != TypeFree)
                {
                    updated.Add(child);
                }
            }

            if (!handledMeta && comment is not null)
            {
                byte[]? freshMeta = BuildUpdatedMeta([], comment);
                if (freshMeta is not null)
                {
                    updated.Add(new Mp4MoovCodec.SliceBox(TypeMeta, freshMeta));
                }
            }

            if (internalFreeBytes >= MinBoxSize)
            {
                updated.Add(new Mp4MoovCodec.SliceBox(TypeFree, new byte[internalFreeBytes - (int)MinBoxSize]));
            }

            return updated.Count == 0 ? null : SerializeBoxes(updated);
        }

        private static byte[]? BuildUpdatedMeta(byte[] metaPayload, string? comment)
        {
            List<Mp4MoovCodec.SliceBox> existing = metaPayload.Length == 0
                ? []
                : Mp4MoovCodec.ParseMetaChildren(metaPayload) ?? [];

            List<Mp4MoovCodec.SliceBox> updated = new(existing.Count + 2);
            bool handledIlst = false;
            foreach (Mp4MoovCodec.SliceBox child in existing)
            {
                if (child.Type == TypeIlst && !handledIlst)
                {
                    handledIlst = true;
                    byte[]? updatedIlst = BuildUpdatedIlst(child.Payload, comment);
                    if (updatedIlst is not null)
                    {
                        updated.Add(new Mp4MoovCodec.SliceBox(TypeIlst, updatedIlst));
                    }
                }
                else
                {
                    updated.Add(child);
                }
            }

            if (!handledIlst && comment is not null)
            {
                byte[]? freshIlst = BuildUpdatedIlst([], comment);
                if (freshIlst is not null)
                {
                    updated.Add(new Mp4MoovCodec.SliceBox(TypeIlst, freshIlst));
                }
            }

            if (updated.Count == 0 || updated.All(b => b.Type == TypeHdlr))
            {
                return null;
            }

            bool hasHdlr = updated.Any(b => b.Type == TypeHdlr);
            List<Mp4MoovCodec.SliceBox> finalChildren = new(updated.Count + 1);
            if (!hasHdlr)
            {
                finalChildren.Add(new Mp4MoovCodec.SliceBox(TypeHdlr, BuildMdirHdlrPayload()));
            }
            finalChildren.AddRange(updated);

            using MemoryStream ms = new();
            ms.Write(new byte[FullBoxHeaderSize]);
            ms.Write(SerializeBoxes(finalChildren));
            return ms.ToArray();
        }

        private static byte[]? BuildUpdatedIlst(byte[] ilstPayload, string? comment)
        {
            List<Mp4MoovCodec.SliceBox> existing = ilstPayload.Length == 0
                ? []
                : Mp4MoovCodec.ParseChildBoxes(ilstPayload, 0, ilstPayload.Length) ?? [];

            List<Mp4MoovCodec.SliceBox> updated = existing
                .Where(child => child.Type != TypeCmt && !(comment is null && child.Type == TypeDesc))
                .ToList();

            if (comment is not null)
            {
                byte[] dataBox = SerializeBox(TypeData, BuildUtf8DataPayload(comment));
                updated.Add(new Mp4MoovCodec.SliceBox(TypeCmt, dataBox));
            }

            return updated.Count == 0 ? null : SerializeBoxes(updated);
        }

        private static byte[] BuildUtf8DataPayload(string text)
        {
            byte[] textBytes = Encoding.UTF8.GetBytes(text);
            byte[] buf = new byte[DataBoxHeaderSize + textBytes.Length];
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), DataTypeUtf8);
            textBytes.CopyTo(buf, DataBoxHeaderSize);
            return buf;
        }

        private static byte[] BuildMdirHdlrPayload()
        {
            byte[] buf = new byte[25];
            Encoding.Latin1.GetBytes("mdir").CopyTo(buf, 8);
            Encoding.Latin1.GetBytes("appl").CopyTo(buf, 12);
            return buf;
        }

        public static byte[] BuildFreeBox(int totalSize)
        {
            int payloadLen = Math.Max(0, totalSize - (int)MinBoxSize);
            return SerializeBox(TypeFree, new byte[payloadLen]);
        }

        private static byte[] SerializeBoxes(List<Mp4MoovCodec.SliceBox> boxes)
        {
            using MemoryStream ms = new();
            foreach (Mp4MoovCodec.SliceBox box in boxes)
            {
                ms.Write(SerializeBox(box.Type, box.Payload));
            }
            return ms.ToArray();
        }

        private static byte[] SerializeBox(string type, byte[] payload)
        {
            byte[] header = IsoBoxUtils.BuildBoxHeaderBytes(type, payload.Length);
            byte[] output = new byte[header.Length + payload.Length];
            header.CopyTo(output, 0);
            payload.CopyTo(output, header.Length);
            return output;
        }
    }
}
