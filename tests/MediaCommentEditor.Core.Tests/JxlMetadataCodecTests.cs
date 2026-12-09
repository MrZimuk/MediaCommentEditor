using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MediaCommentEditor.Core.Metadata;
using Xunit;

namespace MediaCommentEditor.Core.Tests;

public sealed class JxlMetadataCodecTests
{
    private const ushort TagMake = 0x010F;
    private const ushort TagExifIfd = 0x8769;
    private const ushort TagDateTimeOriginal = 0x9003;
    private const ushort TagUserComment = 0x9286;

    [Fact]
    public void BareCodestream_WrapsLosslesslyAndRoundTripsComment()
    {
        byte[] bareCodestream = [0xFF, 0x0A, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60];
        MemoryBoxChannel channel = new(bareCodestream);

        Assert.True(JxlMetadataCodec.IsJxl(channel));
        Assert.Null(JxlMetadataCodec.ReadComment(channel));

        const string note = "JXL note — Тест\nLine 2";
        Assert.True(JxlMetadataCodec.WriteComment(channel, note));
        Assert.Equal(note, JxlMetadataCodec.ReadComment(channel));

        List<IsoBoxHeader> boxes = IsoBoxUtils.ScanTopLevelBoxes(channel, channel.Size)!;
        Assert.Equal(["JXL ", "ftyp", "Exif", "jxlc"], boxes.Select(b => b.Type).ToArray());
        IsoBoxHeader jxlc = boxes[^1];
        Assert.Equal(bareCodestream, IsoBoxUtils.ReadRange(channel, jxlc.PayloadOffset, (int)jxlc.PayloadSize));

        Assert.True(JxlMetadataCodec.WriteComment(channel, "Updated JXL note"));
        Assert.Equal("Updated JXL note", JxlMetadataCodec.ReadComment(channel));

        Assert.True(JxlMetadataCodec.WriteComment(channel, null));
        Assert.Null(JxlMetadataCodec.ReadComment(channel));

        List<IsoBoxHeader> clearedBoxes = IsoBoxUtils.ScanTopLevelBoxes(channel, channel.Size)!;
        Assert.Equal(["JXL ", "ftyp", "jxlc"], clearedBoxes.Select(b => b.Type).ToArray());
    }

    [Fact]
    public void ContainerWithExistingExifAndBrob_PreservesCameraTags()
    {
        byte[] bareCodestream = [0xFF, 0x0A, 0x01, 0x02, 0x03, 0x04];
        byte[] tiffBytes = BuildCameraTiffFixture(
            isLittleEndian: true,
            make: "CanonTest",
            dateTimeOriginal: "2026:10:15 12:34:56",
            userComment: "Original brob caption");

        // Wrap EXIF in Brotli-compressed 'brob' box as written by XnConvert/libjxl
        byte[] exifPayload = [0, 0, 0, 0, .. tiffBytes];
        byte[] compressed;
        using (MemoryStream ms = new())
        {
            using (BrotliStream brotli = new(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                brotli.Write(exifPayload, 0, exifPayload.Length);
            }
            compressed = ms.ToArray();
        }
        byte[] brobPayload = [.. "Exif"u8, .. compressed];
        byte[] brobBox = [.. IsoBoxUtils.BuildBoxHeaderBytes("brob", brobPayload.Length), .. brobPayload];
        byte[] jxlcBox = [.. IsoBoxUtils.BuildBoxHeaderBytes("jxlc", bareCodestream.Length), .. bareCodestream];
        byte[] container = BuildJxlContainer(brobBox, jxlcBox);

        MemoryBoxChannel channel = new(container);
        Assert.Equal("Original brob caption", JxlMetadataCodec.ReadComment(channel));

        Assert.True(JxlMetadataCodec.WriteComment(channel, "Edited caption"));
        Assert.Equal("Edited caption", JxlMetadataCodec.ReadComment(channel));

        List<IsoBoxHeader> boxes = IsoBoxUtils.ScanTopLevelBoxes(channel, channel.Size)!;
        IsoBoxHeader exifHeader = boxes.First(b => b.Type == "Exif");
        byte[] updatedPayload = IsoBoxUtils.ReadRange(channel, exifHeader.PayloadOffset, (int)exifHeader.PayloadSize);
        byte[] updatedTiff = updatedPayload[4..];
        Assert.Equal("CanonTest", ReadAsciiTagFromIfd0(updatedTiff, TagMake));
        Assert.Equal("2026:10:15 12:34:56", ReadAsciiTagFromExifIfd(updatedTiff, TagDateTimeOriginal));
        Assert.Equal("Edited caption", TiffExifCodec.ReadUserComment(updatedTiff));

        Assert.True(JxlMetadataCodec.WriteComment(channel, null));
        Assert.Null(JxlMetadataCodec.ReadComment(channel));
        List<IsoBoxHeader> clearedBoxes = IsoBoxUtils.ScanTopLevelBoxes(channel, channel.Size)!;
        IsoBoxHeader clearedExifHeader = clearedBoxes.First(b => b.Type == "Exif");
        byte[] clearedPayload = IsoBoxUtils.ReadRange(channel, clearedExifHeader.PayloadOffset, (int)clearedExifHeader.PayloadSize);
        byte[] clearedTiff = clearedPayload[4..];
        Assert.Equal("CanonTest", ReadAsciiTagFromIfd0(clearedTiff, TagMake));
        Assert.Equal("2026:10:15 12:34:56", ReadAsciiTagFromExifIfd(clearedTiff, TagDateTimeOriginal));
    }

    [Fact]
    public void ContainerWithBigEndianTiffWithoutExifIfd_AddsExifIfdAndRoundTripsUnicode()
    {
        byte[] bareCodestream = [0xFF, 0x0A, 0x09, 0x08, 0x07, 0x06];
        byte[] beTiff = BuildIfd0OnlyTiff(isLittleEndian: false, make: "SonyTest");
        byte[] exifPayload = [0, 0, 0, 0, .. beTiff];
        byte[] exifBox = [.. IsoBoxUtils.BuildBoxHeaderBytes("Exif", exifPayload.Length), .. exifPayload];
        byte[] jxlcBox = [.. IsoBoxUtils.BuildBoxHeaderBytes("jxlc", bareCodestream.Length), .. bareCodestream];

        MemoryBoxChannel channel = new(BuildJxlContainer(exifBox, jxlcBox));
        const string unicodeNote = "BigEndian — Привет 🌸";
        Assert.True(JxlMetadataCodec.WriteComment(channel, unicodeNote));
        Assert.Equal(unicodeNote, JxlMetadataCodec.ReadComment(channel));

        List<IsoBoxHeader> boxes = IsoBoxUtils.ScanTopLevelBoxes(channel, channel.Size)!;
        IsoBoxHeader exifHeader = boxes.First(b => b.Type == "Exif");
        byte[] updatedTiff = IsoBoxUtils.ReadRange(channel, exifHeader.PayloadOffset, (int)exifHeader.PayloadSize)[4..];
        Assert.Equal((byte)'M', updatedTiff[0]);
        Assert.Equal("SonyTest", ReadAsciiTagFromIfd0(updatedTiff, TagMake));
    }

    private static byte[] BuildJxlContainer(byte[] metaBox, byte[] jxlcBox)
    {
        byte[] jxlSig = [0x00, 0x00, 0x00, 0x0C, 0x4A, 0x58, 0x4C, 0x20, 0x0D, 0x0A, 0x87, 0x0A];
        byte[] ftyp =
        [
            0x00, 0x00, 0x00, 0x14, 0x66, 0x74, 0x79, 0x70, 0x6A, 0x78, 0x6C, 0x20,
            0x00, 0x00, 0x00, 0x00, 0x6A, 0x78, 0x6C, 0x20
        ];
        return [.. jxlSig, .. ftyp, .. metaBox, .. jxlcBox];
    }

    private static byte[] BuildIfd0OnlyTiff(bool isLittleEndian, string make)
    {
        byte[] makeBytes = Encoding.ASCII.GetBytes(make + "\0");
        const int ifd0Offset = 8;
        const int ifd0Size = 2 + 12 + 4;
        const int makeOffset = ifd0Offset + ifd0Size;

        byte[] buf = new byte[makeOffset + makeBytes.Length];
        byte endian = (byte)(isLittleEndian ? 'I' : 'M');
        buf[0] = endian;
        buf[1] = endian;
        WriteU16(buf, 2, 0x002A, isLittleEndian);
        WriteU32(buf, 4, ifd0Offset, isLittleEndian);

        WriteU16(buf, ifd0Offset, 1, isLittleEndian);
        WriteU16(buf, ifd0Offset + 2, TagMake, isLittleEndian);
        WriteU16(buf, ifd0Offset + 4, 2, isLittleEndian);
        WriteU32(buf, ifd0Offset + 6, (uint)makeBytes.Length, isLittleEndian);
        WriteU32(buf, ifd0Offset + 10, makeOffset, isLittleEndian);
        makeBytes.CopyTo(buf, makeOffset);
        return buf;
    }

    private static byte[] BuildCameraTiffFixture(bool isLittleEndian, string make, string dateTimeOriginal, string userComment)
    {
        byte[] makeBytes = Encoding.ASCII.GetBytes(make + "\0");
        byte[] dateBytes = Encoding.ASCII.GetBytes(dateTimeOriginal + "\0");
        byte[] commentBytes = Encoding.ASCII.GetBytes("ASCII\0\0\0" + userComment + "\0");

        const int ifd0Offset = 8;
        const int ifd0Size = 2 + 2 * 12 + 4;
        const int exifIfdOffset = ifd0Offset + ifd0Size;
        const int exifIfdSize = 2 + 2 * 12 + 4;
        const int makeOffset = exifIfdOffset + exifIfdSize;
        int dateOffset = makeOffset + makeBytes.Length;
        int commentOffset = dateOffset + dateBytes.Length;

        byte[] buf = new byte[commentOffset + commentBytes.Length];
        byte endian = (byte)(isLittleEndian ? 'I' : 'M');
        buf[0] = endian;
        buf[1] = endian;
        WriteU16(buf, 2, 0x002A, isLittleEndian);
        WriteU32(buf, 4, ifd0Offset, isLittleEndian);

        WriteU16(buf, ifd0Offset, 2, isLittleEndian);
        WriteU16(buf, ifd0Offset + 2, TagMake, isLittleEndian);
        WriteU16(buf, ifd0Offset + 4, 2, isLittleEndian);
        WriteU32(buf, ifd0Offset + 6, (uint)makeBytes.Length, isLittleEndian);
        WriteU32(buf, ifd0Offset + 10, makeOffset, isLittleEndian);

        WriteU16(buf, ifd0Offset + 14, TagExifIfd, isLittleEndian);
        WriteU16(buf, ifd0Offset + 16, 4, isLittleEndian);
        WriteU32(buf, ifd0Offset + 18, 1, isLittleEndian);
        WriteU32(buf, ifd0Offset + 22, exifIfdOffset, isLittleEndian);

        WriteU16(buf, exifIfdOffset, 2, isLittleEndian);
        WriteU16(buf, exifIfdOffset + 2, TagDateTimeOriginal, isLittleEndian);
        WriteU16(buf, exifIfdOffset + 4, 2, isLittleEndian);
        WriteU32(buf, exifIfdOffset + 6, (uint)dateBytes.Length, isLittleEndian);
        WriteU32(buf, exifIfdOffset + 10, (uint)dateOffset, isLittleEndian);

        WriteU16(buf, exifIfdOffset + 14, TagUserComment, isLittleEndian);
        WriteU16(buf, exifIfdOffset + 16, 7, isLittleEndian);
        WriteU32(buf, exifIfdOffset + 18, (uint)commentBytes.Length, isLittleEndian);
        WriteU32(buf, exifIfdOffset + 22, (uint)commentOffset, isLittleEndian);

        makeBytes.CopyTo(buf, makeOffset);
        dateBytes.CopyTo(buf, dateOffset);
        commentBytes.CopyTo(buf, commentOffset);
        return buf;
    }

    private static string? ReadAsciiTagFromIfd0(byte[] tiff, ushort targetTag)
    {
        bool le = tiff[0] == (byte)'I';
        int ifd0Offset = (int)ReadU32(tiff, 4, le);
        return ReadAsciiTagFromIfd(tiff, le, ifd0Offset, targetTag);
    }

    private static string? ReadAsciiTagFromExifIfd(byte[] tiff, ushort targetTag)
    {
        bool le = tiff[0] == (byte)'I';
        int ifd0Offset = (int)ReadU32(tiff, 4, le);
        ushort count = ReadU16(tiff, ifd0Offset, le);
        for (int i = 0; i < count; i++)
        {
            int entryOffset = ifd0Offset + 2 + i * 12;
            ushort tag = ReadU16(tiff, entryOffset, le);
            if (tag == TagExifIfd)
            {
                int exifOffset = (int)ReadU32(tiff, entryOffset + 8, le);
                return ReadAsciiTagFromIfd(tiff, le, exifOffset, targetTag);
            }
        }
        return null;
    }

    private static string? ReadAsciiTagFromIfd(byte[] tiff, bool le, int ifdOffset, ushort targetTag)
    {
        ushort count = ReadU16(tiff, ifdOffset, le);
        for (int i = 0; i < count; i++)
        {
            int entryOffset = ifdOffset + 2 + i * 12;
            ushort tag = ReadU16(tiff, entryOffset, le);
            if (tag == targetTag)
            {
                int len = (int)ReadU32(tiff, entryOffset + 4, le);
                int dataOffset = (int)ReadU32(tiff, entryOffset + 8, le);
                return Encoding.ASCII.GetString(tiff, dataOffset, len).TrimEnd('\0');
            }
        }
        return null;
    }

    private static ushort ReadU16(byte[] d, int off, bool le) =>
        le ? BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(off, 2)) : BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(off, 2));

    private static uint ReadU32(byte[] d, int off, bool le) =>
        le ? BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(off, 4)) : BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(off, 4));

    private static void WriteU16(byte[] d, int off, ushort v, bool le)
    {
        if (le) BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(off, 2), v);
        else BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(off, 2), v);
    }

    private static void WriteU32(byte[] d, int off, uint v, bool le)
    {
        if (le) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(off, 4), v);
        else BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(off, 4), v);
    }
}
