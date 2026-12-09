using System.Text;
using MediaCommentEditor.Core.Metadata;
using Xunit;
using EbmlUtils = MediaCommentEditor.Core.Metadata.MkvMetadataCodec.EbmlUtils;
using EbmlVint = MediaCommentEditor.Core.Metadata.MkvMetadataCodec.EbmlVint;

namespace MediaCommentEditor.Core.Tests;

public sealed class MkvMetadataCodecTests
{
    [Fact]
    public void AppendReadUpdateClear_PreservesClustersAndCues()
    {
        byte[] clusterPayload = new byte[1024];
        for (int i = 0; i < clusterPayload.Length; i++) clusterPayload[i] = (byte)(i % 251);
        byte[] cuesPayload = [0x01, 0x02, 0x03, 0x04];

        byte[] initial = BuildMkvFile("matroska", includeSeekHead: true, [], clusterPayload, cuesPayload);
        MemoryBoxChannel ch = new(initial);

        Assert.True(MkvMetadataCodec.IsMatroska(ch));
        Assert.Null(MkvMetadataCodec.ReadComment(ch));

        int clusterIndex = IndexOfBytes(initial, clusterPayload);
        int cuesIndex = IndexOfBytes(initial, cuesPayload);
        Assert.True(clusterIndex > 0);
        Assert.True(cuesIndex > clusterIndex);

        Assert.True(MkvMetadataCodec.WriteComment(ch, "First note"));
        Assert.Equal("First note", MkvMetadataCodec.ReadComment(ch));

        const string utf8 = "Updated note — UTF-8: Привет / 日本語 / 🎬\nLine 2";
        Assert.True(MkvMetadataCodec.WriteComment(ch, utf8));
        Assert.Equal(utf8, MkvMetadataCodec.ReadComment(ch));

        Assert.True(MkvMetadataCodec.WriteComment(ch, null));
        Assert.Null(MkvMetadataCodec.ReadComment(ch));

        byte[] afterClear = ch.ToArray();
        Assert.Equal(clusterIndex, IndexOfBytes(afterClear, clusterPayload));
        Assert.Equal(cuesIndex, IndexOfBytes(afterClear, cuesPayload));
    }

    [Fact]
    public void PreClusterVoidReusedWithoutMovingClusters_IncludingOneByteGapWidening()
    {
        byte[] clusterPayload = new byte[512];
        for (int i = 0; i < clusterPayload.Length; i++) clusterPayload[i] = (byte)(i * 3);

        string noteText = new('A', 40);
        byte[] segmentTargets = EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdTargets,
            EbmlUtils.SerializeElement(MkvMetadataCodec.IdTargetTypeValue, EbmlUtils.EncodeUint(50L)));
        byte[] expectedTagsBytes = EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdTags,
            EbmlUtils.SerializeElement(MkvMetadataCodec.IdTag, [.. segmentTargets, .. BuildSimpleTag("COMMENT", noteText)]));

        long voidTotalSize = expectedTagsBytes.Length + 1L;
        byte[] voidElement = EbmlVint.BuildVoidElement(voidTotalSize);
        Assert.Equal((int)voidTotalSize, voidElement.Length);

        byte[] initial = BuildMkvFile("matroska", includeSeekHead: true, [voidElement], clusterPayload, [0x11, 0x22, 0x33]);
        MemoryBoxChannel ch = new(initial);

        long sizeBefore = ch.Size;
        int clusterOffsetBefore = IndexOfBytes(initial, clusterPayload);

        Assert.True(MkvMetadataCodec.WriteComment(ch, noteText));
        Assert.Equal(sizeBefore, ch.Size);
        Assert.Equal(clusterOffsetBefore, IndexOfBytes(ch.ToArray(), clusterPayload));
        Assert.Equal(noteText, MkvMetadataCodec.ReadComment(ch));

        Assert.True(MkvMetadataCodec.WriteComment(ch, "Short"));
        Assert.Equal(sizeBefore, ch.Size);
        Assert.Equal(clusterOffsetBefore, IndexOfBytes(ch.ToArray(), clusterPayload));
        Assert.Equal("Short", MkvMetadataCodec.ReadComment(ch));
    }

    [Fact]
    public void PreClusterTagsOverflow_RelocatesToEofAndVoidsOldTags()
    {
        byte[] clusterPayload = new byte[768];
        for (int i = 0; i < clusterPayload.Length; i++) clusterPayload[i] = (byte)(i * 7);
        byte[] smallTags = BuildTagsElement(BuildSimpleTag("COMMENT", "Hi"));

        byte[] initial = BuildMkvFile("matroska", includeSeekHead: true, [smallTags], clusterPayload, null);
        MemoryBoxChannel ch = new(initial);

        int clusterOffsetBefore = IndexOfBytes(initial, clusterPayload);
        Assert.Equal("Hi", MkvMetadataCodec.ReadComment(ch));

        string longNote = string.Concat(Enumerable.Repeat("Long comment that overflows the pre-Cluster Tags slot. ", 5)).TrimEnd();
        Assert.True(MkvMetadataCodec.WriteComment(ch, longNote));
        Assert.Equal(longNote, MkvMetadataCodec.ReadComment(ch));
        Assert.Equal(clusterOffsetBefore, IndexOfBytes(ch.ToArray(), clusterPayload));

        Assert.True(MkvMetadataCodec.WriteComment(ch, "   "));
        Assert.Null(MkvMetadataCodec.ReadComment(ch));
        Assert.Equal(clusterOffsetBefore, IndexOfBytes(ch.ToArray(), clusterPayload));
    }

    [Fact]
    public void PreservesTrackAndOtherSegmentTags_AndReadsDescriptionFallback()
    {
        byte[] trackTargets = EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdTargets,
            EbmlUtils.SerializeElement(MkvMetadataCodec.IdTagTrackUid, EbmlUtils.EncodeUint(1L)));
        byte[] trackTag = EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdTag,
            [.. trackTargets, .. BuildSimpleTag("LANGUAGE", "eng")]);

        byte[] segmentTag = EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdTag,
            [.. BuildSimpleTag("TITLE", "My Video Title"), .. BuildSimpleTag("DESCRIPTION", "Legacy description")]);
        byte[] initialTags = EbmlUtils.SerializeElement(MkvMetadataCodec.IdTags, [.. trackTag, .. segmentTag]);

        byte[] clusterPayload = new byte[128];
        Array.Fill(clusterPayload, (byte)0x42);
        MemoryBoxChannel ch = new(BuildMkvFile("matroska", includeSeekHead: true, [initialTags], clusterPayload, null));

        Assert.Equal("Legacy description", MkvMetadataCodec.ReadComment(ch));

        Assert.True(MkvMetadataCodec.WriteComment(ch, "New user note"));
        Assert.Equal("New user note", MkvMetadataCodec.ReadComment(ch));

        byte[] bytesAfterWrite = ch.ToArray();
        Assert.True(IndexOfBytes(bytesAfterWrite, "My Video Title"u8.ToArray()) > 0);
        Assert.True(IndexOfBytes(bytesAfterWrite, "LANGUAGE"u8.ToArray()) > 0);
        Assert.True(IndexOfBytes(bytesAfterWrite, "eng"u8.ToArray()) > 0);

        Assert.True(MkvMetadataCodec.WriteComment(ch, null));
        Assert.Null(MkvMetadataCodec.ReadComment(ch));

        byte[] bytesAfterClear = ch.ToArray();
        Assert.True(IndexOfBytes(bytesAfterClear, "My Video Title"u8.ToArray()) > 0);
        Assert.True(IndexOfBytes(bytesAfterClear, "LANGUAGE"u8.ToArray()) > 0);
        Assert.Equal(-1, IndexOfBytes(bytesAfterClear, "Legacy description"u8.ToArray()));
    }

    [Fact]
    public void SupportsWebmAndUnknownSizeSegment()
    {
        byte[] ebmlHeader = BuildEbmlHeader("webm");
        byte[] infoElement = EbmlUtils.SerializeElement(MkvMetadataCodec.IdInfo, [0x00, 0x01]);
        byte[] tracksElement = EbmlUtils.SerializeElement(MkvMetadataCodec.IdTracks, [0x02, 0x03]);
        byte[] clusterPayload = new byte[256];
        for (int i = 0; i < clusterPayload.Length; i++) clusterPayload[i] = (byte)(i & 0xFF);
        byte[] clusterElement = EbmlUtils.SerializeElement(MkvMetadataCodec.IdCluster, clusterPayload);

        byte[] unknownSizeVint = [0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        byte[] unknownSegmentHeader = [.. EbmlUtils.EncodeId(MkvMetadataCodec.IdSegment), .. unknownSizeVint];

        MemoryBoxChannel ch = new([.. ebmlHeader, .. unknownSegmentHeader, .. infoElement, .. tracksElement, .. clusterElement]);

        Assert.True(MkvMetadataCodec.IsMatroska(ch));
        Assert.Null(MkvMetadataCodec.ReadComment(ch));
        Assert.True(MkvMetadataCodec.WriteComment(ch, "WebM caption"));
        Assert.Equal("WebM caption", MkvMetadataCodec.ReadComment(ch));
        Assert.True(MkvMetadataCodec.WriteComment(ch, ""));
        Assert.Null(MkvMetadataCodec.ReadComment(ch));
    }

    [Fact]
    public void RejectsNonMatroskaAndCorruptedInputsSafely()
    {
        byte[] garbage = [0x00, 0x01, 0x02, 0x03, 0x66, 0x74, 0x79, 0x70];
        MemoryBoxChannel invalid = new(garbage);
        Assert.False(MkvMetadataCodec.IsMatroska(invalid));
        Assert.Null(MkvMetadataCodec.ReadComment(invalid));
        Assert.False(MkvMetadataCodec.WriteComment(invalid, "Note"));
        Assert.Equal(garbage, invalid.ToArray());

        byte[] wrongEbml =
        [
            .. BuildEbmlHeader("mp42"),
            .. EbmlUtils.SerializeElement(
                MkvMetadataCodec.IdSegment,
                EbmlUtils.SerializeElement(MkvMetadataCodec.IdInfo, [0x01]))
        ];
        MemoryBoxChannel wrongDocType = new(wrongEbml);
        Assert.False(MkvMetadataCodec.IsMatroska(wrongDocType));
        Assert.Null(MkvMetadataCodec.ReadComment(wrongDocType));
        Assert.False(MkvMetadataCodec.WriteComment(wrongDocType, "Note"));
        Assert.Equal(wrongEbml, wrongDocType.ToArray());
    }

    private static byte[] BuildEbmlHeader(string docType) =>
        EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdEbml,
            EbmlUtils.SerializeElement(MkvMetadataCodec.IdDocType, Encoding.ASCII.GetBytes(docType)));

    private static byte[] BuildSimpleTag(string name, string value) =>
        EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdSimpleTag,
            [
                .. EbmlUtils.SerializeElement(MkvMetadataCodec.IdTagName, Encoding.UTF8.GetBytes(name)),
                .. EbmlUtils.SerializeElement(MkvMetadataCodec.IdTagString, Encoding.UTF8.GetBytes(value))
            ]);

    private static byte[] BuildTagsElement(params byte[][] simpleTags)
    {
        using MemoryStream ms = new();
        foreach (byte[] t in simpleTags) ms.Write(t);
        return EbmlUtils.SerializeElement(MkvMetadataCodec.IdTags, EbmlUtils.SerializeElement(MkvMetadataCodec.IdTag, ms.ToArray()));
    }

    private static byte[] BuildSeekEntry(long targetId, long position) =>
        EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdSeek,
            [
                .. EbmlUtils.SerializeElement(MkvMetadataCodec.IdSeekId, EbmlUtils.EncodeId(targetId)),
                .. EbmlUtils.SerializeElement(MkvMetadataCodec.IdSeekPosition, EbmlUtils.EncodeUint(position))
            ]);

    private static byte[] BuildMkvFile(
        string docType,
        bool includeSeekHead,
        List<byte[]> preClusterElements,
        byte[] clusterPayload,
        byte[]? cuesPayload)
    {
        byte[] infoEl = EbmlUtils.SerializeElement(MkvMetadataCodec.IdInfo, [0x01, 0x02]);
        byte[] tracksEl = EbmlUtils.SerializeElement(MkvMetadataCodec.IdTracks, [0x03, 0x04]);
        byte[] clusterEl = EbmlUtils.SerializeElement(MkvMetadataCodec.IdCluster, clusterPayload);
        byte[]? cuesEl = cuesPayload is null ? null : EbmlUtils.SerializeElement(MkvMetadataCodec.IdCues, cuesPayload);

        using MemoryStream segmentBody = new();
        if (includeSeekHead)
        {
            bool hasPreTags = preClusterElements.Any(el => el.Length > 0 && el[0] == 0x12);
            long preSize = preClusterElements.Sum(el => (long)el.Length);
            long? tagsOffsetInPre = FindPreTagsOffset(preClusterElements);
            segmentBody.Write(BuildExactSeekHead(
                infoEl.Length,
                tracksEl.Length,
                preSize,
                tagsOffsetInPre,
                clusterEl.Length,
                cuesEl is not null,
                hasPreTags));
        }

        segmentBody.Write(infoEl);
        segmentBody.Write(tracksEl);
        foreach (byte[] pre in preClusterElements) segmentBody.Write(pre);
        segmentBody.Write(clusterEl);
        if (cuesEl is not null) segmentBody.Write(cuesEl);

        byte[] segmentEl = EbmlUtils.SerializeElement(MkvMetadataCodec.IdSegment, segmentBody.ToArray());
        return [.. BuildEbmlHeader(docType), .. segmentEl];
    }

    private static long? FindPreTagsOffset(List<byte[]> preClusterElements)
    {
        long offset = 0;
        foreach (byte[] el in preClusterElements)
        {
            if (el.Length > 0 && el[0] == 0x12)
            {
                return offset;
            }
            offset += el.Length;
        }
        return null;
    }

    private static byte[] BuildExactSeekHead(
        long infoSize,
        long tracksSize,
        long preClusterSize,
        long? tagsOffsetInPre,
        long clusterSize,
        bool hasCues,
        bool includeTags)
    {
        byte[] placeholderSeek = BuildSeekHeadFor(0x10000L, 0x10000L, 0x10000L, hasCues ? 0x10000L : null, includeTags);
        long infoPos = placeholderSeek.Length;
        long tracksPos = infoPos + infoSize;
        long preStart = tracksPos + tracksSize;
        long? tagsPos = tagsOffsetInPre.HasValue ? preStart + tagsOffsetInPre.Value : null;
        long? cuesPos = hasCues ? preStart + preClusterSize + clusterSize : null;

        byte[] realSeek = BuildSeekHeadFor(infoPos, tracksPos, tagsPos ?? 0L, cuesPos, tagsPos.HasValue);
        int diff = placeholderSeek.Length - realSeek.Length;
        if (diff >= 2)
        {
            return [.. realSeek, .. EbmlVint.BuildVoidElement(diff)];
        }

        return BuildSeekHeadFor(
            infoPos - diff,
            tracksPos - diff,
            tagsPos.HasValue ? tagsPos.Value - diff : 0L,
            cuesPos.HasValue ? cuesPos.Value - diff : null,
            tagsPos.HasValue);
    }

    private static byte[] BuildSeekHeadFor(long infoPos, long tracksPos, long tagsPos, long? cuesPos, bool includeTags)
    {
        using MemoryStream entries = new();
        entries.Write(BuildSeekEntry(MkvMetadataCodec.IdInfo, infoPos));
        entries.Write(BuildSeekEntry(MkvMetadataCodec.IdTracks, tracksPos));
        if (includeTags) entries.Write(BuildSeekEntry(MkvMetadataCodec.IdTags, tagsPos));
        if (cuesPos.HasValue) entries.Write(BuildSeekEntry(MkvMetadataCodec.IdCues, cuesPos.Value));
        return EbmlUtils.SerializeElement(MkvMetadataCodec.IdSeekHead, entries.ToArray());
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0) return 0;
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                return i;
            }
        }
        return -1;
    }
}
