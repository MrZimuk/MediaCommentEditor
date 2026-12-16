using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaCommentEditor.App.Services;
using MediaCommentEditor.Core.IO;
using MediaCommentEditor.Core.Metadata;
using MediaCommentEditor.Core.Models;
using MediaCommentEditor.Core.Services;

namespace MediaCommentEditor.App.ViewModels;

public enum UnsavedChangesChoice
{
    Save,
    Discard,
    Cancel
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly MediaCommentService _commentService;
    private readonly FolderScannerService _scannerService;
    private readonly ShellThumbnailService _thumbnailService;
    private readonly ImageDecodeService _imageDecodeService;
    private readonly VideoPlayerController _videoPlayerController;
    private readonly SettingsService _settingsService;
    private readonly AppSettings _settings;

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _bulkCts;
    private CancellationTokenSource? _bulkLoadCts;

    private MediaItemViewModel? _activeItem;
    private string? _sessionOriginalComment;
    private bool _suppressDraftDirty;
    private bool _suppressBulkDirty;
    private bool _isBulkTextUserModified;
    private bool _disposed;

    public MainViewModel(
        MediaCommentService commentService,
        FolderScannerService scannerService,
        ShellThumbnailService thumbnailService,
        ImageDecodeService imageDecodeService,
        VideoPlayerController videoPlayerController,
        SettingsService settingsService)
    {
        _commentService = commentService;
        _scannerService = scannerService;
        _thumbnailService = thumbnailService;
        _imageDecodeService = imageDecodeService;
        _videoPlayerController = videoPlayerController;
        _settingsService = settingsService;
        _settings = settingsService.Load();

        Items = [];
        RecentFolders = new ObservableCollection<string>(_settings.RecentFolders);
        FilteredItemsView = CollectionViewSource.GetDefaultView(Items);
        FilteredItemsView.Filter = FilterPredicate;

        _includeSubfolders = _settings.IncludeSubfolders;
        _sortField = _settings.SortField;
        _sortDescending = _settings.SortDescending;
        _isGridView = _settings.IsGridView;
        _saveMode = _settings.SaveMode;
        _themePreference = _settings.Theme;
        _editorFontSize = Math.Clamp(_settings.EditorFontSize, 11.0, 28.0);
        _windowWidth = Math.Max(900.0, _settings.WindowWidth);
        _windowHeight = Math.Max(600.0, _settings.WindowHeight);
        _isWindowMaximized = _settings.IsWindowMaximized;
        _leftPaneWidth = Math.Clamp(_settings.LeftPaneWidth, 200.0, 4000.0);
        _rightPaneWidth = Math.Clamp(_settings.RightPaneWidth, 240.0, 4000.0);
        _previewPlacement = _settings.PreviewPlacement;
        _isSpellCheckEnabled = _settings.IsSpellCheckEnabled;
        _gridFileNameMaxLines = Math.Clamp(_settings.GridFileNameMaxLines, 1, 4);

        ApplySort();
        ApplyTheme(_themePreference);
    }

    public ObservableCollection<MediaItemViewModel> Items { get; }
    public ObservableCollection<string> RecentFolders { get; }
    public ICollectionView FilteredItemsView { get; }
    public VideoPlayerController VideoPlayer => _videoPlayerController;

    public IReadOnlyList<SortField> SortFields { get; } = Enum.GetValues<SortField>();
    public IReadOnlyList<CommentFilter> CommentFilters { get; } = Enum.GetValues<CommentFilter>();
    public IReadOnlyList<MediaTypeFilter> MediaTypeFilters { get; } = Enum.GetValues<MediaTypeFilter>();
    public IReadOnlyList<BulkEditMode> BulkEditModes { get; } = Enum.GetValues<BulkEditMode>();
    public IReadOnlyList<AppThemePreference> ThemePreferences { get; } = Enum.GetValues<AppThemePreference>();
    public IReadOnlyList<PreviewPlacement> PreviewPlacements { get; } = Enum.GetValues<PreviewPlacement>();
    public IReadOnlyList<int> GridFileNameLineOptions { get; } = [1, 2, 3, 4];
    public IReadOnlyList<string> BulkSeparatorPresets { get; } =
    [
        "New line (\\n)",
        "Blank line (\\n\\n)",
        "Space",
        "Comma (, )",
        "Custom"
    ];

    public Func<string, Task<UnsavedChangesChoice>>? ConfirmUnsavedChangesAsync { get; set; }
    public Func<int, Task<bool>>? ConfirmBulkClearAsync { get; set; }
    public Action<string?>? RequestFolderPicker { get; set; }
    public Action<MediaItemViewModel?>? RequestSelectionSync { get; set; }
    public Action<string>? ShowErrorMessage { get; set; }
    public Action? RequestLayoutRefresh { get; set; }
    public Action? RequestSpellCheckRedraw { get; set; }
    public Action? RequestFindReplaceDialog { get; set; }

    internal MediaCommentService CommentService => _commentService;

    [ObservableProperty]
    private string? _currentFolderPath;

    [ObservableProperty]
    private bool _includeSubfolders;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private CommentFilter _commentFilter = CommentFilter.All;

    [ObservableProperty]
    private MediaTypeFilter _mediaTypeFilter = MediaTypeFilter.All;

    [ObservableProperty]
    private SortField _sortField;

    [ObservableProperty]
    private bool _sortDescending;

    [ObservableProperty]
    private bool _isGridView;

    [ObservableProperty]
    private SaveMode _saveMode;

    [ObservableProperty]
    private AppThemePreference _themePreference;

    [ObservableProperty]
    private double _editorFontSize;

    [ObservableProperty]
    private double _windowWidth;

    [ObservableProperty]
    private double _windowHeight;

    [ObservableProperty]
    private bool _isWindowMaximized;

    [ObservableProperty]
    private double _leftPaneWidth;

    [ObservableProperty]
    private double _rightPaneWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPreviewEnabled))]
    private PreviewPlacement _previewPlacement;

    [ObservableProperty]
    private bool _isSpellCheckEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridFileNameMaxHeight))]
    private int _gridFileNameMaxLines;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSingleMode))]
    [NotifyPropertyChangedFor(nameof(HasNoSelection))]
    [NotifyPropertyChangedFor(nameof(FileMetadataSummary))]
    private MediaItemViewModel? _selectedItem;

    [ObservableProperty]
    private int _selectedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSingleMode))]
    [NotifyPropertyChangedFor(nameof(HasNoSelection))]
    private bool _isBulkMode;

    [ObservableProperty]
    private BitmapSource? _previewImage;

    [ObservableProperty]
    private bool _isPhotoPreviewVisible;

    [ObservableProperty]
    private bool _isVideoPreviewVisible;

    [ObservableProperty]
    private bool _isEmptyPreviewVisible = true;

    [ObservableProperty]
    private string _draftComment = string.Empty;

    [ObservableProperty]
    private bool _isDraftDirty;

    [ObservableProperty]
    private bool _canRevert;

    [ObservableProperty]
    private string _targetTagLabel = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "Open a folder or drag & drop photos/videos to start.";

    [ObservableProperty]
    private bool _isIndexingComments;

    [ObservableProperty]
    private int _indexedCount;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _notedCount;

    [ObservableProperty]
    private int _visibleCount;

    [ObservableProperty]
    private BulkEditMode _bulkMode = BulkEditMode.Append;

    [ObservableProperty]
    private string _bulkText = string.Empty;

    [ObservableProperty]
    private string _bulkSeparatorPreset = "New line (\\n)";

    [ObservableProperty]
    private string _bulkCustomSeparator = " | ";

    [ObservableProperty]
    private bool _isBulkBusy;

    [ObservableProperty]
    private int _bulkProgressValue;

    [ObservableProperty]
    private int _bulkProgressMax = 1;

    [ObservableProperty]
    private string _bulkStatusMessage = string.Empty;

    private List<MediaItemViewModel> _selectedItems = [];

    public bool IsSingleMode => SelectedItem is not null && !IsBulkMode;
    public bool HasNoSelection => SelectedItem is null && !IsBulkMode;
    public bool IsAutoSaveEnabled => SaveMode == SaveMode.AutoSaveOnSwitch;
    public bool IsPreviewEnabled => PreviewPlacement != PreviewPlacement.Hidden;
    public bool IsCustomBulkSeparator => BulkSeparatorPreset == "Custom";
    public bool IsBulkSeparatorVisible => BulkMode is BulkEditMode.Append or BulkEditMode.Prepend;
    public bool IsBulkTextEnabled => BulkMode != BulkEditMode.Clear;
    public double GridFileNameMaxHeight => GridFileNameMaxLines * 15.0;

    public string DraftStatsText => FormatTextStats(DraftComment);

    public string BulkStatsText => FormatTextStats(BulkText);

    public string BulkSelectionSummary
    {
        get
        {
            if (_selectedItems.Count == 0)
            {
                return string.Empty;
            }
            int photos = _selectedItems.Count(i => i.IsPhoto);
            int videos = _selectedItems.Count - photos;
            int noted = _selectedItems.Count(i => i.HasComment);
            return $"{photos} {(photos == 1 ? "photo" : "photos")}, {videos} {(videos == 1 ? "video" : "videos")} · {noted} with comments";
        }
    }

    public string BulkTotalSizeText => _selectedItems.Count == 0
        ? string.Empty
        : $"Total size: {FormatBytes(_selectedItems.Sum(i => i.FileSize))}";

    private static string FormatTextStats(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "0 lines · 0 chars";
        }
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        int lines = normalized.Count(c => c == '\n') + 1;
        return $"{lines} {(lines == 1 ? "line" : "lines")} · {normalized.Length} chars";
    }

    public string FileMetadataSummary => SelectedItem is null
        ? string.Empty
        : $"{SelectedItem.FormatLabel} · {FormatBytes(SelectedItem.FileSize)} · Modified: {SelectedItem.DateModifiedLocal:yyyy-MM-dd HH:mm:ss} · Created: {SelectedItem.DateCreatedLocal:yyyy-MM-dd HH:mm:ss}";

    public string FolderSummaryText => TotalCount == 0
        ? "No supported media files"
        : $"{VisibleCount} of {TotalCount} shown · {NotedCount} with comments";

    public AppSettings SnapshotSettings()
    {
        _settings.SaveMode = SaveMode;
        _settings.Theme = ThemePreference;
        _settings.IncludeSubfolders = IncludeSubfolders;
        _settings.SortField = SortField;
        _settings.SortDescending = SortDescending;
        _settings.IsGridView = IsGridView;
        _settings.EditorFontSize = EditorFontSize;
        _settings.WindowWidth = WindowWidth;
        _settings.WindowHeight = WindowHeight;
        _settings.IsWindowMaximized = IsWindowMaximized;
        _settings.LeftPaneWidth = LeftPaneWidth;
        _settings.RightPaneWidth = RightPaneWidth;
        _settings.PreviewPlacement = PreviewPlacement;
        _settings.IsSpellCheckEnabled = IsSpellCheckEnabled;
        _settings.GridFileNameMaxLines = GridFileNameMaxLines;
        return _settings;
    }

    public void SaveSettings() => _settingsService.Save(SnapshotSettings());

    public async Task InitializeAsync(string? startupPath)
    {
        if (!string.IsNullOrWhiteSpace(startupPath))
        {
            await OpenPathAsync(startupPath);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_settings.LastFolder) && Directory.Exists(_settings.LastFolder))
        {
            await OpenFolderAsync(_settings.LastFolder);
        }
    }

    public async Task OpenPathAsync(string path)
    {
        if (Directory.Exists(path))
        {
            await OpenFolderAsync(path);
        }
        else if (File.Exists(path))
        {
            string? parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
            {
                await OpenFolderAsync(parent, selectFilePath: path);
            }
        }
    }

    public async Task OpenFolderAsync(string folderPath, string? selectFilePath = null)
    {
        if (!Directory.Exists(folderPath))
        {
            StatusMessage = $"Folder not found: {folderPath}";
            return;
        }

        if (!await TryCommitOrPromptPendingAsync())
        {
            return;
        }

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        CancellationToken ct = _scanCts.Token;

        _previewCts?.Cancel();
        _bulkLoadCts?.Cancel();
        _bulkLoadCts?.Dispose();
        _bulkLoadCts = null;
        _videoPlayerController.StopAndDetachMedia();
        PreviewImage = null;
        IsPhotoPreviewVisible = false;
        IsVideoPreviewVisible = false;
        IsEmptyPreviewVisible = IsPreviewEnabled;
        _activeItem = null;
        SelectedItem = null;
        _selectedItems.Clear();
        SelectedCount = 0;
        IsBulkMode = false;
        SetBulkTextSilently(string.Empty);
        BulkStatusMessage = string.Empty;
        SetDraftSilently(string.Empty);

        CurrentFolderPath = folderPath;
        SettingsService.AddRecentFolder(_settings, folderPath);
        RecentFolders.Clear();
        foreach (string recent in _settings.RecentFolders)
        {
            RecentFolders.Add(recent);
        }
        _settingsService.Save(SnapshotSettings());

        StatusMessage = $"Scanning {folderPath}...";
        IReadOnlyList<ScannedMediaFile> scanned = await Task.Run(
            () => _scannerService.ScanFolder(folderPath, IncludeSubfolders),
            ct);

        Items.Clear();
        foreach (ScannedMediaFile file in scanned)
        {
            Items.Add(new MediaItemViewModel(file, _thumbnailService));
        }

        TotalCount = Items.Count;
        IndexedCount = 0;
        NotedCount = 0;
        ApplySort();
        RefreshFilteredView();

        MediaItemViewModel? initialSelection = null;
        if (!string.IsNullOrWhiteSpace(selectFilePath))
        {
            initialSelection = Items.FirstOrDefault(i =>
                string.Equals(i.FilePath, selectFilePath, StringComparison.OrdinalIgnoreCase));
        }

        if (initialSelection is not null)
        {
            RequestSelectionSync?.Invoke(initialSelection);
            await HandleSelectionChangedAsync([initialSelection]);
        }
        else
        {
            RequestSelectionSync?.Invoke(null);
        }

        if (Items.Count == 0)
        {
            StatusMessage = "No supported media files found in folder.";
            return;
        }

        IsIndexingComments = true;
        StatusMessage = $"Indexing comments for {Items.Count} files...";
        _ = RunBackgroundCommentIndexAsync(ct);
    }

    private async Task RunBackgroundCommentIndexAsync(CancellationToken ct)
    {
        Dictionary<string, MediaItemViewModel> lookup = Items.ToDictionary(i => i.FilePath, StringComparer.OrdinalIgnoreCase);
        List<string> paths = [.. lookup.Keys];
        int processed = 0;
        int noted = 0;

        try
        {
            await _scannerService.IndexCommentsAsync(paths, (path, comment, duration) =>
            {
                if (!lookup.TryGetValue(path, out MediaItemViewModel? item))
                {
                    return;
                }

                int currentProcessed = Interlocked.Increment(ref processed);
                if (!string.IsNullOrWhiteSpace(comment))
                {
                    Interlocked.Increment(ref noted);
                }

                var dispatcher = Application.Current?.Dispatcher;
                dispatcher?.BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    item.Comment = comment;
                    item.Duration = duration;
                    item.IsCommentLoaded = true;
                    IndexedCount = currentProcessed;
                    NotedCount = Items.Count(i => i.HasComment);
                    OnPropertyChanged(nameof(FolderSummaryText));
                }, System.Windows.Threading.DispatcherPriority.Background);
            }, ct).ConfigureAwait(false);

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    IsIndexingComments = false;
                    NotedCount = Items.Count(i => i.HasComment);
                    if (CommentFilter != CommentFilter.All || SortField == SortField.HasComment || !string.IsNullOrWhiteSpace(SearchText))
                    {
                        RefreshFilteredView();
                    }
                    OnPropertyChanged(nameof(FolderSummaryText));
                    StatusMessage = $"Loaded {TotalCount} files ({NotedCount} with comments).";
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task<bool> HandleSelectionChangedAsync(IReadOnlyList<MediaItemViewModel> newSelection)
    {
        MediaItemViewModel? nextPrimary = newSelection.Count == 1 ? newSelection[0] : null;
        if (_activeItem is not null && !ReferenceEquals(_activeItem, nextPrimary))
        {
            bool canProceed = await TryCommitOrPromptPendingAsync();
            if (!canProceed)
            {
                RequestSelectionSync?.Invoke(_activeItem);
                return false;
            }
        }

        List<MediaItemViewModel> previousSelection = _selectedItems;
        _bulkLoadCts?.Cancel();
        _bulkLoadCts?.Dispose();
        _bulkLoadCts = null;

        _selectedItems = [.. newSelection];
        SelectedCount = _selectedItems.Count;
        OnPropertyChanged(nameof(BulkSelectionSummary));
        OnPropertyChanged(nameof(BulkTotalSizeText));

        if (_selectedItems.Count > 1)
        {
            bool overlapsPrevious = previousSelection.Count > 1 && _selectedItems.Any(previousSelection.Contains);
            bool preserveUserDraft = overlapsPrevious && _isBulkTextUserModified && !string.IsNullOrEmpty(BulkText);

            _activeItem = null;
            SelectedItem = null;
            IsBulkMode = true;
            _videoPlayerController.StopAndDetachMedia();
            PreviewImage = null;
            IsPhotoPreviewVisible = false;
            IsVideoPreviewVisible = false;
            IsEmptyPreviewVisible = IsPreviewEnabled;
            SetDraftSilently(string.Empty);

            if (preserveUserDraft)
            {
                BulkStatusMessage = $"Ready to bulk-edit {SelectedCount} selected items.";
            }
            else
            {
                await LoadSharedBulkCommentAsync([.. _selectedItems]);
            }
            return true;
        }

        if (nextPrimary is null)
        {
            _activeItem = null;
            SelectedItem = null;
            IsBulkMode = false;
            SetBulkTextSilently(string.Empty);
            BulkStatusMessage = string.Empty;
            _videoPlayerController.StopAndDetachMedia();
            PreviewImage = null;
            IsPhotoPreviewVisible = false;
            IsVideoPreviewVisible = false;
            IsEmptyPreviewVisible = IsPreviewEnabled;
            TargetTagLabel = string.Empty;
            SetDraftSilently(string.Empty);
            return true;
        }

        _activeItem = nextPrimary;
        SelectedItem = nextPrimary;
        IsBulkMode = false;
        SetBulkTextSilently(string.Empty);
        BulkStatusMessage = string.Empty;
        TargetTagLabel = MediaCommentService.GetTargetTagDescription(nextPrimary.MediaFormat);

        if (!nextPrimary.IsCommentLoaded)
        {
            (string? comment, TimeSpan? duration) = await Task.Run(() =>
            {
                string? c = _commentService.ReadComment(nextPrimary.FilePath);
                TimeSpan? d = nextPrimary.IsVideo ? VideoDurationReader.ReadDuration(nextPrimary.FilePath) : null;
                return (c, d);
            });
            nextPrimary.Comment = comment;
            nextPrimary.Duration ??= duration;
            nextPrimary.IsCommentLoaded = true;
            NotedCount = Items.Count(i => i.HasComment);
            OnPropertyChanged(nameof(FolderSummaryText));
        }

        _sessionOriginalComment = nextPrimary.Comment;
        SetDraftSilently(ToEditorText(nextPrimary.Comment));
        UpdateRevertState();

        await LoadPreviewAsync(nextPrimary);
        return true;
    }

    public async Task<bool> TryCommitOrPromptPendingAsync()
    {
        if (_activeItem is null || !IsDraftDirty)
        {
            return true;
        }

        if (SaveMode == SaveMode.AutoSaveOnSwitch)
        {
            return await SaveItemAsync(_activeItem, DraftComment, isAutoSave: true);
        }

        if (ConfirmUnsavedChangesAsync is null)
        {
            return true;
        }

        UnsavedChangesChoice choice = await ConfirmUnsavedChangesAsync(_activeItem.FileName);
        return choice switch
        {
            UnsavedChangesChoice.Save => await SaveItemAsync(_activeItem, DraftComment, isAutoSave: false),
            UnsavedChangesChoice.Discard => DiscardCurrentChanges(),
            _ => false
        };
    }

    private bool DiscardCurrentChanges()
    {
        if (_activeItem is not null)
        {
            _activeItem.IsDirty = false;
            SetDraftSilently(ToEditorText(_activeItem.Comment));
            UpdateRevertState();
        }
        return true;
    }

    private async Task LoadPreviewAsync(MediaItemViewModel item)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;

        if (!IsPreviewEnabled)
        {
            _videoPlayerController.StopAndDetachMedia();
            PreviewImage = null;
            IsPhotoPreviewVisible = false;
            IsVideoPreviewVisible = false;
            IsEmptyPreviewVisible = false;
            return;
        }

        if (item.IsVideo)
        {
            PreviewImage = null;
            IsPhotoPreviewVisible = false;
            IsEmptyPreviewVisible = false;
            IsVideoPreviewVisible = true;
            _videoPlayerController.LoadVideo(item.FilePath, autoPlay: true);
            return;
        }

        _videoPlayerController.StopAndDetachMedia();
        IsVideoPreviewVisible = false;
        IsEmptyPreviewVisible = false;
        IsPhotoPreviewVisible = true;

        try
        {
            BitmapSource? image = await _imageDecodeService
                .DecodeAsync(item.FilePath, item.ModifiedTicks, item.FileSize, ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(SelectedItem, item))
            {
                PreviewImage = image;
                if (image is null)
                {
                    IsPhotoPreviewVisible = false;
                    IsEmptyPreviewVisible = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> SaveItemAsync(MediaItemViewModel item, string? rawDraft, bool isAutoSave)
    {
        string? normalized = TiffExifCodec.NormalizeComment(rawDraft);
        MediaWriteResult result = await _videoPlayerController.ExecuteWithReleasedHandleAsync(
            item.FilePath,
            () => Task.Run(() => _commentService.WriteComment(item.FilePath, normalized)));

        if (!result.Success)
        {
            string msg = result.ErrorMessage ?? "Failed to write comment.";
            StatusMessage = $"Error saving {item.FileName}: {msg}";
            ShowErrorMessage?.Invoke($"Could not save comment to \"{item.FileName}\":\n\n{msg}");
            return false;
        }

        item.Comment = normalized;
        item.IsCommentLoaded = true;
        item.IsDirty = false;
        if (result.NewFileSize > 0)
        {
            item.FileSize = result.NewFileSize;
        }

        try
        {
            FileInfo info = new(item.FilePath);
            item.DateModifiedLocal = info.LastWriteTime;
            item.DateCreatedLocal = info.CreationTime;
            item.ModifiedTicks = info.LastWriteTimeUtc.Ticks;
        }
        catch
        {
        }

        if (ReferenceEquals(SelectedItem, item))
        {
            SetDraftSilently(ToEditorText(normalized));
            UpdateRevertState();
            OnPropertyChanged(nameof(FileMetadataSummary));
        }

        NotedCount = Items.Count(i => i.HasComment);
        OnPropertyChanged(nameof(FolderSummaryText));
        OnPropertyChanged(nameof(BulkSelectionSummary));
        OnPropertyChanged(nameof(BulkTotalSizeText));
        if (CommentFilter != CommentFilter.All || SortField == SortField.HasComment)
        {
            RefreshFilteredView();
        }

        StatusMessage = isAutoSave
            ? $"Auto-saved {item.FileName} · Timestamps preserved"
            : $"Saved {item.FileName} · Timestamps preserved";
        return true;
    }

    [RelayCommand]
    private void OpenFolder() => RequestFolderPicker?.Invoke(CurrentFolderPath);

    [RelayCommand]
    private async Task OpenRecentFolderAsync(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            await OpenFolderAsync(path);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!string.IsNullOrWhiteSpace(CurrentFolderPath))
        {
            await OpenFolderAsync(CurrentFolderPath, SelectedItem?.FilePath);
        }
    }

    [RelayCommand]
    private async Task SaveCurrentAsync()
    {
        if (SelectedItem is not null)
        {
            await SaveItemAsync(SelectedItem, DraftComment, isAutoSave: false);
        }
    }

    [RelayCommand]
    private async Task SaveAndNextAsync()
    {
        if (SelectedItem is not null && IsDraftDirty)
        {
            if (!await SaveItemAsync(SelectedItem, DraftComment, isAutoSave: false))
            {
                return;
            }
        }
        await NavigateRelativeAsync(+1);
    }

    [RelayCommand]
    private async Task SaveAndPreviousAsync()
    {
        if (SelectedItem is not null && IsDraftDirty)
        {
            if (!await SaveItemAsync(SelectedItem, DraftComment, isAutoSave: false))
            {
                return;
            }
        }
        await NavigateRelativeAsync(-1);
    }

    [RelayCommand]
    private async Task NavigateNextAsync() => await NavigateRelativeAsync(+1);

    [RelayCommand]
    private async Task NavigatePreviousAsync() => await NavigateRelativeAsync(-1);

    private async Task NavigateRelativeAsync(int delta)
    {
        List<MediaItemViewModel> visible = FilteredItemsView.Cast<MediaItemViewModel>().ToList();
        if (visible.Count == 0)
        {
            return;
        }

        int currentIdx = SelectedItem is null ? -1 : visible.IndexOf(SelectedItem);
        int targetIdx = currentIdx < 0
            ? (delta > 0 ? 0 : visible.Count - 1)
            : Math.Clamp(currentIdx + delta, 0, visible.Count - 1);

        MediaItemViewModel target = visible[targetIdx];
        if (!ReferenceEquals(target, SelectedItem))
        {
            RequestSelectionSync?.Invoke(target);
            await HandleSelectionChangedAsync([target]);
        }
    }

    [RelayCommand]
    private async Task RevertCurrentAsync()
    {
        if (SelectedItem is null)
        {
            return;
        }

        if (IsDraftDirty)
        {
            SelectedItem.IsDirty = false;
            SetDraftSilently(ToEditorText(SelectedItem.Comment));
            UpdateRevertState();
            StatusMessage = $"Reverted unsaved edits for {SelectedItem.FileName}.";
            return;
        }

        if (TiffExifCodec.NormalizeComment(SelectedItem.Comment) != TiffExifCodec.NormalizeComment(_sessionOriginalComment))
        {
            await SaveItemAsync(SelectedItem, _sessionOriginalComment, isAutoSave: false);
            StatusMessage = $"Restored original comment for {SelectedItem.FileName}.";
        }
    }

    [RelayCommand]
    private async Task ClearCurrentAsync()
    {
        if (SelectedItem is null)
        {
            return;
        }

        SetDraftSilently(string.Empty);
        if (SaveMode == SaveMode.AutoSaveOnSwitch)
        {
            await SaveItemAsync(SelectedItem, null, isAutoSave: false);
        }
        else
        {
            OnDraftCommentChanged(string.Empty);
        }
    }

    [RelayCommand]
    private void ToggleSaveMode()
    {
        SaveMode = SaveMode == SaveMode.AutoSaveOnSwitch
            ? SaveMode.ExplicitSave
            : SaveMode.AutoSaveOnSwitch;
    }

    [RelayCommand]
    private void ToggleSortDirection() => SortDescending = !SortDescending;

    [RelayCommand]
    private void ToggleGridView() => IsGridView = !IsGridView;

    [RelayCommand]
    private void IncreaseFontSize() => EditorFontSize = Math.Min(28.0, EditorFontSize + 1.0);

    [RelayCommand]
    private void DecreaseFontSize() => EditorFontSize = Math.Max(11.0, EditorFontSize - 1.0);

    [RelayCommand]
    private void OpenFindReplace() => RequestFindReplaceDialog?.Invoke();

    public IReadOnlyList<MediaItemViewModel> GetItemsForScope(FindReplaceScope scope) => scope switch
    {
        FindReplaceScope.AllFiles => [.. Items],
        FindReplaceScope.FilteredFiles => FilteredItemsView.Cast<MediaItemViewModel>().ToList(),
        FindReplaceScope.SelectedFiles => [.. _selectedItems],
        _ => [.. Items]
    };

    public void NotifyItemsExternallyUpdated(IReadOnlyCollection<MediaItemViewModel> updatedItems)
    {
        if (SelectedItem is not null && updatedItems.Contains(SelectedItem))
        {
            _sessionOriginalComment = SelectedItem.Comment;
            SetDraftSilently(ToEditorText(SelectedItem.Comment));
            UpdateRevertState();
            OnPropertyChanged(nameof(FileMetadataSummary));
        }
        else if (IsBulkMode && !_isBulkTextUserModified && _selectedItems.Any(updatedItems.Contains))
        {
            _ = LoadSharedBulkCommentAsync([.. _selectedItems]);
        }

        NotedCount = Items.Count(i => i.HasComment);
        OnPropertyChanged(nameof(FolderSummaryText));
        OnPropertyChanged(nameof(BulkSelectionSummary));
        OnPropertyChanged(nameof(BulkTotalSizeText));
        if (CommentFilter != CommentFilter.All || SortField == SortField.HasComment || !string.IsNullOrWhiteSpace(SearchText))
        {
            RefreshFilteredView();
        }
    }

    public async Task SelectItemAsync(MediaItemViewModel item)
    {
        if (!Items.Contains(item))
        {
            return;
        }
        RequestSelectionSync?.Invoke(item);
        await HandleSelectionChangedAsync([item]);
    }

    [RelayCommand]
    private void OpenInExplorer()
    {
        if (SelectedItem is not null && File.Exists(SelectedItem.FilePath))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{SelectedItem.FilePath}\"")
            {
                UseShellExecute = true
            });
        }
    }

    [RelayCommand]
    private void OpenExternal()
    {
        if (SelectedItem is not null && File.Exists(SelectedItem.FilePath))
        {
            Process.Start(new ProcessStartInfo(SelectedItem.FilePath)
            {
                UseShellExecute = true
            });
        }
    }

    [RelayCommand]
    private async Task ApplyBulkEditAsync() =>
        await ExecuteBulkOperationAsync(BulkMode, BulkText, ResolveBulkSeparator());

    [RelayCommand]
    private async Task ClearBulkCommentsAsync()
    {
        if (IsBulkBusy || _selectedItems.Count == 0)
        {
            return;
        }

        if (ConfirmBulkClearAsync is not null && !await ConfirmBulkClearAsync(_selectedItems.Count))
        {
            return;
        }

        await ExecuteBulkOperationAsync(BulkEditMode.Clear, null, "\n");
    }

    private async Task ExecuteBulkOperationAsync(BulkEditMode mode, string? text, string separator)
    {
        if (IsBulkBusy || _selectedItems.Count == 0)
        {
            return;
        }

        List<MediaItemViewModel> targets = [.. _selectedItems];
        List<string> targetPaths = targets.Select(t => t.FilePath).ToList();

        _bulkCts?.Cancel();
        _bulkCts?.Dispose();
        _bulkCts = new CancellationTokenSource();
        CancellationToken ct = _bulkCts.Token;

        IsBulkBusy = true;
        BulkProgressValue = 0;
        BulkProgressMax = targetPaths.Count;
        BulkStatusMessage = $"Updating {targetPaths.Count} files...";

        IProgress<BulkEditProgress> progress = new Progress<BulkEditProgress>(p =>
        {
            BulkProgressValue = p.Completed;
            BulkProgressMax = Math.Max(1, p.Total);
            if (!string.IsNullOrEmpty(p.CurrentFileName))
            {
                BulkStatusMessage = $"Updating {p.Completed + 1}/{p.Total}: {p.CurrentFileName}";
            }
        });

        try
        {
            BulkEditSummary summary = await _commentService.BulkApplyCommentAsync(
                targetPaths,
                mode,
                text,
                separator,
                writeWrapper: (path, action) => _videoPlayerController.ExecuteWithReleasedHandleAsync(path, action),
                progress: progress,
                cancellationToken: ct);

            // Refresh in-memory comment metadata for updated items
            List<(MediaItemViewModel Item, string? Comment, long Size)> refreshed = await Task.Run(() =>
            {
                List<(MediaItemViewModel, string?, long)> list = new(targets.Count);
                foreach (MediaItemViewModel item in targets)
                {
                    string? freshComment = _commentService.ReadComment(item.FilePath);
                    long freshSize = File.Exists(item.FilePath) ? new FileInfo(item.FilePath).Length : item.FileSize;
                    list.Add((item, freshComment, freshSize));
                }
                return list;
            }, ct);

            foreach (var (item, freshComment, freshSize) in refreshed)
            {
                item.Comment = freshComment;
                item.IsCommentLoaded = true;
                item.IsDirty = false;
                item.FileSize = freshSize;
            }

            NotedCount = Items.Count(i => i.HasComment);
            OnPropertyChanged(nameof(FolderSummaryText));
            OnPropertyChanged(nameof(BulkSelectionSummary));
            OnPropertyChanged(nameof(BulkTotalSizeText));
            RefreshFilteredView();

            if (summary.Failed == 0 && summary.Succeeded > 0)
            {
                if (mode == BulkEditMode.Clear)
                {
                    SetBulkTextSilently(string.Empty);
                }
                else
                {
                    _isBulkTextUserModified = false;
                }
            }

            BulkStatusMessage = summary.Failed == 0
                ? $"Updated {summary.Succeeded} files · Timestamps preserved."
                : $"Updated {summary.Succeeded}, failed {summary.Failed} ({summary.Errors[0].ErrorMessage}).";
            StatusMessage = BulkStatusMessage;
        }
        catch (OperationCanceledException)
        {
            BulkStatusMessage = "Bulk update cancelled.";
        }
        finally
        {
            IsBulkBusy = false;
        }
    }

    [RelayCommand]
    private void CancelBulkEdit() => _bulkCts?.Cancel();

    partial void OnBulkModeChanged(BulkEditMode value)
    {
        OnPropertyChanged(nameof(IsBulkSeparatorVisible));
        OnPropertyChanged(nameof(IsBulkTextEnabled));
    }

    private async Task LoadSharedBulkCommentAsync(IReadOnlyList<MediaItemViewModel> selection)
    {
        if (selection.Count <= 1)
        {
            return;
        }

        _bulkLoadCts?.Cancel();
        _bulkLoadCts?.Dispose();
        _bulkLoadCts = new CancellationTokenSource();
        CancellationToken ct = _bulkLoadCts.Token;

        List<MediaItemViewModel> unloaded = selection.Where(i => !i.IsCommentLoaded).ToList();
        if (unloaded.Count > 0)
        {
            BulkStatusMessage = $"Loading comments for {selection.Count} selected items...";
            List<(MediaItemViewModel Item, string? Comment, TimeSpan? Duration)> loaded;
            try
            {
                loaded = await Task.Run(() =>
                {
                    List<(MediaItemViewModel, string?, TimeSpan?)> results = new(unloaded.Count);
                    foreach (MediaItemViewModel item in unloaded)
                    {
                        ct.ThrowIfCancellationRequested();
                        string? comment = _commentService.ReadComment(item.FilePath);
                        TimeSpan? duration = item.IsVideo ? VideoDurationReader.ReadDuration(item.FilePath) : null;
                        results.Add((item, comment, duration));
                    }
                    return results;
                }, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            foreach (var (item, comment, duration) in loaded)
            {
                item.Comment = comment;
                item.Duration ??= duration;
                item.IsCommentLoaded = true;
            }

            NotedCount = Items.Count(i => i.HasComment);
            OnPropertyChanged(nameof(FolderSummaryText));
            OnPropertyChanged(nameof(BulkSelectionSummary));
        }

        if (ct.IsCancellationRequested ||
            !IsBulkMode ||
            _isBulkTextUserModified ||
            _selectedItems.Count != selection.Count ||
            !_selectedItems.SequenceEqual(selection))
        {
            return;
        }

        string? first = TiffExifCodec.NormalizeComment(selection[0].Comment);
        bool allEqual = true;
        bool anyNonEmpty = first is not null;
        for (int i = 1; i < selection.Count; i++)
        {
            string? current = TiffExifCodec.NormalizeComment(selection[i].Comment);
            if (current is not null)
            {
                anyNonEmpty = true;
            }
            if (!string.Equals(first, current, StringComparison.Ordinal))
            {
                allEqual = false;
            }
        }

        if (allEqual && first is not null)
        {
            SetBulkTextSilently(ToEditorText(first));
            BulkMode = BulkEditMode.Replace;
            BulkStatusMessage = $"All {selection.Count} selected files share the same comment.";
        }
        else if (anyNonEmpty)
        {
            SetBulkTextSilently(string.Empty);
            BulkStatusMessage = $"Selected {selection.Count} files have different comments.";
        }
        else
        {
            SetBulkTextSilently(string.Empty);
            BulkStatusMessage = $"Ready to bulk-edit {selection.Count} selected items.";
        }
    }

    private void SetBulkTextSilently(string value)
    {
        _suppressBulkDirty = true;
        BulkText = value;
        _isBulkTextUserModified = false;
        _suppressBulkDirty = false;
        OnPropertyChanged(nameof(BulkStatsText));
    }

    partial void OnBulkTextChanged(string value)
    {
        if (!_suppressBulkDirty)
        {
            _isBulkTextUserModified = true;
        }
        OnPropertyChanged(nameof(BulkStatsText));
    }

    private string ResolveBulkSeparator() => BulkSeparatorPreset switch
    {
        "New line (\\n)" => "\n",
        "Blank line (\\n\\n)" => "\n\n",
        "Space" => " ",
        "Comma (, )" => ", ",
        "Custom" => BulkCustomSeparator.Replace("\\n", "\n", StringComparison.Ordinal),
        _ => "\n"
    };

    partial void OnDraftCommentChanged(string value)
    {
        if (_suppressDraftDirty || SelectedItem is null)
        {
            return;
        }

        string? draftNorm = TiffExifCodec.NormalizeComment(value);
        string? savedNorm = TiffExifCodec.NormalizeComment(SelectedItem.Comment);
        IsDraftDirty = !string.Equals(draftNorm, savedNorm, StringComparison.Ordinal);
        SelectedItem.IsDirty = IsDraftDirty;
        UpdateRevertState();
        OnPropertyChanged(nameof(DraftStatsText));
    }

    partial void OnSearchTextChanged(string value) => RefreshFilteredView();
    partial void OnCommentFilterChanged(CommentFilter value) => RefreshFilteredView();
    partial void OnMediaTypeFilterChanged(MediaTypeFilter value) => RefreshFilteredView();
    partial void OnIncludeSubfoldersChanged(bool value) => _ = RefreshAsync();

    partial void OnSortFieldChanged(SortField value)
    {
        ApplySort();
        _settingsService.Save(SnapshotSettings());
    }

    partial void OnSortDescendingChanged(bool value)
    {
        ApplySort();
        _settingsService.Save(SnapshotSettings());
    }

    partial void OnIsGridViewChanged(bool value) => _settingsService.Save(SnapshotSettings());

    partial void OnSaveModeChanged(SaveMode value)
    {
        OnPropertyChanged(nameof(IsAutoSaveEnabled));
        _settingsService.Save(SnapshotSettings());
    }

    partial void OnThemePreferenceChanged(AppThemePreference value)
    {
        ApplyTheme(value);
        _settingsService.Save(SnapshotSettings());
    }

    partial void OnPreviewPlacementChanged(PreviewPlacement value)
    {
        OnPropertyChanged(nameof(IsPreviewEnabled));
        RequestLayoutRefresh?.Invoke();
        _settingsService.Save(SnapshotSettings());

        if (value == PreviewPlacement.Hidden)
        {
            _previewCts?.Cancel();
            _videoPlayerController.StopAndDetachMedia();
            PreviewImage = null;
            IsPhotoPreviewVisible = false;
            IsVideoPreviewVisible = false;
            IsEmptyPreviewVisible = false;
        }
        else if (SelectedItem is not null && !IsBulkMode)
        {
            _ = LoadPreviewAsync(SelectedItem);
        }
        else
        {
            IsEmptyPreviewVisible = true;
        }
    }

    partial void OnIsSpellCheckEnabledChanged(bool value)
    {
        _settingsService.Save(SnapshotSettings());
        RequestSpellCheckRedraw?.Invoke();
    }

    partial void OnGridFileNameMaxLinesChanged(int value) => _settingsService.Save(SnapshotSettings());

    partial void OnBulkSeparatorPresetChanged(string value) => OnPropertyChanged(nameof(IsCustomBulkSeparator));

    private void SetDraftSilently(string value)
    {
        _suppressDraftDirty = true;
        DraftComment = value;
        IsDraftDirty = false;
        if (SelectedItem is not null)
        {
            SelectedItem.IsDirty = false;
        }
        _suppressDraftDirty = false;
        OnPropertyChanged(nameof(DraftStatsText));
    }

    private void UpdateRevertState()
    {
        if (SelectedItem is null)
        {
            CanRevert = false;
            return;
        }
        CanRevert = IsDraftDirty || !string.Equals(
            TiffExifCodec.NormalizeComment(SelectedItem.Comment),
            TiffExifCodec.NormalizeComment(_sessionOriginalComment),
            StringComparison.Ordinal);
    }

    private static string ToEditorText(string? comment) =>
        string.IsNullOrEmpty(comment)
            ? string.Empty
            : TiffExifCodec.NormalizeLineEndings(comment)!
                .Replace("\n", Environment.NewLine, StringComparison.Ordinal);

    private bool FilterPredicate(object obj)
    {
        if (obj is not MediaItemViewModel item)
        {
            return false;
        }

        if (MediaTypeFilter == MediaTypeFilter.Photos && !item.IsPhoto)
        {
            return false;
        }
        if (MediaTypeFilter == MediaTypeFilter.Videos && !item.IsVideo)
        {
            return false;
        }

        if (CommentFilter == CommentFilter.WithComment && !item.HasComment)
        {
            return false;
        }
        if (CommentFilter == CommentFilter.WithoutComment && item.HasComment)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            string query = SearchText.Trim();
            bool nameMatch = item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase);
            bool commentMatch = !string.IsNullOrEmpty(item.Comment) &&
                                item.Comment.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (!nameMatch && !commentMatch)
            {
                return false;
            }
        }

        return true;
    }

    private void RefreshFilteredView()
    {
        FilteredItemsView.Refresh();
        VisibleCount = FilteredItemsView.Cast<object>().Count();
        OnPropertyChanged(nameof(FolderSummaryText));
    }

    private void ApplySort()
    {
        if (FilteredItemsView is ListCollectionView lcv)
        {
            lcv.CustomSort = new MediaItemComparer(SortField, SortDescending);
        }
        VisibleCount = FilteredItemsView.Cast<object>().Count();
        OnPropertyChanged(nameof(FolderSummaryText));
    }

    private static void ApplyTheme(AppThemePreference theme)
    {
        if (Application.Current is null) return;
        Application.Current.ThemeMode = theme switch
        {
            AppThemePreference.Dark => ThemeMode.Dark,
            AppThemePreference.Light => ThemeMode.Light,
            _ => ThemeMode.System
        };
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int unit = 0;
        while (val >= 1024.0 && unit < units.Length - 1)
        {
            val /= 1024.0;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{val:0.##} {units[unit]}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _bulkCts?.Cancel();
        _bulkCts?.Dispose();
        _bulkLoadCts?.Cancel();
        _bulkLoadCts?.Dispose();
        _settingsService.Save(SnapshotSettings());
        _videoPlayerController.Dispose();
    }

    private sealed class MediaItemComparer(SortField field, bool descending) : IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is not MediaItemViewModel a || y is not MediaItemViewModel b)
            {
                return 0;
            }

            int result = field switch
            {
                SortField.Name => NaturalSortComparer.Instance.Compare(a.FileName, b.FileName),
                SortField.DateModified => a.DateModifiedLocal.CompareTo(b.DateModifiedLocal),
                SortField.DateCreated => a.DateCreatedLocal.CompareTo(b.DateCreatedLocal),
                SortField.FileSize => a.FileSize.CompareTo(b.FileSize),
                SortField.Format => string.Compare(a.ExtensionLabel, b.ExtensionLabel, StringComparison.OrdinalIgnoreCase),
                SortField.HasComment => b.HasComment.CompareTo(a.HasComment),
                _ => 0
            };

            if (result == 0)
            {
                result = NaturalSortComparer.Instance.Compare(a.FileName, b.FileName);
            }

            return descending ? -result : result;
        }
    }
}
