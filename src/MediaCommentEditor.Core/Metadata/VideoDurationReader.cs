using System.Buffers.Binary;

namespace MediaCommentEditor.Core.Metadata;

public static class VideoDurationReader
{
    private const long IdTimestampScale = 0x2AD7B1L;
    private const long IdDuration = 0x4489L;
    private const long DefaultTimestampScaleNs = 1_000_000L;
    private const int MaxInfoSizeBytes = 1024 * 1024;
    private const int MaxSeekHeadBytes = 256 * 1024;

    public static TimeSpan? ReadDuration(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadDuration(new FileStreamBoxChannel(fs));
        }
        catch
        {
            return null;
        }
    }

    public static TimeSpan? ReadDuration(ISeekableBoxChannel channel)
    {
        if (MkvMetadataCodec.IsMatroska(channel))
        {
            return ReadMkvDuration(channel);
        }

        if (Mp4MetadataCodec.IsIsoBmff(channel))
        {
            return ReadMp4Duration(channel);
        }

        return null;
    }

    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is not { } d || d <= TimeSpan.Zero)
        {
            return string.Empty;
        }

        long totalSeconds = (long)Math.Round(d.TotalSeconds, MidpointRounding.AwayFromZero);
        if (totalSeconds <= 0)
        {
            totalSeconds = 1;
        }

        TimeSpan rounded = TimeSpan.FromSeconds(totalSeconds);
        return rounded.TotalHours >= 1.0
            ? $"{(int)rounded.TotalHours}:{rounded.Minutes:D2}:{rounded.Seconds:D2}"
            : $"{rounded.Minutes}:{rounded.Seconds:D2}";
    }

    private static TimeSpan? ReadMp4Duration(ISeekableBoxChannel channel)
    {
        long fileSize = channel.Size;
        long offset = 0L;
        while (offset < fileSize)
        {
            IsoBoxHeader? boxOpt = IsoBoxUtils.ReadBoxHeader(channel, offset, fileSize);
            if (boxOpt is not { } box || box.TotalSize < box.HeaderSize || box.EndOffset > fileSize)
            {
                return null;
            }

            if (box.Type == "moov")
            {
                long childOffset = box.PayloadOffset;
                long moovEnd = box.EndOffset;
                while (childOffset < moovEnd)
                {
                    IsoBoxHeader? childOpt = IsoBoxUtils.ReadBoxHeader(channel, childOffset, moovEnd);
                    if (childOpt is not { } child || child.TotalSize < child.HeaderSize || child.EndOffset > moovEnd)
                    {
                        return null;
                    }

                    if (child.Type == "mvhd")
                    {
                        if (child.PayloadSize < 20 || child.PayloadSize > 1024)
                        {
                            return null;
                        }
                        byte[] payload = IsoBoxUtils.ReadRange(channel, child.PayloadOffset, (int)child.PayloadSize);
                        return ParseMvhdDuration(payload);
                    }

                    childOffset = child.EndOffset;
                }
                return null;
            }

            offset = box.EndOffset;
        }
        return null;
    }

    private static TimeSpan? ParseMvhdDuration(byte[] payload)
    {
        byte version = payload[0];
        uint timescale;
        ulong duration;

        if (version == 0 && payload.Length >= 20)
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(12, 4));
            duration = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(16, 4));
        }
        else if (version == 1 && payload.Length >= 32)
        {
            timescale = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(20, 4));
            duration = BinaryPrimitives.ReadUInt64BigEndian(payload.AsSpan(24, 8));
        }
        else
        {
            return null;
        }

        if (timescale == 0 || duration == 0 || duration == uint.MaxValue || duration == ulong.MaxValue)
        {
            return null;
        }

        double seconds = (double)duration / timescale;
        return seconds > 0 && !double.IsInfinity(seconds) && !double.IsNaN(seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }

    private static TimeSpan? ReadMkvDuration(ISeekableBoxChannel channel)
    {
        long fileSize = channel.Size;
        MkvMetadataCodec.EbmlElement? ebmlOpt = MkvMetadataCodec.EbmlUtils.ReadElementHeader(channel, 0L, fileSize);
        if (ebmlOpt is not { } ebml || ebml.Id != MkvMetadataCodec.IdEbml || ebml.EndOffset is not { } ebmlEnd)
        {
            return null;
        }

        long segSearch = ebmlEnd;
        MkvMetadataCodec.EbmlElement? segmentOpt = null;
        while (segSearch < fileSize)
        {
            MkvMetadataCodec.EbmlElement? elOpt = MkvMetadataCodec.EbmlUtils.ReadElementHeader(channel, segSearch, fileSize);
            if (elOpt is not { } el)
            {
                return null;
            }
            if (el.Id == MkvMetadataCodec.IdSegment)
            {
                segmentOpt = el;
                break;
            }
            if (el.Id != MkvMetadataCodec.IdVoid || el.EndOffset is not { } next)
            {
                return null;
            }
            segSearch = next;
        }

        if (segmentOpt is not { } segment)
        {
            return null;
        }

        long segmentEnd = segment.EndOffset is { } end ? Math.Min(end, fileSize) : fileSize;
        long offset = segment.PayloadOffset;
        List<long> seekInfoOffsets = [];

        while (offset < segmentEnd)
        {
            MkvMetadataCodec.EbmlElement? elOpt = MkvMetadataCodec.EbmlUtils.ReadElementHeader(channel, offset, segmentEnd);
            if (elOpt is not { } el)
            {
                break;
            }

            if (el.Id == MkvMetadataCodec.IdInfo && !el.IsUnknownSize && el.DataSize is >= 1 and <= MaxInfoSizeBytes)
            {
                return ParseMkvInfoDuration(MkvMetadataCodec.EbmlUtils.ReadRange(channel, el.PayloadOffset, (int)el.DataSize));
            }

            if (el.Id == MkvMetadataCodec.IdSeekHead && !el.IsUnknownSize && el.DataSize is >= 1 and <= MaxSeekHeadBytes)
            {
                CollectSeekInfoOffsets(channel, segment.PayloadOffset, el, seekInfoOffsets);
            }

            if (el.Id == MkvMetadataCodec.IdCluster || el.EndOffset is not { } next || next <= offset)
            {
                break;
            }
            offset = next;
        }

        foreach (long infoOffset in seekInfoOffsets)
        {
            MkvMetadataCodec.EbmlElement? infoOpt = MkvMetadataCodec.EbmlUtils.ReadElementHeader(channel, infoOffset, segmentEnd);
            if (infoOpt is { } infoEl &&
                infoEl.Id == MkvMetadataCodec.IdInfo &&
                !infoEl.IsUnknownSize &&
                infoEl.DataSize is >= 1 and <= MaxInfoSizeBytes)
            {
                TimeSpan? dur = ParseMkvInfoDuration(
                    MkvMetadataCodec.EbmlUtils.ReadRange(channel, infoEl.PayloadOffset, (int)infoEl.DataSize));
                if (dur.HasValue)
                {
                    return dur;
                }
            }
        }

        return null;
    }

    private static void CollectSeekInfoOffsets(
        ISeekableBoxChannel channel,
        long segmentPayloadOffset,
        MkvMetadataCodec.EbmlElement seekHead,
        List<long> outOffsets)
    {
        byte[] payload = MkvMetadataCodec.EbmlUtils.ReadRange(channel, seekHead.PayloadOffset, (int)seekHead.DataSize);
        List<MkvMetadataCodec.EbmlElement>? children = MkvMetadataCodec.EbmlUtils.ParseElements(payload, 0, payload.Length);
        if (children is null)
        {
            return;
        }

        foreach (MkvMetadataCodec.EbmlElement child in children)
        {
            if (child.Id != MkvMetadataCodec.IdSeek || child.IsUnknownSize)
            {
                continue;
            }

            List<MkvMetadataCodec.EbmlElement>? entries = MkvMetadataCodec.EbmlUtils.ParseElements(
                payload,
                (int)child.PayloadOffset,
                (int)child.EndOffset!.Value);
            if (entries is null)
            {
                continue;
            }

            long? targetId = null;
            long? pos = null;
            foreach (MkvMetadataCodec.EbmlElement e in entries)
            {
                if (e.Id == MkvMetadataCodec.IdSeekId) targetId = MkvMetadataCodec.EbmlUtils.ReadUint(payload, e);
                else if (e.Id == MkvMetadataCodec.IdSeekPosition) pos = MkvMetadataCodec.EbmlUtils.ReadUint(payload, e);
            }

            if (targetId == MkvMetadataCodec.IdInfo && pos.HasValue)
            {
                outOffsets.Add(segmentPayloadOffset + pos.Value);
            }
        }
    }

    private static TimeSpan? ParseMkvInfoDuration(byte[] infoPayload)
    {
        List<MkvMetadataCodec.EbmlElement>? children = MkvMetadataCodec.EbmlUtils.ParseElements(infoPayload, 0, infoPayload.Length);
        if (children is null)
        {
            return null;
        }

        long timestampScale = DefaultTimestampScaleNs;
        double? durationUnits = null;

        foreach (MkvMetadataCodec.EbmlElement child in children)
        {
            if (child.IsUnknownSize)
            {
                continue;
            }

            if (child.Id == IdTimestampScale)
            {
                long? scale = MkvMetadataCodec.EbmlUtils.ReadUint(infoPayload, child);
                if (scale is > 0)
                {
                    timestampScale = scale.Value;
                }
            }
            else if (child.Id == IdDuration)
            {
                int start = (int)child.PayloadOffset;
                if (child.DataSize == 4 && start + 4 <= infoPayload.Length)
                {
                    durationUnits = BinaryPrimitives.ReadSingleBigEndian(infoPayload.AsSpan(start, 4));
                }
                else if (child.DataSize == 8 && start + 8 <= infoPayload.Length)
                {
                    durationUnits = BinaryPrimitives.ReadDoubleBigEndian(infoPayload.AsSpan(start, 8));
                }
            }
        }

        if (durationUnits is not { } units || units <= 0 || double.IsNaN(units) || double.IsInfinity(units))
        {
            return null;
        }

        double seconds = (units * timestampScale) / 1_000_000_000.0;
        return seconds > 0 && !double.IsInfinity(seconds) && !double.IsNaN(seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;
    }
}
