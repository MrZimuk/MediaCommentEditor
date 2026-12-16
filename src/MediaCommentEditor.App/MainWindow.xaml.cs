using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaCommentEditor.App.Dialogs;
using MediaCommentEditor.App.ViewModels;
using MediaCommentEditor.Core.Models;
using Microsoft.Win32;

namespace MediaCommentEditor.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _isSyncingSelection;
    private bool _allowCloseAfterCommit;
    private PreviewPlacement? _appliedPlacement;
    private bool _commentRedrawPending;
    private bool _bulkRedrawPending;
    private FindReplaceDialog? _findReplaceDialog;
    private FindReplaceViewModel? _findReplaceViewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        Width = _viewModel.WindowWidth;
        Height = _viewModel.WindowHeight;
        if (_viewModel.IsWindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        _viewModel.RequestFolderPicker = ShowFolderPicker;
        _viewModel.RequestSelectionSync = SyncListSelection;
        _viewModel.RequestLayoutRefresh = ApplyPaneLayout;
        _viewModel.RequestSpellCheckRedraw = RefreshEditorSpellCheckVisuals;
        _viewModel.RequestFindReplaceDialog = ShowFindReplaceDialog;
        _viewModel.ConfirmUnsavedChangesAsync = ShowUnsavedChangesPromptAsync;
        _viewModel.ConfirmBulkClearAsync = count => Task.FromResult(
            MessageBox.Show(
                this,
                $"Clear embedded comments from {count} selected files?",
                "Clear Comments",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes);
        _viewModel.ShowErrorMessage = msg =>
            MessageBox.Show(this, msg, "MediaCommentEditor", MessageBoxButton.OK, MessageBoxImage.Error);

        ApplyPaneLayout();
    }

    private void RefreshEditorSpellCheckVisuals()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (CommentTextBox.IsVisible)
            {
                _commentRedrawPending = false;
                ForceRedrawTextBox(CommentTextBox);
            }
            else
            {
                _commentRedrawPending = true;
            }

            if (BulkTextBox.IsVisible)
            {
                _bulkRedrawPending = false;
                ForceRedrawTextBox(BulkTextBox);
            }
            else
            {
                _bulkRedrawPending = true;
            }
        });
    }

    private void EditorTextBox_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not TextBox textBox)
        {
            return;
        }

        if (ReferenceEquals(textBox, CommentTextBox) && _commentRedrawPending)
        {
            _commentRedrawPending = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ForceRedrawTextBox(CommentTextBox));
        }
        else if (ReferenceEquals(textBox, BulkTextBox) && _bulkRedrawPending)
        {
            _bulkRedrawPending = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ForceRedrawTextBox(BulkTextBox));
        }
    }

    private static void ForceRedrawTextBox(TextBox textBox)
    {
        if (!textBox.IsVisible)
        {
            return;
        }

        int textLen = textBox.Text?.Length ?? 0;
        int selectionStart = Math.Clamp(textBox.SelectionStart, 0, textLen);
        int selectionLength = Math.Clamp(textBox.SelectionLength, 0, textLen - selectionStart);
        double verticalOffset = textBox.VerticalOffset;
        TextWrapping originalWrapping = textBox.TextWrapping;

        textBox.TextWrapping = originalWrapping == TextWrapping.Wrap
            ? TextWrapping.NoWrap
            : TextWrapping.Wrap;
        textBox.UpdateLayout();
        textBox.TextWrapping = originalWrapping;
        textBox.UpdateLayout();

        textBox.Select(selectionStart, selectionLength);
        textBox.ScrollToVerticalOffset(verticalOffset);
    }

    private void ApplyPaneLayout()
    {
        SaveCurrentPaneWidths();

        PreviewPlacement placement = _viewModel.PreviewPlacement;
        double filesWidth = Math.Max(200.0, _viewModel.LeftPaneWidth);
        double editorWidth = Math.Max(240.0, _viewModel.RightPaneWidth);

        PreviewPane.Visibility = placement == PreviewPlacement.Hidden
            ? Visibility.Collapsed
            : Visibility.Visible;

        switch (placement)
        {
            case PreviewPlacement.Left:
                SetStarColumn(Col0, 240.0);
                SetSplitterColumn(SplitCol1, Splitter1, visible: true);
                SetPixelColumn(Col2, filesWidth, 200.0);
                SetSplitterColumn(SplitCol3, Splitter2, visible: true);
                SetPixelColumn(Col4, editorWidth, 240.0);

                Grid.SetColumn(PreviewPane, 0);
                Grid.SetColumn(FilesPane, 2);
                Grid.SetColumn(EditorPane, 4);
                break;

            case PreviewPlacement.Right:
                SetPixelColumn(Col0, filesWidth, 200.0);
                SetSplitterColumn(SplitCol1, Splitter1, visible: true);
                SetPixelColumn(Col2, editorWidth, 240.0);
                SetSplitterColumn(SplitCol3, Splitter2, visible: true);
                SetStarColumn(Col4, 240.0);

                Grid.SetColumn(FilesPane, 0);
                Grid.SetColumn(EditorPane, 2);
                Grid.SetColumn(PreviewPane, 4);
                break;

            case PreviewPlacement.Hidden:
                SetStarColumn(Col0, 220.0);
                SetSplitterColumn(SplitCol1, Splitter1, visible: true);
                SetPixelColumn(Col2, editorWidth, 240.0);
                SetSplitterColumn(SplitCol3, Splitter2, visible: false);
                Col4.MinWidth = 0;
                Col4.Width = new GridLength(0, GridUnitType.Pixel);

                Grid.SetColumn(FilesPane, 0);
                Grid.SetColumn(EditorPane, 2);
                Grid.SetColumn(PreviewPane, 4);
                break;

            case PreviewPlacement.Center:
            default:
                SetPixelColumn(Col0, filesWidth, 200.0);
                SetSplitterColumn(SplitCol1, Splitter1, visible: true);
                SetStarColumn(Col2, 240.0);
                SetSplitterColumn(SplitCol3, Splitter2, visible: true);
                SetPixelColumn(Col4, editorWidth, 240.0);

                Grid.SetColumn(FilesPane, 0);
                Grid.SetColumn(PreviewPane, 2);
                Grid.SetColumn(EditorPane, 4);
                break;
        }

        _appliedPlacement = placement;
    }

    private ColumnDefinition? GetPaneColumn(FrameworkElement pane)
    {
        int colIndex = Grid.GetColumn(pane);
        return colIndex >= 0 && colIndex < WorkspaceGrid.ColumnDefinitions.Count
            ? WorkspaceGrid.ColumnDefinitions[colIndex]
            : null;
    }

    private void SaveCurrentPaneWidths()
    {
        if (_appliedPlacement is null || !IsLoaded || WindowState == WindowState.Minimized)
        {
            return;
        }

        if (_appliedPlacement != PreviewPlacement.Hidden &&
            GetPaneColumn(FilesPane)?.ActualWidth is double filesColWidth &&
            filesColWidth > 0)
        {
            _viewModel.LeftPaneWidth = filesColWidth;
        }

        if (GetPaneColumn(EditorPane)?.ActualWidth is double editorColWidth &&
            editorColWidth > 0)
        {
            _viewModel.RightPaneWidth = editorColWidth;
        }
    }

    private void SaveWindowGeometry()
    {
        if (!IsLoaded || WindowState == WindowState.Minimized)
        {
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            _viewModel.IsWindowMaximized = true;
            if (RestoreBounds != Rect.Empty &&
                RestoreBounds.Width >= MinWidth &&
                RestoreBounds.Height >= MinHeight)
            {
                _viewModel.WindowWidth = RestoreBounds.Width;
                _viewModel.WindowHeight = RestoreBounds.Height;
            }
        }
        else
        {
            _viewModel.IsWindowMaximized = false;
            if (ActualWidth >= MinWidth && ActualHeight >= MinHeight)
            {
                _viewModel.WindowWidth = ActualWidth;
                _viewModel.WindowHeight = ActualHeight;
            }
        }
    }

    private void Splitter_OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        SaveCurrentPaneWidths();
        _viewModel.SaveSettings();
    }

    private void Window_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        SaveWindowGeometry();

    private void Window_OnStateChanged(object? sender, EventArgs e) =>
        SaveWindowGeometry();

    private static void SetPixelColumn(ColumnDefinition col, double width, double minWidth)
    {
        col.MinWidth = minWidth;
        col.Width = new GridLength(width, GridUnitType.Pixel);
    }

    private static void SetStarColumn(ColumnDefinition col, double minWidth)
    {
        col.MinWidth = minWidth;
        col.Width = new GridLength(1, GridUnitType.Star);
    }

    private static void SetSplitterColumn(ColumnDefinition col, GridSplitter splitter, bool visible)
    {
        if (visible)
        {
            col.Width = new GridLength(5, GridUnitType.Pixel);
            splitter.Visibility = Visibility.Visible;
        }
        else
        {
            col.Width = new GridLength(0, GridUnitType.Pixel);
            splitter.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowFindReplaceDialog()
    {
        if (_findReplaceDialog is not null)
        {
            _findReplaceViewModel?.RefreshDefaultScope();
            if (_findReplaceDialog.WindowState == WindowState.Minimized)
            {
                _findReplaceDialog.WindowState = WindowState.Normal;
            }
            _findReplaceDialog.Activate();
            _findReplaceDialog.FocusFindBox();
            return;
        }

        _findReplaceViewModel = new FindReplaceViewModel(
            _viewModel,
            _viewModel.CommentService,
            _viewModel.VideoPlayer);

        _findReplaceDialog = new FindReplaceDialog(_findReplaceViewModel)
        {
            Owner = this
        };
        _findReplaceDialog.Closed += (_, _) =>
        {
            _findReplaceDialog = null;
            _findReplaceViewModel = null;
        };
        _findReplaceDialog.Show();
    }

    private void ShowFolderPicker(string? initialFolder)
    {
        OpenFolderDialog dialog = new()
        {
            Title = "Select Media Folder",
            Multiselect = false
        };
        if (!string.IsNullOrWhiteSpace(initialFolder))
        {
            dialog.InitialDirectory = initialFolder;
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _ = _viewModel.OpenFolderAsync(dialog.FolderName);
        }
    }

    private void SyncListSelection(MediaItemViewModel? item)
    {
        _isSyncingSelection = true;
        try
        {
            if (item is null)
            {
                MediaListBox.UnselectAll();
            }
            else
            {
                bool keepFocusInList = MediaListBox.IsKeyboardFocusWithin;
                MediaListBox.SelectedItem = item;
                MediaListBox.ScrollIntoView(item);

                if (keepFocusInList)
                {
                    if (MediaListBox.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
                    {
                        container.Focus();
                    }
                }
            }
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }

    private Task<UnsavedChangesChoice> ShowUnsavedChangesPromptAsync(string fileName)
    {
        MessageBoxResult res = MessageBox.Show(
            this,
            $"Save changes to comment for \"{fileName}\"?",
            "Unsaved Comment Changes",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        UnsavedChangesChoice choice = res switch
        {
            MessageBoxResult.Yes => UnsavedChangesChoice.Save,
            MessageBoxResult.No => UnsavedChangesChoice.Discard,
            _ => UnsavedChangesChoice.Cancel
        };
        return Task.FromResult(choice);
    }

    private async void MediaListBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSelection)
        {
            return;
        }

        List<MediaItemViewModel> selected = MediaListBox.SelectedItems.Cast<MediaItemViewModel>().ToList();
        await _viewModel.HandleSelectionChangedAsync(selected);
    }

    private void MediaItemContainer_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is MediaItemViewModel item)
        {
            item.EnsureThumbnailLoaded();
        }
    }

    private void RecentFoldersButton_Click(object sender, RoutedEventArgs e)
    {
        ContextMenu menu = new();
        if (_viewModel.RecentFolders.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "(No recent folders)", IsEnabled = false });
        }
        else
        {
            foreach (string folder in _viewModel.RecentFolders)
            {
                MenuItem item = new()
                {
                    Header = folder,
                    Command = _viewModel.OpenRecentFolderCommand,
                    CommandParameter = folder
                };
                menu.Items.Add(item);
            }
        }

        menu.PlacementTarget = RecentFoldersButton;
        menu.IsOpen = true;
    }

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e) =>
        _viewModel.SearchText = string.Empty;

    private void Window_OnDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void Window_OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            await _viewModel.OpenPathAsync(paths[0]);
        }
    }

    private async void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        ModifierKeys mods = Keyboard.Modifiers;

        if (mods == ModifierKeys.None && (e.Key == Key.Left || e.Key == Key.Right))
        {
            if (!IsFocusInsideHorizontalControl())
            {
                if (e.Key == Key.Right)
                {
                    await _viewModel.NavigateNextCommand.ExecuteAsync(null);
                }
                else
                {
                    await _viewModel.NavigatePreviousCommand.ExecuteAsync(null);
                }
                e.Handled = true;
                return;
            }
        }

        if (mods == ModifierKeys.Control && e.Key == Key.O)
        {
            _viewModel.OpenFolderCommand.Execute(null);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.None && e.Key == Key.F5)
        {
            await _viewModel.RefreshCommand.ExecuteAsync(null);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && e.Key == Key.F)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && e.Key == Key.H)
        {
            _viewModel.OpenFindReplaceCommand.Execute(null);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && e.Key == Key.S)
        {
            await _viewModel.SaveCurrentCommand.ExecuteAsync(null);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && e.Key == Key.Enter)
        {
            await _viewModel.SaveAndNextCommand.ExecuteAsync(null);
            e.Handled = true;
        }
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Enter)
        {
            await _viewModel.SaveAndPreviousCommand.ExecuteAsync(null);
            e.Handled = true;
        }
        else if ((mods == ModifierKeys.Alt && e.SystemKey == Key.Right) ||
                 (mods == ModifierKeys.Control && e.Key == Key.PageDown))
        {
            await _viewModel.NavigateNextCommand.ExecuteAsync(null);
            e.Handled = true;
        }
        else if ((mods == ModifierKeys.Alt && e.SystemKey == Key.Left) ||
                 (mods == ModifierKeys.Control && e.Key == Key.PageUp))
        {
            await _viewModel.NavigatePreviousCommand.ExecuteAsync(null);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && e.Key == Key.Space)
        {
            if (_viewModel.IsVideoPreviewVisible)
            {
                _viewModel.VideoPlayer.TogglePlayPause();
                e.Handled = true;
            }
        }
        else if (mods == ModifierKeys.Control && (e.Key == Key.OemPlus || e.Key == Key.Add))
        {
            _viewModel.IncreaseFontSizeCommand.Execute(null);
            e.Handled = true;
        }
        else if (mods == ModifierKeys.Control && (e.Key == Key.OemMinus || e.Key == Key.Subtract))
        {
            _viewModel.DecreaseFontSizeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static bool IsFocusInsideHorizontalControl()
    {
        if (Keyboard.FocusedElement is not DependencyObject current)
        {
            return false;
        }

        while (current is not null)
        {
            if (current is TextBoxBase or PasswordBox or ComboBox or Slider or ScrollBar)
            {
                return true;
            }
            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private async void Window_OnClosing(object? sender, CancelEventArgs e)
    {
        SaveCurrentPaneWidths();
        SaveWindowGeometry();

        if (_allowCloseAfterCommit || !_viewModel.IsDraftDirty)
        {
            _viewModel.SaveSettings();
            return;
        }

        e.Cancel = true;
        bool canClose = await _viewModel.TryCommitOrPromptPendingAsync();
        if (canClose)
        {
            _allowCloseAfterCommit = true;
            Close();
        }
    }
}
