using System.Buffers.Binary;
using System.Text;
using MediaCommentEditor.Core.Metadata;
using Xunit;

namespace MediaCommentEditor.Core.Tests;

public sealed class Mp4MetadataCodecTests
{
    private static byte[] Box(string type, byte[] payload) =>
        [.. IsoBoxUtils.BuildBoxHeaderBytes(type, payload.Length), .. payload];

    private static byte[] FtypBox() =>
        Box("ftyp", [.. "isom"u8, 0, 0, 0, 0, .. "isommp42"u8]);

    private static byte[] MvhdBox()
    {
        byte[] payload = new byte[100];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i & 0x7F);
        return Box("mvhd", payload);
    }

    private static byte[] MdatPayload(int size = 512)
    {
        byte[] payload = new byte[size];
        for (int i = 0; i < size; i++) payload[i] = (byte)((i * 7) & 0xFF);
        return payload;
    }

    private static byte[]? FindBoxPayload(ISeekableBoxChannel ch, string type)
    {
        List<IsoBoxHeader>? boxes = IsoBoxUtils.ScanTopLevelBoxes(ch, ch.Size);
        if (boxes is null) return null;
        foreach (IsoBoxHeader b in boxes)
        {
            if (b.Type == type)
            {
                return IsoBoxUtils.ReadRange(ch, b.PayloadOffset, (int)b.PayloadSize);
            }
        }
        return null;
    }

    [Fact]
    public void MoovAtEnd_WriteReadUpdateClear_PreservesMdat()
    {
        byte[] mdatData = MdatPayload(1024);
        MemoryBoxChannel ch = new([.. FtypBox(), .. Box("mdat", mdatData), .. Box("moov", MvhdBox())]);

        Assert.Null(Mp4MetadataCodec.ReadComment(ch));

        const string utf8Note = "Vacation in Алматы\nLine 2 🎥";
        Assert.True(Mp4MetadataCodec.WriteComment(ch, utf8Note));
        Assert.Equal(utf8Note, Mp4MetadataCodec.ReadComment(ch));
        Assert.Equal(mdatData, FindBoxPayload(ch, "mdat"));

        const string shorterNote = "Short";
        Assert.True(Mp4MetadataCodec.WriteComment(ch, shorterNote));
        Assert.Equal(shorterNote, Mp4MetadataCodec.ReadComment(ch));
        Assert.Equal(mdatData, FindBoxPayload(ch, "mdat"));

        Assert.True(Mp4MetadataCodec.WriteComment(ch, null));
        Assert.Null(Mp4MetadataCodec.ReadComment(ch));
        Assert.Equal(mdatData, FindBoxPayload(ch, "mdat"));
    }

    [Fact]
    public void MoovAtFront_WithoutFreeSpace_RelocatesToEofAndUpdatesInPlaceAfterwards()
    {
        byte[] mdatData = MdatPayload(2048);
        MemoryBoxChannel ch = new([.. FtypBox(), .. Box("moov", MvhdBox()), .. Box("mdat", mdatData)]);

        const string note1 = "First note on front-moov MP4";
        Assert.True(Mp4MetadataCodec.WriteComment(ch, note1));
        Assert.Equal(note1, Mp4MetadataCodec.ReadComment(ch));
        Assert.Equal(mdatData, FindBoxPayload(ch, "mdat"));

        List<IsoBoxHeader> boxes1 = IsoBoxUtils.ScanTopLevelBoxes(ch, ch.Size)!;
        Assert.Equal(["ftyp", "free", "mdat", "moov"], boxes1.Select(b => b.Type).ToArray());

        long sizeAfterFirst = ch.Size;
        const string note2 = "Second note updates cleanly at EOF!";
        Assert.True(Mp4MetadataCodec.WriteComment(ch, note2));
        Assert.Equal(note2, Mp4MetadataCodec.ReadComment(ch));
        Assert.True(ch.Size <= sizeAfterFirst);
        Assert.Equal(mdatData, FindBoxPayload(ch, "mdat"));

        List<IsoBoxHeader> boxes2 = IsoBoxUtils.ScanTopLevelBoxes(ch, ch.Size)!;
        Assert.Equal(["ftyp", "free", "mdat", "moov"], boxes2.Select(b => b.Type).ToArray());
    }

    [Fact]
    public void MoovAtFront_WithAdjacentFreeBox_UpdatesInPlaceWithoutRelocating()
    {
        byte[] mdatData = MdatPayload(512);
        byte[] initial = [.. FtypBox(), .. Box("moov", MvhdBox()), .. Box("free", new byte[512]), .. Box("mdat", mdatData)];
        MemoryBoxChannel ch = new(initial);

        Assert.True(Mp4MetadataCodec.WriteComment(ch, "Fits in adjacent free box"));
        Assert.Equal("Fits in adjacent free box", Mp4MetadataCodec.ReadComment(ch));
        Assert.Equal(initial.Length, ch.Size);
        Assert.Equal(mdatData, FindBoxPayload(ch, "mdat"));

        List<IsoBoxHeader> boxes = IsoBoxUtils.ScanTopLevelBoxes(ch, ch.Size)!;
        Assert.Equal(["ftyp", "moov", "free", "mdat"], boxes.Select(b => b.Type).ToArray());
    }

    [Fact]
    public void FragmentedMp4_IsSafelyRejectedWithoutModification()
    {
        byte[] mvex = Box("mvex", new byte[16]);
        byte[] original = [.. FtypBox(), .. Box("moov", [.. MvhdBox(), .. mvex]), .. Box("mdat", MdatPayload(64))];
        MemoryBoxChannel ch = new(original);

        Assert.Throws<InvalidOperationException>(() => Mp4MetadataCodec.WriteComment(ch, "Should fail"));
        Assert.Equal(original, ch.ToArray());
        Assert.Null(Mp4MetadataCodec.ReadComment(ch));
    }

    [Fact]
    public void DescFallback_ReadsDescAndClearsBoth()
    {
        byte[] hello = Encoding.UTF8.GetBytes("Hello");
        byte[] dataPayload = new byte[8 + hello.Length];
        BinaryPrimitives.WriteInt32BigEndian(dataPayload.AsSpan(0, 4), 1);
        hello.CopyTo(dataPayload, 8);

        byte[] ilst = Box("ilst", Box("desc", Box("data", dataPayload)));
        byte[] hdlr = Box("hdlr", new byte[25]);
        byte[] meta = Box("meta", [0, 0, 0, 0, .. hdlr, .. ilst]);
        byte[] udta = Box("udta", meta);

        MemoryBoxChannel ch = new([.. FtypBox(), .. Box("mdat", MdatPayload(64)), .. Box("moov", [.. MvhdBox(), .. udta])]);
        Assert.Equal("Hello", Mp4MetadataCodec.ReadComment(ch));
        Assert.True(Mp4MetadataCodec.WriteComment(ch, null));
        Assert.Null(Mp4MetadataCodec.ReadComment(ch));
    }
}
