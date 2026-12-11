namespace MediaCommentEditor.Core.Models;

public enum MediaKind
{
    Photo,
    Video
}

public enum MediaFormat
{
    Unknown,
    Jpeg,
    Png,
    WebP,
    Jxl,
    Mp4,
    Mkv
}

public sealed record MediaWriteResult(
    bool Success,
    long NewFileSize = 0L,
    string? ErrorMessage = null);

public enum BulkEditMode
{
    Replace,
    Append,
    Prepend,
    Clear
}

public sealed record BulkEditProgress(
    int Completed,
    int Total,
    string CurrentFileName);

public sealed record BulkEditItemError(
    string FilePath,
    string ErrorMessage);

public sealed record BulkEditSummary(
    int Succeeded,
    int Failed,
    int Skipped,
    IReadOnlyList<BulkEditItemError> Errors);

public enum SortField
{
    Name,
    DateModified,
    DateCreated,
    FileSize,
    Format,
    HasComment
}

public enum CommentFilter
{
    All,
    WithComment,
    WithoutComment
}

public enum MediaTypeFilter
{
    All,
    Photos,
    Videos
}

public enum SaveMode
{
    AutoSaveOnSwitch,
    ExplicitSave
}

public enum AppThemePreference
{
    System,
    Dark,
    Light
}

public enum PreviewPlacement
{
    Center,
    Left,
    Right,
    Hidden
}

public enum FindReplaceScope
{
    AllFiles,
    FilteredFiles,
    SelectedFiles
}
