using System.Buffers.Binary;
using System.Text;
using MediaCommentEditor.Core.Metadata;
using Xunit;

namespace MediaCommentEditor.Core.Tests;

public sealed class ImageExifCodecTests
{
    [Fact]
    public void Jpeg_RoundTripsMultilineAndUnicodeCommentWithoutApp1Corruption()
    {
        byte[] minimalJpeg =
        [
            0xFF, 0xD8,
            0xFF, 0xE0, 0x00, 0x06, 0x4A, 0x46, 0x49, 0x46,
            0xFF, 0xDA, 0x00, 0x04, 0x01, 0x00,
            0x11, 0x22, 0x33,
            0xFF, 0xD9
        ];

        using (MemoryStream ms = new(minimalJpeg))
        {
            Assert.Null(ImageExifCodec.ReadUserComment(ms));
        }

        const string asciiMultiline = "First line\nSecond line\nThird line";
        byte[] withAscii = ImageExifCodec.PatchComment(minimalJpeg, asciiMultiline)!;
        using (MemoryStream ms = new(withAscii))
        {
            Assert.Equal(asciiMultiline, ImageExifCodec.ReadUserComment(ms));
        }

        const string unicodeMultiline = "Строка 1 — Привет\nLine 2 🌸";
        byte[] withUnicode = ImageExifCodec.PatchComment(withAscii, unicodeMultiline)!;
        using (MemoryStream ms = new(withUnicode))
        {
            Assert.Equal(unicodeMultiline, ImageExifCodec.ReadUserComment(ms));
        }

        byte[] cleared = ImageExifCodec.PatchComment(withUnicode, null)!;
        using (MemoryStream ms = new(cleared))
        {
            Assert.Null(ImageExifCodec.ReadUserComment(ms));
        }
        Assert.Equal(minimalJpeg, cleared);
    }

    [Fact]
    public void Png_RoundTripsMultilineAndUnicodeInExifChunk()
    {
        byte[] minimalPng = BuildMinimalPng();
        Assert.Null(ImageExifCodec.ReadUserComment(minimalPng));

        const string note = "PNG note line 1\nLine 2 — Тест";
        byte[] withNote = ImageExifCodec.PatchComment(minimalPng, note)!;
        Assert.Equal(note, ImageExifCodec.ReadUserComment(withNote));

        const string updatedNote = "Updated\nMulti-line";
        byte[] updated = ImageExifCodec.PatchComment(withNote, updatedNote)!;
        Assert.Equal(updatedNote, ImageExifCodec.ReadUserComment(updated));

        byte[] cleared = ImageExifCodec.PatchComment(updated, null)!;
        Assert.Null(ImageExifCodec.ReadUserComment(cleared));
        Assert.Equal(minimalPng, cleared);
    }

    [Fact]
    public void WebpWithExifChunk_RoundTripsMultilineAndUnicodeComment()
    {
        byte[] vp8Payload = new byte[10];
        for (int i = 0; i < vp8Payload.Length; i++) vp8Payload[i] = (byte)i;
        byte[] vp8xFlags = new byte[10];
        vp8xFlags[0] = 0x08;
        byte[] dummyTiff = TiffExifCodec.UpdateTiffUserComment(null, "Seed");
        byte[] webp = BuildWebp(vp8xFlags, vp8Payload, dummyTiff);

        Assert.Equal("Seed", ImageExifCodec.ReadUserComment(webp));

        const string multiline = "Line A\nLine B\nТест 🌿";
        byte[] patched = ImageExifCodec.PatchComment(webp, multiline)!;
        Assert.Equal(multiline, ImageExifCodec.ReadUserComment(patched));

        byte[] cleared = ImageExifCodec.PatchComment(patched, null)!;
        Assert.Null(ImageExifCodec.ReadUserComment(cleared));
    }

    [Fact]
    public void SimpleVp8AndVp8LWebp_BootstrapsVp8XAndRoundTripsComment()
    {
        // Simple VP8 (lossy) header with width=640, height=480
        byte[] vp8Payload = new byte[12];
        vp8Payload[3] = 0x9D;
        vp8Payload[4] = 0x01;
        vp8Payload[5] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(vp8Payload.AsSpan(6, 2), 640);
        BinaryPrimitives.WriteUInt16LittleEndian(vp8Payload.AsSpan(8, 2), 480);
        byte[] simpleVp8 = WrapRiffWebp(RiffChunk("VP8 ", vp8Payload));

        byte[] patchedVp8 = ImageExifCodec.PatchComment(simpleVp8, "Simple VP8\nNote")!;
        Assert.Equal("Simple VP8\nNote", ImageExifCodec.ReadUserComment(patchedVp8));
        Assert.Equal("VP8X", Encoding.ASCII.GetString(patchedVp8, 12, 4));
        Assert.True((patchedVp8[20] & 0x08) != 0);

        // Simple VP8L (lossless with alpha) header with width=320, height=240
        byte[] vp8lPayload = new byte[12];
        vp8lPayload[0] = 0x2F;
        uint bits = (uint)((320 - 1) | ((240 - 1) << 14) | (1 << 28));
        BinaryPrimitives.WriteUInt32LittleEndian(vp8lPayload.AsSpan(1, 4), bits);
        byte[] simpleVp8L = WrapRiffWebp(RiffChunk("VP8L", vp8lPayload));

        byte[] patchedVp8L = ImageExifCodec.PatchComment(simpleVp8L, "Lossless Alpha 🌿")!;
        Assert.Equal("Lossless Alpha 🌿", ImageExifCodec.ReadUserComment(patchedVp8L));
        Assert.Equal("VP8X", Encoding.ASCII.GetString(patchedVp8L, 12, 4));
        Assert.Equal(0x18, patchedVp8L[20]); // EXIF (0x08) | Alpha (0x10)
    }

    private static byte[] BuildMinimalPng()
    {
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] ihdr = PngChunk("IHDR", new byte[13]);
        byte[] idat = PngChunk("IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        byte[] iend = PngChunk("IEND", []);
        return [.. signature, .. ihdr, .. idat, .. iend];
    }

    private static byte[] PngChunk(string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        uint crc = ComputeCrc32(typeBytes, data);
        byte[] buf = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), data.Length);
        typeBytes.CopyTo(buf, 4);
        data.CopyTo(buf, 8);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8 + data.Length, 4), crc);
        return buf;
    }

    private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        uint crc = 0xFFFF_FFFFU;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (0xEDB88320U ^ (crc >> 1)) : (crc >> 1);
            }
        }
        return crc ^ 0xFFFF_FFFFU;
    }

    private static byte[] BuildWebp(byte[] vp8x, byte[] vp8, byte[] exif) =>
        WrapRiffWebp([.. RiffChunk("VP8X", vp8x), .. RiffChunk("VP8 ", vp8), .. RiffChunk("EXIF", exif)]);

    private static byte[] WrapRiffWebp(byte[] body)
    {
        byte[] hdr = new byte[12 + body.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(hdr, 0);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), 4 + body.Length);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(hdr, 8);
        body.CopyTo(hdr, 12);
        return hdr;
    }

    private static byte[] RiffChunk(string fourCc, byte[] data)
    {
        int pad = data.Length & 1;
        byte[] buf = new byte[8 + data.Length + pad];
        Encoding.ASCII.GetBytes(fourCc).CopyTo(buf, 0);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), data.Length);
        data.CopyTo(buf, 8);
        return buf;
    }
}
