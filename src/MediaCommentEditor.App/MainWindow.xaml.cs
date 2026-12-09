using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaCommentEditor.App.ViewModels;
using Microsoft.Win32;

namespace MediaCommentEditor.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _isSyncingSelection;
    private bool _allowCloseAfterCommit;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        LeftPaneColumn.Width = new GridLength(_viewModel.LeftPaneWidth, GridUnitType.Pixel);
        RightPaneColumn.Width = new GridLength(_viewModel.RightPaneWidth, GridUnitType.Pixel);

        _viewModel.RequestFolderPicker = ShowFolderPicker;
        _viewModel.RequestSelectionSync = SyncListSelection;
        _viewModel.ConfirmUnsavedChangesAsync = ShowUnsavedChangesPromptAsync;
        _viewModel.ShowErrorMessage = msg =>
            MessageBox.Show(this, msg, "MediaCommentEditor", MessageBoxButton.OK, MessageBoxImage.Error);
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
                MediaListBox.SelectedItem = item;
                MediaListBox.ScrollIntoView(item);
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

    private async void Window_OnClosing(object? sender, CancelEventArgs e)
    {
        _viewModel.LeftPaneWidth = LeftPaneColumn.ActualWidth > 0 ? LeftPaneColumn.ActualWidth : _viewModel.LeftPaneWidth;
        _viewModel.RightPaneWidth = RightPaneColumn.ActualWidth > 0 ? RightPaneColumn.ActualWidth : _viewModel.RightPaneWidth;

        if (_allowCloseAfterCommit || !_viewModel.IsDraftDirty)
        {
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
