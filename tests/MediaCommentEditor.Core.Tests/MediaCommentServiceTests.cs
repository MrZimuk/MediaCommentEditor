using System.Buffers.Binary;
using System.Text;
using MediaCommentEditor.Core.IO;
using MediaCommentEditor.Core.Models;
using MediaCommentEditor.Core.Services;
using Xunit;

namespace MediaCommentEditor.Core.Tests;

public sealed class MediaCommentServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly MediaCommentService _service = new();

    public MediaCommentServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mce_svc_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void WriteComment_NormalizesCrLfToUnixNewlines()
    {
        string jpgPath = Path.Combine(_tempDir, "crlf.jpg");
        File.WriteAllBytes(jpgPath, [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x04, 0x01, 0x00, 0x11, 0xFF, 0xD9]);

        MediaWriteResult res = _service.WriteComment(jpgPath, "Alpha\r\nBeta\rGamma   \r\n");
        Assert.True(res.Success);
        Assert.Equal("Alpha\nBeta\nGamma", _service.ReadComment(jpgPath));
    }

    [Fact]
    public void ReadComment_NormalizesExistingCrLfStoredByExternalTools()
    {
        string jpgPath = Path.Combine(_tempDir, "external_crlf.jpg");
        byte[] app1Tiff = BuildRawTiffWithUserComment("test\r\ntest\r\n\r\ntest");
        byte[] app1Payload = [.."Exif\0\0"u8, ..app1Tiff];
        byte[] app1Segment = new byte[4 + app1Payload.Length];
        app1Segment[0] = 0xFF;
        app1Segment[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(app1Segment.AsSpan(2, 2), (ushort)(2 + app1Payload.Length));
        app1Payload.CopyTo(app1Segment, 4);

        byte[] jpg = [0xFF, 0xD8, ..app1Segment, 0xFF, 0xDA, 0x00, 0x04, 0x01, 0x00, 0x11, 0xFF, 0xD9];
        File.WriteAllBytes(jpgPath, jpg);

        string? read = _service.ReadComment(jpgPath);
        Assert.Equal("test\ntest\n\ntest", read);
        Assert.DoesNotContain("\r", read);
    }

    private static byte[] BuildRawTiffWithUserComment(string rawComment)
    {
        byte[] payload = [.."ASCII\0\0\0"u8, ..Encoding.ASCII.GetBytes(rawComment), 0];
        const int ifd0Offset = 8;
        const int exifIfdOffset = ifd0Offset + 2 + 12 + 4;
        const int dataOffset = exifIfdOffset + 2 + 12 + 4;

        byte[] tiff = new byte[dataOffset + payload.Length];
        tiff[0] = (byte)'I';
        tiff[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2, 2), 0x002A);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4, 4), ifd0Offset);

        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(ifd0Offset, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(ifd0Offset + 2, 2), 0x8769);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(ifd0Offset + 4, 2), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(ifd0Offset + 6, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(ifd0Offset + 10, 4), exifIfdOffset);

        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(exifIfdOffset, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(exifIfdOffset + 2, 2), 0x9286);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(exifIfdOffset + 4, 2), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(exifIfdOffset + 6, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(exifIfdOffset + 10, 4), dataOffset);

        payload.CopyTo(tiff, dataOffset);
        return tiff;
    }

    [Fact]
    public async Task BulkApplyCommentAsync_SupportsReplaceAppendPrependAndClear()
    {
        string f1 = Path.Combine(_tempDir, "one.jpg");
        string f2 = Path.Combine(_tempDir, "two.jxl");
        File.WriteAllBytes(f1, [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x04, 0x01, 0x00, 0x11, 0xFF, 0xD9]);
        File.WriteAllBytes(f2, [0xFF, 0x0A, 0x10, 0x20, 0x30, 0x40]);

        FileTimestampPreserver.ApplyToPath(f1, new FileTimestamps(
            new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc(),
            new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc(),
            new DateTime(2022, 5, 1, 12, 0, 0, DateTimeKind.Utc).ToFileTimeUtc()));
        FileTimestamps ts1Before = FileTimestampPreserver.Capture(f1);

        _service.WriteComment(f1, "Existing");
        string[] files = [f1, f2];

        BulkEditSummary appendSummary = await _service.BulkApplyCommentAsync(files, BulkEditMode.Append, "Tag", "\n");
        Assert.Equal(2, appendSummary.Succeeded);
        Assert.Equal(0, appendSummary.Failed);
        Assert.Equal("Existing\nTag", _service.ReadComment(f1));
        Assert.Equal("Tag", _service.ReadComment(f2));

        BulkEditSummary prependSummary = await _service.BulkApplyCommentAsync(files, BulkEditMode.Prepend, "Header", " — ");
        Assert.Equal(2, prependSummary.Succeeded);
        Assert.Equal("Header — Existing\nTag", _service.ReadComment(f1));
        Assert.Equal("Header — Tag", _service.ReadComment(f2));

        BulkEditSummary replaceSummary = await _service.BulkApplyCommentAsync(files, BulkEditMode.Replace, "Unified");
        Assert.Equal(2, replaceSummary.Succeeded);
        Assert.Equal("Unified", _service.ReadComment(f1));
        Assert.Equal("Unified", _service.ReadComment(f2));

        BulkEditSummary clearSummary = await _service.BulkApplyCommentAsync(files, BulkEditMode.Clear, null);
        Assert.Equal(2, clearSummary.Succeeded);
        Assert.Null(_service.ReadComment(f1));
        Assert.Null(_service.ReadComment(f2));

        FileTimestamps ts1After = FileTimestampPreserver.Capture(f1);
        Assert.Equal(ts1Before.CreationFileTime, ts1After.CreationFileTime);
        Assert.Equal(ts1Before.LastWriteFileTime, ts1After.LastWriteFileTime);
    }
}
