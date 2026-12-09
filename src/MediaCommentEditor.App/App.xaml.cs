using System.Windows;
using MediaCommentEditor.App.Services;
using MediaCommentEditor.App.ViewModels;
using MediaCommentEditor.Core.Services;

namespace MediaCommentEditor.App;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        MediaCommentService commentService = new();
        ShellThumbnailService thumbnailService = new();
        ImageDecodeService imageDecodeService = new(thumbnailService);
        VideoPlayerController videoPlayerController = new();
        FolderScannerService folderScannerService = new(commentService);
        SettingsService settingsService = new();

        _mainViewModel = new MainViewModel(
            commentService,
            folderScannerService,
            thumbnailService,
            imageDecodeService,
            videoPlayerController,
            settingsService);

        MainWindow mainWindow = new(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();

        string? startupPath = e.Args.Length > 0 ? e.Args[0] : null;
        await _mainViewModel.InitializeAsync(startupPath);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainViewModel?.Dispose();
        base.OnExit(e);
    }
}
