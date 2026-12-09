using System.IO;
using MediaCommentEditor.Core.Metadata;
using MediaCommentEditor.Core.Models;
using MediaCommentEditor.Core.Services;

namespace MediaCommentEditor.App.Services;

public sealed record ScannedMediaFile(
    string FilePath,
    string FileName,
    string RelativeFolder,
    MediaKind MediaKind,
    MediaFormat MediaFormat,
    long FileSize,
    DateTime DateModifiedLocal,
    DateTime DateCreatedLocal,
    long ModifiedTicks);

public sealed class FolderScannerService(MediaCommentService commentService)
{
    public IReadOnlyList<ScannedMediaFile> ScanFolder(string folderPath, bool includeSubfolders)
    {
        if (!Directory.Exists(folderPath))
        {
            return [];
        }

        EnumerationOptions options = new()
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = includeSubfolders,
            AttributesToSkip = FileAttributes.System
        };

        List<ScannedMediaFile> results = [];
        foreach (string filePath in Directory.EnumerateFiles(folderPath, "*", options))
        {
            if (!commentService.IsSupported(filePath))
            {
                continue;
            }

            MediaKind? kind = commentService.GetMediaKind(filePath);
            MediaFormat format = commentService.GetMediaFormat(filePath);
            if (kind is null || format == MediaFormat.Unknown)
            {
                continue;
            }

            try
            {
                FileInfo info = new(filePath);
                string? dir = info.DirectoryName;
                string rel = string.IsNullOrEmpty(dir) || string.Equals(dir, folderPath, StringComparison.OrdinalIgnoreCase)
                    ? string.Empty
                    : Path.GetRelativePath(folderPath, dir);

                results.Add(new ScannedMediaFile(
                    FilePath: info.FullName,
                    FileName: info.Name,
                    RelativeFolder: rel,
                    MediaKind: kind.Value,
                    MediaFormat: format,
                    FileSize: info.Length,
                    DateModifiedLocal: info.LastWriteTime,
                    DateCreatedLocal: info.CreationTime,
                    ModifiedTicks: info.LastWriteTimeUtc.Ticks));
            }
            catch
            {
                // Skip unreadable entries
            }
        }

        return results;
    }

    public async Task IndexCommentsAsync(
        IReadOnlyList<string> filePaths,
        Action<string, string?, TimeSpan?> onItemRead,
        CancellationToken cancellationToken)
    {
        ParallelOptions options = new()
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(filePaths, options, (path, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            string? comment = commentService.ReadComment(path);
            TimeSpan? duration = commentService.GetMediaKind(path) == MediaKind.Video
                ? VideoDurationReader.ReadDuration(path)
                : null;
            onItemRead(path, comment, duration);
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
    }
}
