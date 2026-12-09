using System.Text;
using MediaCommentEditor.Core.Metadata;
using Xunit;

namespace MediaCommentEditor.Core.Tests;

public sealed class TiffExifCodecTests
{
    [Fact]
    public void NormalizeComment_ConvertsCrLfAndTrimsTrailingWhitespace()
    {
        Assert.Equal("Line 1\nLine 2", TiffExifCodec.NormalizeComment("Line 1\r\nLine 2  \r\n"));
        Assert.Equal("  Indented\nSecond", TiffExifCodec.NormalizeComment("  Indented\rSecond\n\n"));
        Assert.Null(TiffExifCodec.NormalizeComment("   \r\n  \t  "));
        Assert.Null(TiffExifCodec.NormalizeComment(null));
    }

    [Fact]
    public void UpdateTiffUserComment_RoundTripsAsciiAndUnicodeMultiline()
    {
        byte[] asciiTiff = TiffExifCodec.UpdateTiffUserComment(null, "Line 1\nLine 2");
        Assert.Equal("Line 1\nLine 2", TiffExifCodec.ReadUserComment(asciiTiff));

        string unicode = "Привет мир\nLine 2 🌸 日本語";
        byte[] unicodeTiff = TiffExifCodec.UpdateTiffUserComment(asciiTiff, unicode);
        Assert.Equal(unicode, TiffExifCodec.ReadUserComment(unicodeTiff));

        byte[] clearedTiff = TiffExifCodec.UpdateTiffUserComment(unicodeTiff, "   ");
        Assert.Empty(clearedTiff);
    }

    [Fact]
    public void DecodeUserComment_HandlesUnicodeBomAndUtf8Fallback()
    {
        byte[] bomBe = [.."UNICODE\0"u8, 0xFE, 0xFF, ..Encoding.BigEndianUnicode.GetBytes("Тест")];
        Assert.Equal("Тест", TiffExifCodec.DecodeUserComment(bomBe, isLittleEndian: true));

        byte[] rawUtf8 = Encoding.UTF8.GetBytes("Raw UTF-8 note\0");
        Assert.Equal("Raw UTF-8 note", TiffExifCodec.DecodeUserComment(rawUtf8, isLittleEndian: true));
    }
}
