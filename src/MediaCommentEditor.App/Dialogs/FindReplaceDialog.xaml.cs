using System.Windows;
using System.Windows.Input;
using MediaCommentEditor.App.ViewModels;

namespace MediaCommentEditor.App.Dialogs;

public partial class FindReplaceDialog : Window
{
    private readonly FindReplaceViewModel _viewModel;

    public FindReplaceDialog(FindReplaceViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += (_, _) =>
        {
            FindTextBox.Focus();
            FindTextBox.SelectAll();
        };
    }

    public void FocusFindBox()
    {
        FindTextBox.Focus();
        FindTextBox.SelectAll();
    }

    private async void MatchesListBox_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (MatchesListBox.SelectedItem is FindReplaceMatchItemViewModel match)
        {
            await _viewModel.JumpToMatchAsync(match);
        }
    }

    private async void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
        {
            await _viewModel.FindAllCommand.ExecuteAsync(null);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Escape)
        {
            if (_viewModel.IsBusy)
            {
                _viewModel.CancelOperationCommand.Execute(null);
            }
            else
            {
                Close();
            }
            e.Handled = true;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_OnClosed(object? sender, EventArgs e) => _viewModel.Dispose();
}
