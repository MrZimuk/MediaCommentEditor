using System.Buffers.Binary;
using System.Text;
using MediaCommentEditor.Core.IO;
using MediaCommentEditor.Core.Metadata;
using MediaCommentEditor.Core.Models;
using MediaCommentEditor.Core.Services;
using Xunit;
using EbmlUtils = MediaCommentEditor.Core.Metadata.MkvMetadataCodec.EbmlUtils;

namespace MediaCommentEditor.Core.Tests;

public sealed class FileTimestampPreserverTests : IDisposable
{
    private readonly string _tempDir;
    private readonly MediaCommentService _service = new();

    public FileTimestampPreserverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mce_ts_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                foreach (string file in Directory.GetFiles(_tempDir))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData("photo.png")]
    [InlineData("photo.webp")]
    [InlineData("photo.jxl")]
    [InlineData("video.mp4")]
    [InlineData("video.mkv")]
    public void WriteComment_PreservesCreationAccessAndModifiedTimestampsBitExact(string fileName)
    {
        string path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, BuildFixtureFor(fileName));

        // Assign distinct historical NTFS timestamps (with non-zero sub-second ticks!)
        DateTime created = new(2021, 04, 15, 09, 23, 41, 345, DateTimeKind.Utc);
        DateTime accessed = new(2023, 08, 22, 17, 11, 05, 678, DateTimeKind.Utc);
        DateTime modified = new(2022, 11, 03, 14, 55, 19, 123, DateTimeKind.Utc);
        FileTimestamps expected = new(created.ToFileTimeUtc(), accessed.ToFileTimeUtc(), modified.ToFileTimeUtc());
        FileTimestampPreserver.ApplyToPath(path, expected);

        FileTimestamps before = FileTimestampPreserver.Capture(path);
        Assert.Equal(expected, before);

        const string comment = "Line 1: Timestamp test\nLine 2: Привет 🌸";
        MediaWriteResult writeResult = _service.WriteComment(path, comment);
        Assert.True(writeResult.Success, writeResult.ErrorMessage);

        FileTimestamps afterWrite = FileTimestampPreserver.Capture(path);
        Assert.Equal(before.CreationFileTime, afterWrite.CreationFileTime);
        Assert.Equal(before.LastWriteFileTime, afterWrite.LastWriteFileTime);
        Assert.Equal(before.LastAccessFileTime, afterWrite.LastAccessFileTime);
        Assert.Equal(comment, _service.ReadComment(path));

        // Reset access time before clear test so we verify clear also preserves all three timestamps
        FileTimestampPreserver.ApplyToPath(path, before);

        MediaWriteResult clearResult = _service.WriteComment(path, null);
        Assert.True(clearResult.Success, clearResult.ErrorMessage);

        FileTimestamps afterClear = FileTimestampPreserver.Capture(path);
        Assert.Equal(before.CreationFileTime, afterClear.CreationFileTime);
        Assert.Equal(before.LastWriteFileTime, afterClear.LastWriteFileTime);
        Assert.Equal(before.LastAccessFileTime, afterClear.LastAccessFileTime);
        Assert.Null(_service.ReadComment(path));
    }

    [Fact]
    public void WriteComment_ReadOnlyFileFailsCleanlyWithoutChangingAttributesOrTimestamps()
    {
        string path = Path.Combine(_tempDir, "readonly.jpg");
        File.WriteAllBytes(path, BuildFixtureFor("readonly.jpg"));
        DateTime modified = new(2020, 01, 02, 03, 04, 05, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, modified);
        FileTimestamps before = FileTimestampPreserver.Capture(path);
        File.SetAttributes(path, FileAttributes.ReadOnly);

        MediaWriteResult result = _service.WriteComment(path, "Should fail");
        Assert.False(result.Success);
        Assert.Contains("read-only", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0);
        Assert.Equal(before.LastWriteFileTime, FileTimestampPreserver.Capture(path).LastWriteFileTime);
    }

    private static byte[] BuildFixtureFor(string fileName)
    {
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" =>
            [
                0xFF, 0xD8,
                0xFF, 0xE0, 0x00, 0x06, 0x4A, 0x46, 0x49, 0x46,
                0xFF, 0xDA, 0x00, 0x04, 0x01, 0x00,
                0x11, 0x22,
                0xFF, 0xD9
            ],
            ".png" => BuildMinimalPng(),
            ".webp" => BuildMinimalVp8Webp(),
            ".jxl" => [0xFF, 0x0A, 0x10, 0x20, 0x30, 0x40],
            ".mp4" => BuildMinimalMp4(),
            ".mkv" => BuildMinimalMkv(),
            _ => throw new NotSupportedException(fileName)
        };
    }

    private static byte[] BuildMinimalPng()
    {
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] ihdr = PngChunk("IHDR", new byte[13]);
        byte[] idat = PngChunk("IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        byte[] iend = PngChunk("IEND", []);
        return [.. sig, .. ihdr, .. idat, .. iend];
    }

    private static byte[] PngChunk(string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        uint crc = 0xFFFF_FFFFU;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (0xEDB88320U ^ (crc >> 1)) : (crc >> 1);
        }
        crc ^= 0xFFFF_FFFFU;
        byte[] buf = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), data.Length);
        typeBytes.CopyTo(buf, 4);
        data.CopyTo(buf, 8);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8 + data.Length, 4), crc);
        return buf;
    }

    private static byte[] BuildMinimalVp8Webp()
    {
        byte[] vp8 = new byte[12];
        vp8[3] = 0x9D;
        vp8[4] = 0x01;
        vp8[5] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(vp8.AsSpan(6, 2), 160);
        BinaryPrimitives.WriteUInt16LittleEndian(vp8.AsSpan(8, 2), 120);

        byte[] chunk = new byte[8 + vp8.Length];
        Encoding.ASCII.GetBytes("VP8 ").CopyTo(chunk, 0);
        BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4, 4), vp8.Length);
        vp8.CopyTo(chunk, 8);

        byte[] hdr = new byte[12 + chunk.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(hdr, 0);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), 4 + chunk.Length);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(hdr, 8);
        chunk.CopyTo(hdr, 12);
        return hdr;
    }

    private static byte[] BuildMinimalMp4()
    {
        byte[] Box(string t, byte[] p) => [.. IsoBoxUtils.BuildBoxHeaderBytes(t, p.Length), .. p];
        byte[] ftyp = Box("ftyp", [.. "isom"u8, 0, 0, 0, 0, .. "isommp42"u8]);
        byte[] mdat = Box("mdat", new byte[128]);
        byte[] moov = Box("moov", Box("mvhd", new byte[100]));
        return [.. ftyp, .. mdat, .. moov];
    }

    private static byte[] BuildMinimalMkv()
    {
        byte[] ebml = EbmlUtils.SerializeElement(
            MkvMetadataCodec.IdEbml,
            EbmlUtils.SerializeElement(MkvMetadataCodec.IdDocType, "matroska"u8.ToArray()));
        byte[] info = EbmlUtils.SerializeElement(MkvMetadataCodec.IdInfo, [0x01, 0x02]);
        byte[] cluster = EbmlUtils.SerializeElement(MkvMetadataCodec.IdCluster, new byte[64]);
        byte[] segment = MkvMetadataCodec.EbmlVint.SerializeElementWithSizeWidth(
            MkvMetadataCodec.IdSegment,
            [.. info, .. cluster],
            8)!;
        return [.. ebml, .. segment];
    }
}
