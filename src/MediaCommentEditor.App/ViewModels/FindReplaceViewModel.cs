using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaCommentEditor.App.Services;
using MediaCommentEditor.Core.Metadata;
using MediaCommentEditor.Core.Models;
using MediaCommentEditor.Core.Services;

namespace MediaCommentEditor.App.ViewModels;

public sealed partial class FindReplaceMatchItemViewModel : ObservableObject
{
    public FindReplaceMatchItemViewModel(
        MediaItemViewModel mediaItem,
        FindReplaceMatchResult result)
    {
        MediaItem = mediaItem;
        MatchCount = result.MatchCount;
        OriginalComment = result.OriginalComment;
        ReplacedComment = result.ReplacedComment;
        BeforeSnippet = result.BeforeSnippet;
        AfterSnippet = result.AfterSnippet;
    }

    public MediaItemViewModel MediaItem { get; }
    public string FileName => MediaItem.FileName;
    public string ExtensionLabel => MediaItem.ExtensionLabel;
    public int MatchCount { get; }
    public string MatchBadgeText => MatchCount == 1 ? "1 match" : $"{MatchCount} matches";
    public string OriginalComment { get; }
    public string ReplacedComment { get; }
    public string BeforeSnippet { get; }
    public string AfterSnippet { get; }

    [ObservableProperty]
    private bool _isChecked = true;
}

public sealed partial class FindReplaceViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _mainViewModel;
    private readonly MediaCommentService _commentService;
    private readonly VideoPlayerController _videoPlayerController;
    private CancellationTokenSource? _opCts;

    public FindReplaceViewModel(
        MainViewModel mainViewModel,
        MediaCommentService commentService,
        VideoPlayerController videoPlayerController)
    {
        _mainViewModel = mainViewModel;
        _commentService = commentService;
        _videoPlayerController = videoPlayerController;
        RefreshDefaultScope();
    }

    public ObservableCollection<FindReplaceMatchItemViewModel> Matches { get; } = [];
    public IReadOnlyList<FindReplaceScope> Scopes { get; } = Enum.GetValues<FindReplaceScope>();

    [ObservableProperty]
    private string _findText = string.Empty;

    [ObservableProperty]
    private string _replaceText = string.Empty;

    [ObservableProperty]
    private bool _matchCase;

    [ObservableProperty]
    private bool _wholeWord;

    [ObservableProperty]
    private bool _useRegex;

    [ObservableProperty]
    private FindReplaceScope _scope = FindReplaceScope.AllFiles;

    [ObservableProperty]
    private string? _validationError;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private int _progressValue;

    [ObservableProperty]
    private int _progressMax = 1;

    [ObservableProperty]
    private string _statusMessage = "Enter text and click Find All to preview matches.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReplaceChecked))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private int _checkedFileCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private int _totalMatchCount;

    public bool CanReplaceChecked => !IsBusy && CheckedFileCount > 0;

    public string SummaryText => Matches.Count == 0
        ? "No matches queued"
        : $"{TotalMatchCount} matches in {Matches.Count} files · {CheckedFileCount} checked";

    public void RefreshDefaultScope()
    {
        Scope = _mainViewModel.SelectedCount > 1
            ? FindReplaceScope.SelectedFiles
            : FindReplaceScope.AllFiles;
    }

    [RelayCommand]
    private async Task FindAllAsync()
    {
        if (IsBusy) return;
        if (!await _mainViewModel.TryCommitOrPromptPendingAsync())
        {
            return;
        }

        FindReplaceOptions options = new(FindText, ReplaceText, MatchCase, WholeWord, UseRegex);
        if (!CommentFindReplaceEngine.TryCompile(options, out Regex? regex, out string? error) || regex is null)
        {
            ValidationError = error;
            return;
        }
        ValidationError = null;

        IReadOnlyList<MediaItemViewModel> targets = _mainViewModel.GetItemsForScope(Scope);
        ClearMatches();

        if (targets.Count == 0)
        {
            StatusMessage = Scope == FindReplaceScope.SelectedFiles
                ? "No files selected."
                : "No files in current scope.";
            return;
        }

        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        CancellationToken ct = _opCts.Token;

        IsBusy = true;
        OnPropertyChanged(nameof(CanReplaceChecked));
        ProgressValue = 0;
        ProgressMax = targets.Count;
        StatusMessage = $"Searching {targets.Count} files...";

        try
        {
            List<FindReplaceMatchItemViewModel> found = [];
            List<(MediaItemViewModel Item, string? Comment)> loadedComments = [];

            await Task.Run(() =>
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    MediaItemViewModel item = targets[i];
                    string? comment = item.IsCommentLoaded
                        ? item.Comment
                        : _commentService.ReadComment(item.FilePath);

                    if (!item.IsCommentLoaded)
                    {
                        loadedComments.Add((item, comment));
                    }

                    FindReplaceMatchResult? eval = CommentFindReplaceEngine.Evaluate(comment, regex, options);
                    if (eval is not null)
                    {
                        found.Add(new FindReplaceMatchItemViewModel(item, eval));
                    }

                    if ((i & 15) == 0 || i == targets.Count - 1)
                    {
                        int completed = i + 1;
                        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => ProgressValue = completed);
                    }
                }
            }, ct);

            if (loadedComments.Count > 0)
            {
                foreach (var (item, comment) in loadedComments)
                {
                    item.Comment = comment;
                    item.IsCommentLoaded = true;
                }
                _mainViewModel.NotifyItemsExternallyUpdated([]);
            }

            foreach (FindReplaceMatchItemViewModel match in found)
            {
                match.PropertyChanged += OnMatchItemPropertyChanged;
                Matches.Add(match);
            }

            RecalculateCounts();
            StatusMessage = Matches.Count == 0
                ? $"No matches found across {targets.Count} files."
                : $"Found {TotalMatchCount} matches in {Matches.Count} files.";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Search cancelled.";
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanReplaceChecked));
        }
    }

    [RelayCommand]
    private async Task ReplaceCheckedAsync()
    {
        if (IsBusy) return;
        List<FindReplaceMatchItemViewModel> checkedItems = Matches.Where(m => m.IsChecked).ToList();
        if (checkedItems.Count == 0)
        {
            return;
        }

        if (!await _mainViewModel.TryCommitOrPromptPendingAsync())
        {
            return;
        }

        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        CancellationToken ct = _opCts.Token;

        IsBusy = true;
        OnPropertyChanged(nameof(CanReplaceChecked));
        ProgressValue = 0;
        ProgressMax = checkedItems.Count;

        int succeeded = 0;
        int replacedMatches = 0;
        List<string> errors = [];
        List<MediaItemViewModel> updatedMediaItems = [];
        List<FindReplaceMatchItemViewModel> completedRows = [];

        try
        {
            for (int i = 0; i < checkedItems.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                FindReplaceMatchItemViewModel row = checkedItems[i];
                MediaItemViewModel media = row.MediaItem;
                StatusMessage = $"Replacing {i + 1}/{checkedItems.Count}: {row.FileName}";

                MediaWriteResult writeResult = await _videoPlayerController.ExecuteWithReleasedHandleAsync(
                    media.FilePath,
                    () => Task.Run(() => _commentService.WriteComment(media.FilePath, row.ReplacedComment), ct));

                if (writeResult.Success)
                {
                    succeeded++;
                    replacedMatches += row.MatchCount;
                    media.Comment = TiffExifCodec.NormalizeComment(row.ReplacedComment);
                    media.IsCommentLoaded = true;
                    media.IsDirty = false;
                    if (writeResult.NewFileSize > 0)
                    {
                        media.FileSize = writeResult.NewFileSize;
                    }
                    try
                    {
                        FileInfo fi = new(media.FilePath);
                        media.DateModifiedLocal = fi.LastWriteTime;
                        media.DateCreatedLocal = fi.CreationTime;
                        media.ModifiedTicks = fi.LastWriteTimeUtc.Ticks;
                    }
                    catch
                    {
                    }

                    updatedMediaItems.Add(media);
                    completedRows.Add(row);
                }
                else
                {
                    errors.Add($"{row.FileName}: {writeResult.ErrorMessage ?? "Write failed"}");
                }

                ProgressValue = i + 1;
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"Cancelled after updating {succeeded} files.";
        }
        finally
        {
            foreach (FindReplaceMatchItemViewModel row in completedRows)
            {
                row.PropertyChanged -= OnMatchItemPropertyChanged;
                Matches.Remove(row);
            }

            if (updatedMediaItems.Count > 0)
            {
                _mainViewModel.NotifyItemsExternallyUpdated(updatedMediaItems);
            }

            RecalculateCounts();
            IsBusy = false;
            OnPropertyChanged(nameof(CanReplaceChecked));

            if (errors.Count > 0)
            {
                StatusMessage = $"Replaced {succeeded} files ({replacedMatches} matches), {errors.Count} failed: {errors[0]}";
            }
            else if (succeeded > 0)
            {
                StatusMessage = $"Replaced {replacedMatches} matches across {succeeded} files · Timestamps preserved.";
            }
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (FindReplaceMatchItemViewModel m in Matches)
        {
            m.IsChecked = true;
        }
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (FindReplaceMatchItemViewModel m in Matches)
        {
            m.IsChecked = false;
        }
    }

    [RelayCommand]
    private void CancelOperation() => _opCts?.Cancel();

    public async Task JumpToMatchAsync(FindReplaceMatchItemViewModel? item)
    {
        if (item is not null)
        {
            await _mainViewModel.SelectItemAsync(item.MediaItem);
        }
    }

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanReplaceChecked));

    private void OnMatchItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FindReplaceMatchItemViewModel.IsChecked))
        {
            RecalculateCounts();
        }
    }

    private void ClearMatches()
    {
        foreach (FindReplaceMatchItemViewModel m in Matches)
        {
            m.PropertyChanged -= OnMatchItemPropertyChanged;
        }
        Matches.Clear();
        RecalculateCounts();
    }

    private void RecalculateCounts()
    {
        int checkedCount = 0;
        int totalMatches = 0;
        foreach (FindReplaceMatchItemViewModel m in Matches)
        {
            if (m.IsChecked) checkedCount++;
            totalMatches += m.MatchCount;
        }
        CheckedFileCount = checkedCount;
        TotalMatchCount = totalMatches;
        OnPropertyChanged(nameof(SummaryText));
    }

    public void Dispose()
    {
        _opCts?.Cancel();
        _opCts?.Dispose();
        ClearMatches();
    }
}
