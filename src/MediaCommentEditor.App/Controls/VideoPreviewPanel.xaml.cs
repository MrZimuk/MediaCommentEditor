using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaCommentEditor.App.Services;

namespace MediaCommentEditor.App.Controls;

public partial class VideoPreviewPanel : UserControl
{
    private VideoPlayerController? _controller;
    private bool _isDraggingSeek;

    public VideoPreviewPanel()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachMediaPlayer();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_controller is not null)
        {
            _controller.MediaPlayerChanged -= OnMediaPlayerChanged;
            _controller.PropertyChanged -= OnControllerPropertyChanged;
        }

        _controller = e.NewValue as VideoPlayerController;
        if (_controller is not null)
        {
            _controller.MediaPlayerChanged += OnMediaPlayerChanged;
            _controller.PropertyChanged += OnControllerPropertyChanged;
            AttachMediaPlayer();
            UpdateLabels();
        }
    }

    private void OnMediaPlayerChanged(object? sender, LibVLCSharp.Shared.MediaPlayer? mp)
    {
        Dispatcher.BeginInvoke(AttachMediaPlayer);
    }

    private void AttachMediaPlayer()
    {
        if (IsLoaded && _controller?.MediaPlayer is not null && !ReferenceEquals(VlcVideoView.MediaPlayer, _controller.MediaPlayer))
        {
            VlcVideoView.MediaPlayer = _controller.MediaPlayer;
        }
    }

    private void OnControllerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VideoPlayerController.IsPlaying) or nameof(VideoPlayerController.IsMuted))
        {
            UpdateLabels();
        }
    }

    private void UpdateLabels()
    {
        if (_controller is null) return;
        PlayPauseLabel.Text = _controller.IsPlaying ? "⏸ Pause" : "▶ Play";
        MuteLabel.Text = _controller.IsMuted ? "🔇" : "🔊";
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) =>
        _controller?.TogglePlayPause();

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is not null)
        {
            _controller.IsMuted = !_controller.IsMuted;
        }
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _isDraggingSeek = true;

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingSeek && _controller is not null)
        {
            _isDraggingSeek = false;
            _controller.SeekToMs((long)SeekSlider.Value);
        }
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isDraggingSeek && _controller is not null && Mouse.LeftButton == MouseButtonState.Pressed)
        {
            _controller.SeekToMs((long)e.NewValue);
        }
    }
}
