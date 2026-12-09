using System.Buffers.Binary;
using System.Text;
using MediaCommentEditor.Core.Metadata;
using Xunit;
using EbmlUtils = MediaCommentEditor.Core.Metadata.MkvMetadataCodec.EbmlUtils;

namespace MediaCommentEditor.Core.Tests;

public sealed class VideoDurationReaderTests
{
    [Fact]
    public void ReadDuration_ParsesMp4MvhdV0AndV1()
    {
        byte[] mvhdV0 = new byte[100];
        mvhdV0[0] = 0; // version 0
        BinaryPrimitives.WriteUInt32BigEndian(mvhdV0.AsSpan(12, 4), 1000); // timescale
        BinaryPrimitives.WriteUInt32BigEndian(mvhdV0.AsSpan(16, 4), 12500); // 12.5 s

        MemoryBoxChannel chV0 = new(BuildMp4WithMvhd(mvhdV0));
        Assert.Equal(TimeSpan.FromSeconds(12.5), VideoDurationReader.ReadDuration(chV0));

        byte[] mvhdV1 = new byte[112];
        mvhdV1[0] = 1; // version 1
        BinaryPrimitives.WriteUInt32BigEndian(mvhdV1.AsSpan(20, 4), 90000); // timescale
        BinaryPrimitives.WriteUInt64BigEndian(mvhdV1.AsSpan(24, 8), 90000UL * 3909UL); // 1:05:09

        MemoryBoxChannel chV1 = new(BuildMp4WithMvhd(mvhdV1));
        Assert.Equal(TimeSpan.FromSeconds(3909), VideoDurationReader.ReadDuration(chV1));
    }

    [Fact]
    public void ReadDuration_ParsesMkvInfoFloatAndDoubleWithTimestampScale()
    {
        byte[] durFloat = new byte[4];
        BinaryPrimitives.WriteSingleBigEndian(durFloat, 5000f); // 5000 * 1ms = 5s
        byte[] infoFloat = EbmlUtils.SerializeElement(MkvMetadataCodec.IdInfo, EbmlUtils.SerializeElement(0x4489L, durFloat));
        MemoryBoxChannel chFloat = new(BuildMkvWithInfo(infoFloat));
        Assert.Equal(TimeSpan.FromSeconds(5.0), VideoDurationReader.ReadDuration(chFloat));

        byte[] durDouble = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(durDouble, 100.0);
        byte[] scale = EbmlUtils.SerializeElement(0x2AD7B1L, EbmlUtils.EncodeUint(500_000L)); // 0.5ms per tick => 50ms total
        byte[] infoDouble = EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdInfo,
            [.. scale, .. EbmlUtils.SerializeElement(0x4489L, durDouble)]);
        MemoryBoxChannel chDouble = new(BuildMkvWithInfo(infoDouble));
        Assert.Equal(TimeSpan.FromMilliseconds(50.0), VideoDurationReader.ReadDuration(chDouble));
    }

    [Fact]
    public void FormatDuration_FormatsSecondsMinutesAndHours()
    {
        Assert.Equal(string.Empty, VideoDurationReader.FormatDuration(null));
        Assert.Equal(string.Empty, VideoDurationReader.FormatDuration(TimeSpan.Zero));
        Assert.Equal("0:01", VideoDurationReader.FormatDuration(TimeSpan.FromMilliseconds(200)));
        Assert.Equal("0:05", VideoDurationReader.FormatDuration(TimeSpan.FromSeconds(5)));
        Assert.Equal("2:34", VideoDurationReader.FormatDuration(TimeSpan.FromSeconds(154)));
        Assert.Equal("1:05:09", VideoDurationReader.FormatDuration(TimeSpan.FromSeconds(3909)));
    }

    [Fact]
    public void ReadDuration_ReturnsNullForInvalidInput()
    {
        Assert.Null(VideoDurationReader.ReadDuration(new MemoryBoxChannel([1, 2, 3, 4])));
    }

    private static byte[] BuildMp4WithMvhd(byte[] mvhdPayload)
    {
        byte[] Box(string t, byte[] p) => [.. IsoBoxUtils.BuildBoxHeaderBytes(t, p.Length), .. p];
        byte[] ftyp = Box("ftyp", [.. "isom"u8, 0, 0, 0, 0, .. "isommp42"u8]);
        byte[] mdat = Box("mdat", new byte[32]);
        byte[] moov = Box("moov", Box("mvhd", mvhdPayload));
        return [.. ftyp, .. mdat, .. moov];
    }

    private static byte[] BuildMkvWithInfo(byte[] infoElement)
    {
        byte[] ebml = EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdEbml,
            EbmlUtils.SerializeElement(MkvMetadataCodec.IdDocType, Encoding.ASCII.GetBytes("matroska")));
        byte[] cluster = EbmlUtils.SerializeElement(MkvMetadataCodec.IdCluster, new byte[16]);
        byte[] segment = EbmlUtils.SerializeElement(MkvMetadataCodec.IdSegment, [.. infoElement, .. cluster]);
        return [.. ebml, .. segment];
    }
}
