using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaCommentEditor.App.Services;
using MediaCommentEditor.Core.Metadata;
using MediaCommentEditor.Core.Models;

namespace MediaCommentEditor.App.ViewModels;

public sealed partial class MediaItemViewModel : ObservableObject
{
    private readonly ShellThumbnailService _thumbnailService;
    private int _thumbnailRequested;

    public MediaItemViewModel(ScannedMediaFile file, ShellThumbnailService thumbnailService)
    {
        _thumbnailService = thumbnailService;
        FilePath = file.FilePath;
        FileName = file.FileName;
        RelativeFolder = file.RelativeFolder;
        MediaKind = file.MediaKind;
        MediaFormat = file.MediaFormat;
        FileSize = file.FileSize;
        DateModifiedLocal = file.DateModifiedLocal;
        DateCreatedLocal = file.DateCreatedLocal;
        ModifiedTicks = file.ModifiedTicks;
        FormatLabel = file.MediaFormat.ToString().ToUpperInvariant();
        ExtensionLabel = Path.GetExtension(file.FilePath).TrimStart('.').ToUpperInvariant();
    }

    public string FilePath { get; }
    public string FileName { get; }
    public string RelativeFolder { get; }
    public MediaKind MediaKind { get; }
    public MediaFormat MediaFormat { get; }
    public string FormatLabel { get; }
    public string ExtensionLabel { get; }
    public bool IsVideo => MediaKind == MediaKind.Video;
    public bool IsPhoto => MediaKind == MediaKind.Photo;

    [ObservableProperty]
    private long _fileSize;

    [ObservableProperty]
    private DateTime _dateModifiedLocal;

    [ObservableProperty]
    private DateTime _dateCreatedLocal;

    [ObservableProperty]
    private long _modifiedTicks;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComment))]
    [NotifyPropertyChangedFor(nameof(CommentSnippet))]
    private string? _comment;

    [ObservableProperty]
    private bool _isCommentLoaded;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private BitmapSource? _thumbnail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DurationText))]
    [NotifyPropertyChangedFor(nameof(VideoBadgeText))]
    [NotifyPropertyChangedFor(nameof(ListMetaText))]
    private TimeSpan? _duration;

    public string DurationText => VideoDurationReader.FormatDuration(Duration);

    public string VideoBadgeText => string.IsNullOrEmpty(DurationText) ? "▶" : $"▶ {DurationText}";

    public string ListMetaText => IsVideo && !string.IsNullOrEmpty(DurationText)
        ? DurationText
        : ExtensionLabel;

    public bool HasComment => !string.IsNullOrWhiteSpace(Comment);

    public string CommentSnippet
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Comment))
            {
                return string.Empty;
            }
            string singleLine = Comment.Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\n', ' ')
                .Replace('\r', ' ')
                .Trim();
            return singleLine.Length > 72 ? string.Concat(singleLine.AsSpan(0, 69), "...") : singleLine;
        }
    }

    public void EnsureThumbnailLoaded()
    {
        if (Interlocked.CompareExchange(ref _thumbnailRequested, 1, 0) != 0)
        {
            return;
        }

        _ = LoadThumbnailCoreAsync();
    }

    private async Task LoadThumbnailCoreAsync()
    {
        try
        {
            BitmapSource? thumb = await _thumbnailService
                .GetThumbnailAsync(FilePath, ModifiedTicks, FileSize, pixelSize: 192)
                .ConfigureAwait(false);

            if (thumb is not null)
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null)
                {
                    await dispatcher.InvokeAsync(() => Thumbnail = thumb, System.Windows.Threading.DispatcherPriority.Background);
                }
            }
        }
        catch
        {
        }
    }
}
