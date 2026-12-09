using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using LibVLCSharp.Shared;
using MediaCommentEditor.Core.Models;

namespace MediaCommentEditor.App.Services;

public sealed partial class VideoPlayerController : ObservableObject, IDisposable
{
    private LibVLC? _libVlc;
    private MediaPlayer? _mediaPlayer;
    private Media? _currentMedia;
    private bool _disposed;
    private bool _isSeekingFromCode;

    [ObservableProperty]
    private string? _currentFilePath;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private long _positionMs;

    [ObservableProperty]
    private long _durationMs;

    [ObservableProperty]
    private int _volume = 85;

    [ObservableProperty]
    private bool _isMuted;

    public MediaPlayer? MediaPlayer => _mediaPlayer;

    public event EventHandler<MediaPlayer?>? MediaPlayerChanged;

    public void EnsureInitialized()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_libVlc is not null)
        {
            return;
        }

        LibVLCSharp.Shared.Core.Initialize();
        _libVlc = new LibVLC("--no-video-title-show", "--quiet");
        _mediaPlayer = new MediaPlayer(_libVlc)
        {
            Volume = Volume,
            Mute = IsMuted
        };

        _mediaPlayer.Playing += OnPlaying;
        _mediaPlayer.Paused += OnPausedOrStopped;
        _mediaPlayer.Stopped += OnPausedOrStopped;
        _mediaPlayer.EndReached += OnEndReached;
        _mediaPlayer.LengthChanged += OnLengthChanged;
        _mediaPlayer.TimeChanged += OnTimeChanged;

        MediaPlayerChanged?.Invoke(this, _mediaPlayer);
    }

    public void LoadVideo(string filePath, bool autoPlay = true)
    {
        EnsureInitialized();
        if (_mediaPlayer is null || _libVlc is null)
        {
            return;
        }

        StopAndDetachMedia();
        CurrentFilePath = filePath;
        PositionMs = 0;
        DurationMs = 0;

        _currentMedia = new Media(_libVlc, new Uri(filePath));
        _mediaPlayer.Media = _currentMedia;

        if (autoPlay)
        {
            _mediaPlayer.Play();
        }
    }

    public void StopAndDetachMedia()
    {
        if (_mediaPlayer is null)
        {
            CurrentFilePath = null;
            IsPlaying = false;
            PositionMs = 0;
            DurationMs = 0;
            return;
        }

        _mediaPlayer.Stop();
        _mediaPlayer.Media = null;
        _currentMedia?.Dispose();
        _currentMedia = null;
        CurrentFilePath = null;
        IsPlaying = false;
        PositionMs = 0;
        DurationMs = 0;
    }

    public void TogglePlayPause()
    {
        if (_mediaPlayer is null || string.IsNullOrEmpty(CurrentFilePath))
        {
            return;
        }

        if (_mediaPlayer.State == VLCState.Ended)
        {
            _mediaPlayer.Stop();
            _mediaPlayer.Play();
            return;
        }

        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.Pause();
        }
        else
        {
            _mediaPlayer.Play();
        }
    }

    public void SeekToMs(long targetMs)
    {
        if (_mediaPlayer is null || _isSeekingFromCode)
        {
            return;
        }
        long clamped = Math.Clamp(targetMs, 0L, Math.Max(0L, DurationMs));
        _mediaPlayer.Time = clamped;
        PositionMs = clamped;
    }

    partial void OnVolumeChanged(int value)
    {
        if (_mediaPlayer is not null)
        {
            _mediaPlayer.Volume = Math.Clamp(value, 0, 100);
        }
    }

    partial void OnIsMutedChanged(bool value)
    {
        if (_mediaPlayer is not null)
        {
            _mediaPlayer.Mute = value;
        }
    }

    public async Task<MediaWriteResult> ExecuteWithReleasedHandleAsync(
        string targetPath,
        Func<Task<MediaWriteResult>> writeAction)
    {
        bool isActiveVideo = !string.IsNullOrEmpty(CurrentFilePath) &&
                             string.Equals(CurrentFilePath, targetPath, StringComparison.OrdinalIgnoreCase);

        if (!isActiveVideo || _mediaPlayer is null || _libVlc is null)
        {
            return await writeAction().ConfigureAwait(true);
        }

        long resumePos = PositionMs;
        bool wasPlaying = _mediaPlayer.IsPlaying;

        StopAndDetachMedia();
        await WaitForFileReleaseAsync(targetPath).ConfigureAwait(true);

        MediaWriteResult result = await writeAction().ConfigureAwait(true);

        if (File.Exists(targetPath))
        {
            CurrentFilePath = targetPath;
            _currentMedia = new Media(_libVlc, new Uri(targetPath));
            _mediaPlayer.Media = _currentMedia;
            _mediaPlayer.Play();

            if (resumePos > 0)
            {
                await Task.Delay(80).ConfigureAwait(true);
                _mediaPlayer.Time = resumePos;
                PositionMs = resumePos;
            }

            if (!wasPlaying)
            {
                await Task.Delay(50).ConfigureAwait(true);
                _mediaPlayer.SetPause(true);
            }
        }

        return result;
    }

    private static async Task WaitForFileReleaseAsync(string path)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                using FileStream fs = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException)
            {
                await Task.Delay(25).ConfigureAwait(false);
            }
        }
    }

    private void OnPlaying(object? sender, EventArgs e) =>
        RunOnUi(() => IsPlaying = true);

    private void OnPausedOrStopped(object? sender, EventArgs e) =>
        RunOnUi(() => IsPlaying = false);

    private void OnEndReached(object? sender, EventArgs e) =>
        RunOnUi(() =>
        {
            IsPlaying = false;
            PositionMs = DurationMs;
        });

    private void OnLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e) =>
        RunOnUi(() => DurationMs = Math.Max(0L, e.Length));

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e) =>
        RunOnUi(() =>
        {
            _isSeekingFromCode = true;
            PositionMs = Math.Max(0L, e.Time);
            _isSeekingFromCode = false;
        });

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_mediaPlayer is not null)
        {
            _mediaPlayer.Playing -= OnPlaying;
            _mediaPlayer.Paused -= OnPausedOrStopped;
            _mediaPlayer.Stopped -= OnPausedOrStopped;
            _mediaPlayer.EndReached -= OnEndReached;
            _mediaPlayer.LengthChanged -= OnLengthChanged;
            _mediaPlayer.TimeChanged -= OnTimeChanged;
            _mediaPlayer.Stop();
            _mediaPlayer.Media = null;
            _mediaPlayer.Dispose();
            _mediaPlayer = null;
        }

        _currentMedia?.Dispose();
        _currentMedia = null;
        _libVlc?.Dispose();
        _libVlc = null;
    }
}
