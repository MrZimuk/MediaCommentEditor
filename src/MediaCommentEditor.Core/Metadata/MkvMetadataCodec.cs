using System.Numerics;
using System.Text;

namespace MediaCommentEditor.Core.Metadata;

public static class MkvMetadataCodec
{
    internal const int MaxHeaderSizeBytes = 64 * 1024;
    internal const int MaxTagsSizeBytes = 16 * 1024 * 1024;
    internal const int MaxClusterFallbackHops = 4096;
    internal const long MinVoidElementSize = 2L;
    internal const int MaxVintWidth = 8;
    internal const int SegmentVintHeaderBase = 4;

    internal const long IdEbml = 0x1A45DFA3L;
    internal const long IdDocType = 0x4282L;
    internal const long IdSegment = 0x18538067L;
    internal const long IdSeekHead = 0x114D9B74L;
    internal const long IdSeek = 0x4DBBL;
    internal const long IdSeekId = 0x53ABL;
    internal const long IdSeekPosition = 0x53ACL;
    internal const long IdInfo = 0x1549A966L;
    internal const long IdTracks = 0x1654AE6BL;
    internal const long IdCues = 0x1C53BB6BL;
    internal const long IdCluster = 0x1F43B675L;
    internal const long IdTags = 0x1254C367L;
    internal const long IdVoid = 0xECL;

    internal const long IdTag = 0x7373L;
    internal const long IdTargets = 0x63C0L;
    internal const long IdTargetTypeValue = 0x68CAL;
    internal const long IdTagTrackUid = 0x63C5L;
    internal const long IdTagEditionUid = 0x63C9L;
    internal const long IdTagChapterUid = 0x63C4L;
    internal const long IdTagAttachmentUid = 0x63C6L;
    internal const long IdSimpleTag = 0x67C8L;
    internal const long IdTagName = 0x45A3L;
    internal const long IdTagString = 0x4487L;

    private static readonly HashSet<string> SupportedDocTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "matroska",
        "webm"
    };

    public static bool IsMatroska(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }
        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return IsMatroska(new FileStreamBoxChannel(fs));
        }
        catch
        {
            return false;
        }
    }

    public static bool IsMatroska(ISeekableBoxChannel channel) => MkvContainerIO.ParseContainer(channel) is not null;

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

    public static string? ReadComment(ISeekableBoxChannel channel) => MkvContainerIO.ReadComment(channel);

    public static bool WriteComment(ISeekableBoxChannel channel, string? comment)
    {
        try
        {
            return MkvContainerIO.WriteComment(channel, comment);
        }
        catch
        {
            return false;
        }
    }

    internal readonly record struct EbmlElement(long Offset, long Id, long HeaderSize, long DataSize)
    {
        public bool IsUnknownSize => DataSize < 0L;
        public long PayloadOffset => Offset + HeaderSize;
        public long TotalSize => IsUnknownSize ? -1L : HeaderSize + DataSize;
        public long? EndOffset => IsUnknownSize ? null : Offset + HeaderSize + DataSize;
    }

    private readonly record struct MkvContainer(EbmlElement Segment, long SegmentEnd, long FileSize);

    private sealed class MkvPreClusterScan
    {
        public List<EbmlElement> PreClusterSeekHeads { get; } = [];
        public List<EbmlElement> PreClusterVoids { get; } = [];
        public List<EbmlElement> PreClusterTags { get; } = [];
        public List<long> SeekTagsOffsets { get; } = [];
        public List<long> SeekCuesOffsets { get; } = [];
        public long? FirstClusterOffset { get; set; }
        public bool HasCluster => FirstClusterOffset.HasValue;
    }

    private static class MkvContainerIO
    {
        public static MkvContainer? ParseContainer(ISeekableBoxChannel channel)
        {
            long fileSize = channel.Size;
            if (fileSize < 8L)
            {
                return null;
            }

            EbmlElement? ebmlOpt = EbmlUtils.ReadElementHeader(channel, 0L, fileSize);
            if (ebmlOpt is not { } ebml ||
                ebml.Id != IdEbml ||
                ebml.IsUnknownSize ||
                ebml.DataSize < 1 ||
                ebml.DataSize > MaxHeaderSizeBytes ||
                ebml.EndOffset is not { } ebmlEnd ||
                ebmlEnd > fileSize)
            {
                return null;
            }

            byte[] ebmlPayload = EbmlUtils.ReadRange(channel, ebml.PayloadOffset, (int)ebml.DataSize);
            string? docType = MkvTagCodec.ExtractDocType(ebmlPayload);
            bool supportedDocType = docType is null || SupportedDocTypes.Contains(docType);
            if (!supportedDocType)
            {
                return null;
            }

            EbmlElement? segment = FindSegmentElement(channel, ebmlEnd, fileSize);
            if (segment is not { } seg)
            {
                return null;
            }

            long segEnd = seg.EndOffset is { } end ? Math.Min(end, fileSize) : fileSize;
            return new MkvContainer(seg, segEnd, fileSize);
        }

        private static EbmlElement? FindSegmentElement(ISeekableBoxChannel channel, long startOffset, long fileSize)
        {
            long offset = startOffset;
            while (offset < fileSize)
            {
                EbmlElement? next = EbmlUtils.ReadElementHeader(channel, offset, fileSize);
                if (next is not { } el)
                {
                    return null;
                }
                if (el.Id == IdSegment)
                {
                    return el;
                }
                if (el.Id != IdVoid || el.EndOffset is not { } nextEnd)
                {
                    return null;
                }
                offset = nextEnd;
            }
            return null;
        }

        public static string? ReadComment(ISeekableBoxChannel channel)
        {
            MkvContainer? containerOpt = ParseContainer(channel);
            if (containerOpt is not { } container)
            {
                return null;
            }

            MkvPreClusterScan scan = MkvSegmentScanner.ScanPreClusterAndSeek(channel, container);

            foreach (EbmlElement tagsEl in scan.PreClusterTags)
            {
                string? comment = ReadCommentFromTagsElement(channel, tagsEl);
                if (comment is not null)
                {
                    return comment;
                }
            }

            foreach (long seekTagsOffset in scan.SeekTagsOffsets)
            {
                EbmlElement? tagsEl = EbmlUtils.ReadElementHeader(channel, seekTagsOffset, container.SegmentEnd);
                if (tagsEl is { } el && el.Id == IdTags && !el.IsUnknownSize)
                {
                    string? comment = ReadCommentFromTagsElement(channel, el);
                    if (comment is not null)
                    {
                        return comment;
                    }
                }
            }

            List<EbmlElement> postTags = scan.HasCluster
                ? FindPostClusterTags(channel, container, scan)
                : [];

            foreach (EbmlElement tagsEl in postTags)
            {
                string? comment = ReadCommentFromTagsElement(channel, tagsEl);
                if (comment is not null)
                {
                    return comment;
                }
            }

            return null;
        }

        public static bool WriteComment(ISeekableBoxChannel channel, string? comment)
        {
            MkvContainer? containerOpt = ParseContainer(channel);
            if (containerOpt is not { } container)
            {
                return false;
            }

            MkvPreClusterScan scan = MkvSegmentScanner.ScanPreClusterAndSeek(channel, container);
            List<EbmlElement> postTags = scan.HasCluster
                ? FindPostClusterTags(channel, container, scan)
                : [];

            List<EbmlElement> allTags = [.. scan.PreClusterTags, .. postTags];
            EbmlElement? targetTags = SelectTargetTagsElement(channel, allTags);
            byte[]? existingTagsPayload = targetTags is { } t && !t.IsUnknownSize && t.DataSize >= 0 && t.DataSize <= MaxTagsSizeBytes
                ? EbmlUtils.ReadRange(channel, t.PayloadOffset, (int)t.DataSize)
                : null;

            string? normalized = TiffExifCodec.NormalizeComment(comment);
            byte[]? updatedTagsPayload = MkvTagCodec.BuildUpdatedTagsPayload(existingTagsPayload, normalized);
            return MkvTagWriter.ApplyUpdate(channel, container, scan, targetTags, updatedTagsPayload);
        }

        private static List<EbmlElement> FindPostClusterTags(
            ISeekableBoxChannel channel,
            MkvContainer container,
            MkvPreClusterScan scan)
        {
            List<EbmlElement> found = [];
            HashSet<long> seenOffsets = [];
            long clusterStart = scan.FirstClusterOffset ?? long.MaxValue;

            foreach (long offset in scan.SeekTagsOffsets)
            {
                if (offset >= clusterStart && seenOffsets.Add(offset))
                {
                    EbmlElement? el = EbmlUtils.ReadElementHeader(channel, offset, container.SegmentEnd);
                    if (el is { } tagsEl && tagsEl.Id == IdTags && !tagsEl.IsUnknownSize)
                    {
                        found.Add(tagsEl);
                    }
                }
            }

            long? cuesTailStart = ResolveTailStartFromCues(channel, container, scan.SeekCuesOffsets);
            if (cuesTailStart.HasValue)
            {
                CollectTagsSequential(channel, cuesTailStart.Value, container.SegmentEnd, int.MaxValue, seenOffsets, found);
            }
            else if (found.Count == 0 && scan.FirstClusterOffset.HasValue)
            {
                CollectTagsSequential(channel, scan.FirstClusterOffset.Value, container.SegmentEnd, MaxClusterFallbackHops, seenOffsets, found);
            }

            return found;
        }

        private static long? ResolveTailStartFromCues(
            ISeekableBoxChannel channel,
            MkvContainer container,
            List<long> seekCuesOffsets)
        {
            foreach (long cuesOffset in seekCuesOffsets)
            {
                EbmlElement? cuesEl = EbmlUtils.ReadElementHeader(channel, cuesOffset, container.SegmentEnd);
                if (cuesEl is { } el && el.Id == IdCues && !el.IsUnknownSize)
                {
                    return el.EndOffset ?? cuesOffset;
                }
            }
            return null;
        }

        private static void CollectTagsSequential(
            ISeekableBoxChannel channel,
            long startOffset,
            long segmentEnd,
            int maxHops,
            HashSet<long> seenOffsets,
            List<EbmlElement> outList)
        {
            long offset = startOffset;
            int hops = 0;
            while (offset < segmentEnd && hops < maxHops)
            {
                EbmlElement? elOpt = EbmlUtils.ReadElementHeader(channel, offset, segmentEnd);
                if (elOpt is not { } el)
                {
                    break;
                }

                if (el.Id == IdTags && !el.IsUnknownSize && seenOffsets.Add(el.Offset))
                {
                    outList.Add(el);
                }

                if (el.EndOffset is not { } next || next <= offset)
                {
                    break;
                }
                offset = next;
                hops++;
            }
        }

        private static string? ReadCommentFromTagsElement(ISeekableBoxChannel channel, EbmlElement tagsEl)
        {
            if (tagsEl.IsUnknownSize || tagsEl.DataSize < 1 || tagsEl.DataSize > MaxTagsSizeBytes)
            {
                return null;
            }
            byte[] payload = EbmlUtils.ReadRange(channel, tagsEl.PayloadOffset, (int)tagsEl.DataSize);
            return MkvTagCodec.ExtractCommentFromTags(payload);
        }

        private static EbmlElement? SelectTargetTagsElement(ISeekableBoxChannel channel, List<EbmlElement> tagsElements)
        {
            if (tagsElements.Count == 0)
            {
                return null;
            }
            foreach (EbmlElement el in tagsElements)
            {
                if (ReadCommentFromTagsElement(channel, el) is not null)
                {
                    return el;
                }
            }
            return tagsElements[0];
        }
    }

    private static class MkvTagWriter
    {
        public static bool ApplyUpdate(
            ISeekableBoxChannel channel,
            MkvContainer container,
            MkvPreClusterScan scan,
            EbmlElement? targetTags,
            byte[]? updatedTagsPayload)
        {
            long fileSize = container.FileSize;
            if (updatedTagsPayload is null)
            {
                return ClearTags(channel, container, scan, targetTags, fileSize);
            }

            byte[] newTagsBytes = EbmlUtils.SerializeElement(IdTags, updatedTagsPayload);
            if (targetTags is { } target && TryUpdateTagsInPlace(channel, container, target, newTagsBytes, fileSize))
            {
                return true;
            }

            EbmlElement? voidSlot = null;
            foreach (EbmlElement v in scan.PreClusterVoids)
            {
                if (!v.IsUnknownSize && v.TotalSize >= newTagsBytes.Length)
                {
                    voidSlot = v;
                    break;
                }
            }

            if (voidSlot is { } slot)
            {
                WriteTagsIntoVoidSlot(channel, slot, newTagsBytes, updatedTagsPayload);
                if (targetTags is { } oldTarget && oldTarget.Offset != slot.Offset)
                {
                    EbmlVint.VoidOutElement(channel, oldTarget);
                }
                MkvSeekHeadUpdater.UpdateTagsSeekEntry(channel, container, scan.PreClusterSeekHeads, slot.Offset);
                channel.Flush();
                return true;
            }

            return AppendTagsAtEofAndCleanup(channel, container, scan, targetTags, newTagsBytes, fileSize);
        }

        private static bool ClearTags(
            ISeekableBoxChannel channel,
            MkvContainer container,
            MkvPreClusterScan scan,
            EbmlElement? targetTags,
            long fileSize)
        {
            if (targetTags is not { } target)
            {
                return true;
            }
            if (target.EndOffset is not { } tagsEnd)
            {
                return false;
            }

            long adjacentVoid = EbmlVint.CountAdjacentVoidBytes(channel, tagsEnd, container.SegmentEnd);
            long totalSpanEnd = tagsEnd + adjacentVoid;
            if (totalSpanEnd == fileSize && container.Segment.PayloadOffset <= target.Offset)
            {
                long newSegmentPayload = target.Offset - container.Segment.PayloadOffset;
                UpdateSegmentSizeIfNeeded(channel, container.Segment, newSegmentPayload);
                channel.Truncate(target.Offset);
            }
            else
            {
                EbmlVint.VoidOutElement(channel, target);
            }

            MkvSeekHeadUpdater.ClearTagsSeekEntry(channel, scan.PreClusterSeekHeads);
            channel.Flush();
            return true;
        }

        private static bool TryUpdateTagsInPlace(
            ISeekableBoxChannel channel,
            MkvContainer container,
            EbmlElement targetTags,
            byte[] newTagsBytes,
            long fileSize)
        {
            if (targetTags.EndOffset is not { } oldEnd)
            {
                return false;
            }

            long adjacentVoid = EbmlVint.CountAdjacentVoidBytes(channel, oldEnd, container.SegmentEnd);
            long available = targetTags.TotalSize + adjacentVoid;
            bool isAtEof = oldEnd + adjacentVoid == fileSize && container.SegmentEnd == fileSize;

            if (isAtEof)
            {
                long newEnd = targetTags.Offset + newTagsBytes.Length;
                long newSegmentPayload = newEnd - container.Segment.PayloadOffset;
                if (!CanResizeSegment(container.Segment, newSegmentPayload))
                {
                    return false;
                }
                channel.WriteAt(targetTags.Offset, newTagsBytes);
                if (newEnd < fileSize)
                {
                    channel.Truncate(newEnd);
                }
                UpdateSegmentSizeIfNeeded(channel, container.Segment, newSegmentPayload);
                channel.Flush();
                return true;
            }

            if (available < newTagsBytes.Length)
            {
                return false;
            }

            WriteWithVoidRemainder(channel, targetTags.Offset, available, newTagsBytes);
            channel.Flush();
            return true;
        }

        private static void WriteTagsIntoVoidSlot(
            ISeekableBoxChannel channel,
            EbmlElement voidSlot,
            byte[] newTagsBytes,
            byte[] tagsPayload)
        {
            long diff = voidSlot.TotalSize - newTagsBytes.Length;
            byte[] finalTagsBytes = diff == 1L
                ? EbmlVint.SerializeElementWithSizeWidth(IdTags, tagsPayload, EbmlVint.MinimalVintWidth(tagsPayload.Length) + 1)
                    ?? throw new InvalidOperationException("Cannot pad Tags VINT width.")
                : newTagsBytes;

            WriteWithVoidRemainder(channel, voidSlot.Offset, voidSlot.TotalSize, finalTagsBytes);
        }

        private static void WriteWithVoidRemainder(
            ISeekableBoxChannel channel,
            long offset,
            long totalSpace,
            byte[] elementBytes)
        {
            byte[] bytesToWrite = elementBytes;
            long diff = totalSpace - bytesToWrite.Length;
            if (diff == 1L)
            {
                bytesToWrite = EbmlVint.WidenElementSizeVint(bytesToWrite)
                    ?? throw new InvalidOperationException("Cannot absorb 1-byte gap.");
                diff = totalSpace - bytesToWrite.Length;
            }

            channel.WriteAt(offset, bytesToWrite);
            if (diff >= MinVoidElementSize)
            {
                channel.WriteAt(offset + bytesToWrite.Length, EbmlVint.BuildVoidElement(diff));
            }
        }

        private static bool AppendTagsAtEofAndCleanup(
            ISeekableBoxChannel channel,
            MkvContainer container,
            MkvPreClusterScan scan,
            EbmlElement? targetTags,
            byte[] newTagsBytes,
            long fileSize)
        {
            long appendOffset = fileSize;
            long newEnd = appendOffset + newTagsBytes.Length;
            long newSegmentPayload = newEnd - container.Segment.PayloadOffset;
            if (!CanResizeSegment(container.Segment, newSegmentPayload))
            {
                return false;
            }

            channel.WriteAt(appendOffset, newTagsBytes);
            channel.Flush();

            UpdateSegmentSizeIfNeeded(channel, container.Segment, newSegmentPayload);
            channel.Flush();

            if (targetTags is { } oldTarget)
            {
                EbmlVint.VoidOutElement(channel, oldTarget);
                channel.Flush();
            }

            MkvSeekHeadUpdater.UpdateTagsSeekEntry(channel, container, scan.PreClusterSeekHeads, appendOffset);
            channel.Flush();
            return true;
        }

        private static bool CanResizeSegment(EbmlElement segment, long newPayloadSize)
        {
            if (segment.IsUnknownSize)
            {
                return true;
            }
            int width = (int)segment.HeaderSize - SegmentVintHeaderBase;
            return width is >= 1 and <= MaxVintWidth && EbmlVint.FitsVintWidth(newPayloadSize, width);
        }

        private static void UpdateSegmentSizeIfNeeded(ISeekableBoxChannel channel, EbmlElement segment, long newPayloadSize)
        {
            if (segment.IsUnknownSize)
            {
                return;
            }
            int width = (int)segment.HeaderSize - SegmentVintHeaderBase;
            byte[] sizeBytes = EbmlVint.EncodeVintWithWidth(newPayloadSize, width);
            channel.WriteAt(segment.Offset + SegmentVintHeaderBase, sizeBytes);
        }
    }

    private static class MkvSegmentScanner
    {
        private const int MaxScanSeekHead = 256 * 1024;

        public static MkvPreClusterScan ScanPreClusterAndSeek(ISeekableBoxChannel channel, MkvContainer container)
        {
            MkvPreClusterScan state = new();
            long offset = container.Segment.PayloadOffset;
            while (offset < container.SegmentEnd)
            {
                EbmlElement? elOpt = EbmlUtils.ReadElementHeader(channel, offset, container.SegmentEnd);
                if (elOpt is not { } el)
                {
                    break;
                }
                if (el.Id == IdCluster)
                {
                    state.FirstClusterOffset = el.Offset;
                    break;
                }

                RecordPreClusterElement(channel, container.Segment.PayloadOffset, el, state);
                if (el.EndOffset is not { } next || next <= offset)
                {
                    break;
                }
                offset = next;
            }
            return state;
        }

        private static void RecordPreClusterElement(
            ISeekableBoxChannel channel,
            long segmentPayloadOffset,
            EbmlElement el,
            MkvPreClusterScan state)
        {
            switch (el.Id)
            {
                case IdSeekHead:
                    state.PreClusterSeekHeads.Add(el);
                    CollectSeekEntries(channel, segmentPayloadOffset, el, state.SeekTagsOffsets, state.SeekCuesOffsets);
                    break;
                case IdVoid when !el.IsUnknownSize:
                    state.PreClusterVoids.Add(el);
                    break;
                case IdTags when !el.IsUnknownSize:
                    state.PreClusterTags.Add(el);
                    break;
            }
        }

        private static void CollectSeekEntries(
            ISeekableBoxChannel channel,
            long segmentPayloadOffset,
            EbmlElement seekHead,
            List<long> seekTagsOffsets,
            List<long> seekCuesOffsets)
        {
            if (seekHead.IsUnknownSize || seekHead.DataSize < 1 || seekHead.DataSize > MaxScanSeekHead)
            {
                return;
            }

            byte[] payload = EbmlUtils.ReadRange(channel, seekHead.PayloadOffset, (int)seekHead.DataSize);
            List<EbmlElement>? children = EbmlUtils.ParseElements(payload, 0, payload.Length);
            if (children is null)
            {
                return;
            }

            foreach (EbmlElement child in children)
            {
                if (child.Id == IdSeek && !child.IsUnknownSize)
                {
                    (long TargetId, long Position)? pair = ParseSeekEntry(payload, child);
                    if (pair is { } p)
                    {
                        if (p.TargetId == IdTags)
                        {
                            seekTagsOffsets.Add(segmentPayloadOffset + p.Position);
                        }
                        else if (p.TargetId == IdCues)
                        {
                            seekCuesOffsets.Add(segmentPayloadOffset + p.Position);
                        }
                    }
                }
            }
        }

        private static (long TargetId, long Position)? ParseSeekEntry(byte[] payload, EbmlElement seekEl)
        {
            List<EbmlElement>? seekChildren = EbmlUtils.ParseElements(payload, (int)seekEl.PayloadOffset, (int)seekEl.EndOffset!.Value);
            if (seekChildren is null)
            {
                return null;
            }

            long? targetId = null;
            long? position = null;
            foreach (EbmlElement entry in seekChildren)
            {
                if (entry.Id == IdSeekId && !entry.IsUnknownSize && entry.DataSize is >= 1 and <= 4)
                {
                    targetId = EbmlUtils.ReadUint(payload, entry);
                }
                else if (entry.Id == IdSeekPosition)
                {
                    position = EbmlUtils.ReadUint(payload, entry);
                }
            }

            return targetId.HasValue && position.HasValue ? (targetId.Value, position.Value) : null;
        }
    }

    private static class MkvSeekHeadUpdater
    {
        private const int MaxSeekHead = 256 * 1024;

        public static void UpdateTagsSeekEntry(
            ISeekableBoxChannel channel,
            MkvContainer container,
            List<EbmlElement> seekHeads,
            long newTagsOffset)
        {
            long relativePos = newTagsOffset - container.Segment.PayloadOffset;
            if (relativePos < 0L)
            {
                return;
            }

            byte[] newPosBytes = EbmlUtils.EncodeUint(relativePos);
            foreach (EbmlElement seekHead in seekHeads)
            {
                if (seekHead.IsUnknownSize || seekHead.DataSize < 1 || seekHead.DataSize > MaxSeekHead)
                {
                    continue;
                }

                byte[] payload = EbmlUtils.ReadRange(channel, seekHead.PayloadOffset, (int)seekHead.DataSize);
                foreach (EbmlElement posEntry in FindTagsSeekOffsetsInPayload(payload))
                {
                    int posDataLen = (int)posEntry.DataSize;
                    if (newPosBytes.Length <= posDataLen)
                    {
                        byte[] padded = new byte[posDataLen];
                        Array.Copy(newPosBytes, 0, padded, posDataLen - newPosBytes.Length, newPosBytes.Length);
                        channel.WriteAt(seekHead.PayloadOffset + posEntry.PayloadOffset, padded);
                    }
                    else
                    {
                        VoidSeekEntryInPayload(channel, seekHead, payload, posEntry.Offset);
                    }
                }
            }
        }

        public static void ClearTagsSeekEntry(ISeekableBoxChannel channel, List<EbmlElement> seekHeads)
        {
            foreach (EbmlElement seekHead in seekHeads)
            {
                if (seekHead.IsUnknownSize || seekHead.DataSize < 1 || seekHead.DataSize > MaxSeekHead)
                {
                    continue;
                }

                byte[] payload = EbmlUtils.ReadRange(channel, seekHead.PayloadOffset, (int)seekHead.DataSize);
                foreach (EbmlElement posEntry in FindTagsSeekOffsetsInPayload(payload))
                {
                    VoidSeekEntryInPayload(channel, seekHead, payload, posEntry.Offset);
                }
            }
        }

        private static List<EbmlElement> FindTagsSeekOffsetsInPayload(byte[] payload)
        {
            List<EbmlElement>? children = EbmlUtils.ParseElements(payload, 0, payload.Length);
            if (children is null)
            {
                return [];
            }

            List<EbmlElement> matches = [];
            foreach (EbmlElement child in children)
            {
                if (child.Id == IdSeek && !child.IsUnknownSize)
                {
                    EbmlElement? posEl = ExtractTagsPosIfMatch(payload, child);
                    if (posEl is { } el)
                    {
                        matches.Add(el);
                    }
                }
            }
            return matches;
        }

        private static EbmlElement? ExtractTagsPosIfMatch(byte[] payload, EbmlElement seekEl)
        {
            List<EbmlElement>? seekChildren = EbmlUtils.ParseElements(payload, (int)seekEl.PayloadOffset, (int)seekEl.EndOffset!.Value);
            if (seekChildren is null)
            {
                return null;
            }

            EbmlElement? idEl = null;
            EbmlElement? posEl = null;
            foreach (EbmlElement c in seekChildren)
            {
                if (c.Id == IdSeekId && idEl is null) idEl = c;
                if (c.Id == IdSeekPosition && !c.IsUnknownSize && posEl is null) posEl = c;
            }

            if (idEl is { } id && posEl is { } pos && EbmlUtils.ReadUint(payload, id) == IdTags)
            {
                return pos;
            }
            return null;
        }

        private static void VoidSeekEntryInPayload(
            ISeekableBoxChannel channel,
            EbmlElement seekHead,
            byte[] payload,
            long posEntryOffsetInPayload)
        {
            List<EbmlElement>? children = EbmlUtils.ParseElements(payload, 0, payload.Length);
            if (children is null)
            {
                return;
            }

            EbmlElement? parentSeek = null;
            foreach (EbmlElement child in children)
            {
                if (!child.IsUnknownSize && posEntryOffsetInPayload >= child.Offset && posEntryOffsetInPayload < child.EndOffset!.Value)
                {
                    parentSeek = child;
                    break;
                }
            }

            if (parentSeek is not { } p || p.TotalSize < MinVoidElementSize)
            {
                return;
            }

            byte[] voidHeader = EbmlVint.BuildVoidHeaderForTotalSize(p.TotalSize);
            channel.WriteAt(seekHead.PayloadOffset + p.Offset, voidHeader);
            int rest = Math.Max(0, (int)p.HeaderSize - voidHeader.Length);
            if (rest > 0)
            {
                channel.WriteAt(seekHead.PayloadOffset + p.Offset + voidHeader.Length, new byte[rest]);
            }
        }
    }

    private static class MkvTagCodec
    {
        private const long SegmentTargetTypeValue = 50L;
        private const string CommentKey = "COMMENT";
        private const string DescriptionKey = "DESCRIPTION";

        private readonly record struct ParsedSimpleTag(string Name, string? Value, byte[] RawElementBytes);
        private sealed record ParsedTag(
            bool IsSegmentGlobal,
            byte[]? TargetsBytes,
            List<byte[]> OtherChildBytes,
            List<ParsedSimpleTag> SimpleTags,
            byte[] RawTagBytes);

        public static string? ExtractDocType(byte[] ebmlPayload)
        {
            List<EbmlElement>? elements = EbmlUtils.ParseElements(ebmlPayload, 0, ebmlPayload.Length);
            if (elements is null)
            {
                return null;
            }
            foreach (EbmlElement el in elements)
            {
                if (el.Id == IdDocType && !el.IsUnknownSize)
                {
                    return EbmlUtils.ReadUtf8(ebmlPayload, el).TrimEnd('\0');
                }
            }
            return null;
        }

        public static string? ExtractCommentFromTags(byte[] tagsPayload)
        {
            List<EbmlElement>? tagElements = EbmlUtils.ParseElements(tagsPayload, 0, tagsPayload.Length);
            if (tagElements is null)
            {
                return null;
            }

            string? descriptionFallback = null;
            foreach (EbmlElement tagEl in tagElements)
            {
                if (tagEl.Id != IdTag || tagEl.IsUnknownSize)
                {
                    continue;
                }
                (string? comment, string? description) = ExtractFromSingleTag(tagsPayload, tagEl);
                if (comment is not null)
                {
                    return comment;
                }
                if (descriptionFallback is null && description is not null)
                {
                    descriptionFallback = description;
                }
            }

            return descriptionFallback;
        }

        private static (string? Comment, string? Description) ExtractFromSingleTag(byte[] tagsPayload, EbmlElement tagEl)
        {
            ParsedTag? parsed = ParseTagElement(tagsPayload, tagEl);
            if (parsed is null || !parsed.IsSegmentGlobal)
            {
                return (null, null);
            }

            string? description = null;
            foreach (ParsedSimpleTag st in parsed.SimpleTags)
            {
                if (!string.IsNullOrWhiteSpace(st.Value))
                {
                    if (st.Name.Equals(CommentKey, StringComparison.OrdinalIgnoreCase))
                    {
                        return (st.Value, description);
                    }
                    if (description is null && st.Name.Equals(DescriptionKey, StringComparison.OrdinalIgnoreCase))
                    {
                        description = st.Value;
                    }
                }
            }

            return (null, description);
        }

        public static byte[]? BuildUpdatedTagsPayload(byte[]? existingTagsPayload, string? comment)
        {
            List<ParsedTag> existingTags = ParseExistingTags(existingTagsPayload);
            using MemoryStream ms = new();
            bool handledGlobal = false;

            foreach (ParsedTag tag in existingTags)
            {
                if (!tag.IsSegmentGlobal)
                {
                    ms.Write(tag.RawTagBytes);
                }
                else
                {
                    string? commentForTag = !handledGlobal ? comment : null;
                    handledGlobal = true;
                    byte[]? rebuilt = RebuildGlobalTag(tag, commentForTag, stripDescription: comment is null);
                    if (rebuilt is not null)
                    {
                        ms.Write(rebuilt);
                    }
                }
            }

            if (!handledGlobal && comment is not null)
            {
                ms.Write(BuildFreshGlobalTag(comment));
            }

            byte[] bytes = ms.ToArray();
            return bytes.Length == 0 ? null : bytes;
        }

        private static List<ParsedTag> ParseExistingTags(byte[]? existingTagsPayload)
        {
            if (existingTagsPayload is null)
            {
                return [];
            }

            List<EbmlElement>? elements = EbmlUtils.ParseElements(existingTagsPayload, 0, existingTagsPayload.Length);
            if (elements is null)
            {
                return [];
            }

            List<ParsedTag> result = [];
            foreach (EbmlElement el in elements)
            {
                if (el.Id == IdTag && !el.IsUnknownSize)
                {
                    ParsedTag? parsed = ParseTagElement(existingTagsPayload, el);
                    if (parsed is not null)
                    {
                        result.Add(parsed);
                    }
                }
            }
            return result;
        }

        private static ParsedTag? ParseTagElement(byte[] data, EbmlElement tagEl)
        {
            int start = (int)tagEl.PayloadOffset;
            int end = (int)tagEl.EndOffset!.Value;
            List<EbmlElement>? children = EbmlUtils.ParseElements(data, start, end);
            if (children is null)
            {
                return null;
            }

            byte[]? targetsBytes = null;
            bool isGlobal = true;
            List<ParsedSimpleTag> simpleTags = [];
            List<byte[]> others = [];

            foreach (EbmlElement child in children)
            {
                if (child.IsUnknownSize)
                {
                    continue;
                }
                byte[] childBytes = data[(int)child.Offset..(int)child.EndOffset!.Value];
                switch (child.Id)
                {
                    case IdTargets:
                        targetsBytes = data[(int)child.PayloadOffset..(int)child.EndOffset!.Value];
                        isGlobal = IsGlobalTargets(data, child);
                        break;
                    case IdSimpleTag:
                        ParsedSimpleTag? st = ParseSimpleTag(data, child, childBytes);
                        if (st is { } parsedSt)
                        {
                            simpleTags.Add(parsedSt);
                        }
                        break;
                    default:
                        others.Add(childBytes);
                        break;
                }
            }

            byte[] rawBytes = data[(int)tagEl.Offset..end];
            return new ParsedTag(isGlobal, targetsBytes, others, simpleTags, rawBytes);
        }

        private static bool IsGlobalTargets(byte[] data, EbmlElement targetsEl)
        {
            List<EbmlElement>? children = EbmlUtils.ParseElements(data, (int)targetsEl.PayloadOffset, (int)targetsEl.EndOffset!.Value);
            if (children is null)
            {
                return true;
            }

            foreach (EbmlElement child in children)
            {
                switch (child.Id)
                {
                    case IdTagTrackUid:
                    case IdTagEditionUid:
                    case IdTagChapterUid:
                    case IdTagAttachmentUid:
                        return false;
                    case IdTargetTypeValue:
                        long? value = EbmlUtils.ReadUint(data, child);
                        if (value.HasValue && value.Value != SegmentTargetTypeValue)
                        {
                            return false;
                        }
                        break;
                }
            }
            return true;
        }

        private static ParsedSimpleTag? ParseSimpleTag(byte[] data, EbmlElement simpleEl, byte[] rawBytes)
        {
            List<EbmlElement>? children = EbmlUtils.ParseElements(data, (int)simpleEl.PayloadOffset, (int)simpleEl.EndOffset!.Value);
            if (children is null)
            {
                return null;
            }

            string? name = null;
            string? value = null;
            foreach (EbmlElement child in children)
            {
                if (child.IsUnknownSize)
                {
                    continue;
                }
                if (child.Id == IdTagName)
                {
                    name = EbmlUtils.ReadUtf8(data, child).TrimEnd('\0');
                }
                else if (child.Id == IdTagString)
                {
                    value = EbmlUtils.ReadUtf8(data, child);
                }
            }

            return name is null ? null : new ParsedSimpleTag(name, value, rawBytes);
        }

        private static byte[]? RebuildGlobalTag(ParsedTag tag, string? comment, bool stripDescription)
        {
            List<ParsedSimpleTag> keptSimpleTags = tag.SimpleTags
                .Where(st => !st.Name.Equals(CommentKey, StringComparison.OrdinalIgnoreCase) &&
                             !(stripDescription && st.Name.Equals(DescriptionKey, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (keptSimpleTags.Count == 0 && comment is null && tag.OtherChildBytes.Count == 0)
            {
                return null;
            }

            using MemoryStream payload = new();
            payload.Write(EbmlUtils.SerializeElement(IdTargets, tag.TargetsBytes ?? []));
            foreach (byte[] other in tag.OtherChildBytes)
            {
                payload.Write(other);
            }
            foreach (ParsedSimpleTag st in keptSimpleTags)
            {
                payload.Write(st.RawElementBytes);
            }
            if (comment is not null)
            {
                payload.Write(BuildCommentSimpleTag(CommentKey, comment));
            }
            return EbmlUtils.SerializeElement(IdTag, payload.ToArray());
        }

        private static byte[] BuildFreshGlobalTag(string comment)
        {
            byte[] targetsPayload = EbmlUtils.SerializeElement(IdTargetTypeValue, EbmlUtils.EncodeUint(SegmentTargetTypeValue));
            using MemoryStream payload = new();
            payload.Write(EbmlUtils.SerializeElement(IdTargets, targetsPayload));
            payload.Write(BuildCommentSimpleTag(CommentKey, comment));
            return EbmlUtils.SerializeElement(IdTag, payload.ToArray());
        }

        private static byte[] BuildCommentSimpleTag(string key, string comment)
        {
            using MemoryStream payload = new();
            payload.Write(EbmlUtils.SerializeElement(IdTagName, Encoding.UTF8.GetBytes(key)));
            payload.Write(EbmlUtils.SerializeElement(IdTagString, Encoding.UTF8.GetBytes(comment)));
            return EbmlUtils.SerializeElement(IdSimpleTag, payload.ToArray());
        }
    }

    internal static class EbmlUtils
    {
        private const long UnknownDataSize = -1L;
        private const int MaxElementIdWidth = 4;

        public static EbmlElement? ReadElementHeader(ISeekableBoxChannel channel, long offset, long limit)
        {
            if (offset < 0L || offset >= limit)
            {
                return null;
            }
            int probeLen = (int)Math.Min(12L, limit - offset);
            byte[] buf = new byte[probeLen];
            int read = channel.ReadAt(offset, buf);
            if (read < 2)
            {
                return null;
            }
            return ParseElementHeaderFromBytes(buf, 0, read, offset);
        }

        public static List<EbmlElement>? ParseElements(byte[] data, int start, int end)
        {
            List<EbmlElement> elements = [];
            int pos = start;
            while (pos < end)
            {
                EbmlElement? elOpt = ParseElementHeaderFromBytes(data, pos, end, pos);
                if (elOpt is not { } el || el.IsUnknownSize || el.EndOffset is not { } endOff)
                {
                    return null;
                }
                int next = (int)endOff;
                if (next > end || next <= pos)
                {
                    return null;
                }
                elements.Add(el);
                pos = next;
            }
            return elements;
        }

        internal static EbmlElement? ParseElementHeaderFromBytes(byte[] data, int pos, int end, long baseOffset)
        {
            if (pos >= end)
            {
                return null;
            }
            (long Id, int Width)? idPair = ReadVint(data, pos, end, MaxElementIdWidth, maskLeadingBit: false);
            if (idPair is null)
            {
                return null;
            }
            (long Size, int Width)? sizePair = ReadVint(data, pos + idPair.Value.Width, end, MaxVintWidth, maskLeadingBit: true);
            if (sizePair is null)
            {
                return null;
            }

            long headerSize = idPair.Value.Width + sizePair.Value.Width;
            return new EbmlElement(baseOffset, idPair.Value.Id, headerSize, sizePair.Value.Size);
        }

        private static (long Value, int Width)? ReadVint(byte[] data, int pos, int end, int maxWidth, bool maskLeadingBit)
        {
            if (pos >= end)
            {
                return null;
            }
            int first = data[pos];
            if (first == 0)
            {
                return null;
            }

            int leadingZeros = BitOperations.LeadingZeroCount((uint)first) - 24;
            int width = leadingZeros + 1;
            if (width < 1 || width > maxWidth || pos + width > end)
            {
                return null;
            }

            long value = maskLeadingBit ? first & ((1 << (8 - width)) - 1) : first;
            for (int i = 1; i < width; i++)
            {
                value = (value << 8) | data[pos + i];
            }

            if (maskLeadingBit)
            {
                long unknownSentinel = (1L << (7 * width)) - 1L;
                if (value == unknownSentinel)
                {
                    return (UnknownDataSize, width);
                }
            }

            return (value, width);
        }

        public static byte[] ReadRange(ISeekableBoxChannel channel, long offset, int length)
        {
            byte[] buf = new byte[length];
            channel.ReadAt(offset, buf);
            return buf;
        }

        public static long? ReadUint(byte[] data, EbmlElement el)
        {
            if (el.IsUnknownSize || el.DataSize < 1 || el.DataSize > 8)
            {
                return null;
            }
            int start = (int)el.PayloadOffset;
            int end = start + (int)el.DataSize;
            if (end > data.Length)
            {
                return null;
            }

            long value = 0L;
            for (int i = start; i < end; i++)
            {
                value = (value << 8) | data[i];
            }
            return value;
        }

        public static string ReadUtf8(byte[] data, EbmlElement el)
        {
            int start = (int)el.PayloadOffset;
            int length = (int)el.DataSize;
            return Encoding.UTF8.GetString(data, start, length);
        }

        public static byte[] EncodeUint(long value)
        {
            if (value == 0L)
            {
                return [0];
            }
            List<byte> bytes = new(8);
            ulong v = (ulong)value;
            while (v != 0UL)
            {
                bytes.Add((byte)(v & 0xFFUL));
                v >>= 8;
            }
            bytes.Reverse();
            return [.. bytes];
        }

        public static byte[] EncodeId(long id)
        {
            int width = ((ulong)id >> 24) != 0 ? 4
                : ((ulong)id >> 16) != 0 ? 3
                : ((ulong)id >> 8) != 0 ? 2
                : 1;

            byte[] result = new byte[width];
            for (int idx = 0; idx < width; idx++)
            {
                result[idx] = (byte)(((ulong)id >> ((width - 1 - idx) * 8)) & 0xFFUL);
            }
            return result;
        }

        public static byte[] SerializeElement(long id, byte[] payload) =>
            EbmlVint.SerializeElementWithSizeWidth(id, payload, EbmlVint.MinimalVintWidth(payload.Length))!;
    }

    internal static class EbmlVint
    {
        public static int MinimalVintWidth(long value)
        {
            for (int width = 1; width <= MaxVintWidth; width++)
            {
                if (FitsVintWidth(value, width))
                {
                    return width;
                }
            }
            throw new InvalidOperationException($"Value too large for EBML VINT: {value}");
        }

        public static bool FitsVintWidth(long value, int width)
        {
            if (value < 0L || width < 1 || width > MaxVintWidth)
            {
                return false;
            }
            long maxVal = (1L << (7 * width)) - 2L;
            return value <= maxVal;
        }

        public static byte[] EncodeVintWithWidth(long value, int width)
        {
            if (!FitsVintWidth(value, width))
            {
                throw new ArgumentException($"Value {value} does not fit in VINT width {width}.");
            }
            byte[] bytes = new byte[width];
            ulong v = (ulong)value;
            for (int i = width - 1; i >= 0; i--)
            {
                bytes[i] = (byte)(v & 0xFFUL);
                v >>= 8;
            }
            bytes[0] = (byte)(bytes[0] | (1 << (8 - width)));
            return bytes;
        }

        public static byte[]? SerializeElementWithSizeWidth(long id, byte[] payload, int sizeWidth)
        {
            if (sizeWidth > MaxVintWidth || !FitsVintWidth(payload.Length, sizeWidth))
            {
                return null;
            }
            byte[] idBytes = EbmlUtils.EncodeId(id);
            byte[] sizeBytes = EncodeVintWithWidth(payload.Length, sizeWidth);
            byte[] output = new byte[idBytes.Length + sizeBytes.Length + payload.Length];
            idBytes.CopyTo(output, 0);
            sizeBytes.CopyTo(output, idBytes.Length);
            payload.CopyTo(output, idBytes.Length + sizeBytes.Length);
            return output;
        }

        public static byte[]? WidenElementSizeVint(byte[] elementBytes)
        {
            EbmlElement? headerOpt = EbmlUtils.ParseElementHeaderFromBytes(elementBytes, 0, elementBytes.Length, 0L);
            if (headerOpt is not { } header || header.IsUnknownSize)
            {
                return null;
            }
            int idLen = EbmlUtils.EncodeId(header.Id).Length;
            int oldSizeWidth = (int)header.HeaderSize - idLen;
            byte[] payload = elementBytes[(int)header.HeaderSize..];
            return SerializeElementWithSizeWidth(header.Id, payload, oldSizeWidth + 1);
        }

        public static byte[] BuildVoidElement(long totalSize)
        {
            byte[] header = BuildVoidHeaderForTotalSize(totalSize);
            byte[] output = new byte[totalSize];
            header.CopyTo(output, 0);
            return output;
        }

        public static byte[] BuildVoidHeaderForTotalSize(long totalSize)
        {
            if (totalSize < MinVoidElementSize)
            {
                throw new ArgumentException("Void element requires at least 2 bytes.", nameof(totalSize));
            }
            for (int width = 1; width <= MaxVintWidth; width++)
            {
                long payloadSize = totalSize - (1 + width);
                if (payloadSize >= 0L && FitsVintWidth(payloadSize, width))
                {
                    byte[] idBytes = EbmlUtils.EncodeId(IdVoid);
                    byte[] sizeBytes = EncodeVintWithWidth(payloadSize, width);
                    byte[] result = new byte[idBytes.Length + sizeBytes.Length];
                    idBytes.CopyTo(result, 0);
                    sizeBytes.CopyTo(result, idBytes.Length);
                    return result;
                }
            }
            throw new ArgumentOutOfRangeException(nameof(totalSize), $"Total Void size out of EBML range: {totalSize}");
        }

        public static long CountAdjacentVoidBytes(ISeekableBoxChannel channel, long startOffset, long limit)
        {
            long total = 0L;
            long offset = startOffset;
            while (offset < limit)
            {
                EbmlElement? elOpt = EbmlUtils.ReadElementHeader(channel, offset, limit);
                if (elOpt is not { } el || el.Id != IdVoid || el.EndOffset is not { } voidEnd)
                {
                    break;
                }
                total += el.TotalSize;
                offset = voidEnd;
            }
            return total;
        }

        public static void VoidOutElement(ISeekableBoxChannel channel, EbmlElement element)
        {
            if (element.IsUnknownSize || element.TotalSize < MinVoidElementSize)
            {
                return;
            }
            byte[] voidHeader = BuildVoidHeaderForTotalSize(element.TotalSize);
            channel.WriteAt(element.Offset, voidHeader);
            long wipeLength = element.TotalSize <= MaxTagsSizeBytes
                ? element.TotalSize - voidHeader.Length
                : Math.Max(0L, element.HeaderSize - voidHeader.Length);

            if (wipeLength > 0L)
            {
                byte[] zeros = new byte[(int)Math.Min(wipeLength, 8192L)];
                long written = 0L;
                while (written < wipeLength)
                {
                    int chunk = (int)Math.Min(zeros.Length, wipeLength - written);
                    channel.WriteAt(element.Offset + voidHeader.Length + written, zeros.AsSpan(0, chunk));
                    written += chunk;
                }
            }
        }
    }
}
