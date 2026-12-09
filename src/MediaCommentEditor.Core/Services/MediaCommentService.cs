using MediaCommentEditor.Core.IO;
using MediaCommentEditor.Core.Metadata;
using MediaCommentEditor.Core.Models;

namespace MediaCommentEditor.Core.Services;

public sealed class MediaCommentService
{
    private static readonly Dictionary<string, (MediaKind Kind, MediaFormat Format)> ExtensionMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".jpg"] = (MediaKind.Photo, MediaFormat.Jpeg),
            [".jpeg"] = (MediaKind.Photo, MediaFormat.Jpeg),
            [".png"] = (MediaKind.Photo, MediaFormat.Png),
            [".webp"] = (MediaKind.Photo, MediaFormat.WebP),
            [".jxl"] = (MediaKind.Photo, MediaFormat.Jxl),
            [".mp4"] = (MediaKind.Video, MediaFormat.Mp4),
            [".m4v"] = (MediaKind.Video, MediaFormat.Mp4),
            [".mov"] = (MediaKind.Video, MediaFormat.Mp4),
            [".3gp"] = (MediaKind.Video, MediaFormat.Mp4),
            [".mkv"] = (MediaKind.Video, MediaFormat.Mkv),
            [".webm"] = (MediaKind.Video, MediaFormat.Mkv),
        };

    public static IReadOnlyCollection<string> SupportedExtensions => ExtensionMap.Keys;

    public bool IsSupported(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        string ext = Path.GetExtension(path);
        return ExtensionMap.ContainsKey(ext);
    }

    public MediaKind? GetMediaKind(string path)
    {
        string ext = Path.GetExtension(path);
        return ExtensionMap.TryGetValue(ext, out var entry) ? entry.Kind : null;
    }

    public MediaFormat GetMediaFormat(string path)
    {
        string ext = Path.GetExtension(path);
        return ExtensionMap.TryGetValue(ext, out var entry) ? entry.Format : MediaFormat.Unknown;
    }

    public static string GetTargetTagDescription(MediaFormat format) => format switch
    {
        MediaFormat.Jpeg => "EXIF UserComment (APP1)",
        MediaFormat.Png => "EXIF UserComment (eXIf)",
        MediaFormat.WebP => "EXIF UserComment (RIFF)",
        MediaFormat.Jxl => "EXIF UserComment (JXL Box)",
        MediaFormat.Mp4 => "MP4 ©cmt atom (UTF-8)",
        MediaFormat.Mkv => "MKV COMMENT tag (UTF-8)",
        _ => "Unsupported"
    };

    public string? ReadComment(string path)
    {
        MediaFormat format = GetMediaFormat(path);
        if (format == MediaFormat.Unknown || !File.Exists(path))
        {
            return null;
        }

        try
        {
            string? raw = format switch
            {
                MediaFormat.Jpeg or MediaFormat.Png or MediaFormat.WebP => ReadImageComment(path),
                MediaFormat.Jxl => JxlMetadataCodec.ReadComment(path),
                MediaFormat.Mp4 or MediaFormat.Mkv => ReadVideoComment(path),
                _ => null
            };
            return TiffExifCodec.NormalizeLineEndings(raw);
        }
        catch
        {
            return null;
        }
    }

    public MediaWriteResult WriteComment(string path, string? comment)
    {
        MediaFormat format = GetMediaFormat(path);
        if (format == MediaFormat.Unknown)
        {
            return new MediaWriteResult(false, 0L, "Unsupported file format.");
        }

        try
        {
            FileTimestampPreserver.EnsureWritable(path);
            string? normalized = TiffExifCodec.NormalizeComment(comment);

            return format switch
            {
                MediaFormat.Jpeg or MediaFormat.Png or MediaFormat.WebP => WriteImageComment(path, normalized),
                MediaFormat.Jxl => WriteJxlComment(path, normalized),
                MediaFormat.Mp4 or MediaFormat.Mkv => WriteVideoComment(path, normalized),
                _ => new MediaWriteResult(false, 0L, "Unsupported file format.")
            };
        }
        catch (Exception ex)
        {
            return new MediaWriteResult(false, 0L, ex.Message);
        }
    }

    public async Task<BulkEditSummary> BulkApplyCommentAsync(
        IReadOnlyList<string> paths,
        BulkEditMode mode,
        string? text,
        string appendSeparator = "\n",
        Func<string, Func<Task<MediaWriteResult>>, Task<MediaWriteResult>>? writeWrapper = null,
        IProgress<BulkEditProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        int succeeded = 0;
        int failed = 0;
        int skipped = 0;
        List<BulkEditItemError> errors = [];
        int total = paths.Count;

        for (int i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = paths[i];
            string fileName = Path.GetFileName(path);
            progress?.Report(new BulkEditProgress(i, total, fileName));

            string? normalizedInput = TiffExifCodec.NormalizeComment(text);
            string? existing = mode == BulkEditMode.Replace || mode == BulkEditMode.Clear
                ? null
                : ReadComment(path);

            string? targetComment = ComputeBulkComment(mode, existing, normalizedInput, appendSeparator);

            if (mode is BulkEditMode.Append or BulkEditMode.Prepend && normalizedInput is null)
            {
                skipped++;
                continue;
            }

            Task<MediaWriteResult> ExecuteWriteAsync() => Task.Run(() => WriteComment(path, targetComment), cancellationToken);

            MediaWriteResult result = writeWrapper is not null
                ? await writeWrapper(path, ExecuteWriteAsync).ConfigureAwait(false)
                : await ExecuteWriteAsync().ConfigureAwait(false);

            if (result.Success)
            {
                succeeded++;
            }
            else
            {
                failed++;
                errors.Add(new BulkEditItemError(path, result.ErrorMessage ?? "Unknown write error."));
            }
        }

        progress?.Report(new BulkEditProgress(total, total, string.Empty));
        return new BulkEditSummary(succeeded, failed, skipped, errors);
    }

    private static string? ComputeBulkComment(
        BulkEditMode mode,
        string? existing,
        string? input,
        string separator)
    {
        return mode switch
        {
            BulkEditMode.Clear => null,
            BulkEditMode.Replace => input,
            BulkEditMode.Append => string.IsNullOrWhiteSpace(existing)
                ? input
                : input is null
                    ? existing
                    : string.Concat(existing, separator, input),
            BulkEditMode.Prepend => string.IsNullOrWhiteSpace(existing)
                ? input
                : input is null
                    ? existing
                    : string.Concat(input, separator, existing),
            _ => input
        };
    }

    private static string? ReadImageComment(string path)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ImageExifCodec.ReadUserComment(fs);
    }

    private static string? ReadVideoComment(string path)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        FileStreamBoxChannel channel = new(fs);
        return MkvMetadataCodec.IsMatroska(channel)
            ? MkvMetadataCodec.ReadComment(channel)
            : Mp4MetadataCodec.ReadComment(channel);
    }

    private static MediaWriteResult WriteImageComment(string path, string? normalizedComment)
    {
        FileTimestamps timestamps = FileTimestampPreserver.Capture(path);
        byte[] originalBytes = File.ReadAllBytes(path);
        byte[]? patchedBytes = ImageExifCodec.PatchComment(originalBytes, normalizedComment);
        if (patchedBytes is null)
        {
            return new MediaWriteResult(false, 0L, "Unable to parse image container structure.");
        }

        FileTimestampPreserver.WriteAtomicallyPreservingTimestamps(path, patchedBytes, timestamps);
        long newSize = new FileInfo(path).Length;
        return new MediaWriteResult(true, newSize);
    }

    private static MediaWriteResult WriteJxlComment(string path, string? normalizedComment)
    {
        FileTimestamps timestamps = FileTimestampPreserver.Capture(path);
        string directory = Path.GetDirectoryName(path) ?? ".";
        string fileName = Path.GetFileName(path);
        string tempPath = Path.Combine(directory, $".{fileName}.mce-tmp-{Guid.NewGuid():N}");

        try
        {
            File.Copy(path, tempPath, overwrite: true);
            using (FileStream fs = new(tempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.WriteThrough))
            {
                FileStreamBoxChannel channel = new(fs);
                bool ok = JxlMetadataCodec.WriteComment(channel, normalizedComment, directory);
                if (!ok)
                {
                    return new MediaWriteResult(false, 0L, "Failed to update JPEG XL metadata.");
                }
                fs.Flush(flushToDisk: true);
                FileTimestampPreserver.ApplyToHandle(fs.SafeFileHandle, timestamps);
            }

            File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            FileTimestampPreserver.ApplyToPath(path, timestamps);
            return new MediaWriteResult(true, new FileInfo(path).Length);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    private static MediaWriteResult WriteVideoComment(string path, string? normalizedComment)
    {
        FileTimestamps timestamps = FileTimestampPreserver.Capture(path);
        bool wrote;

        using (FileStream fs = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536))
        {
            FileStreamBoxChannel channel = new(fs);
            wrote = MkvMetadataCodec.IsMatroska(channel)
                ? MkvMetadataCodec.WriteComment(channel, normalizedComment)
                : Mp4MetadataCodec.WriteComment(channel, normalizedComment);

            if (wrote)
            {
                fs.Flush(flushToDisk: true);
                FileTimestampPreserver.ApplyToHandle(fs.SafeFileHandle, timestamps);
            }
        }

        if (!wrote)
        {
            return new MediaWriteResult(false, 0L, "Video container rejected metadata update.");
        }

        FileTimestampPreserver.ApplyToPath(path, timestamps);
        return new MediaWriteResult(true, new FileInfo(path).Length);
    }
}
