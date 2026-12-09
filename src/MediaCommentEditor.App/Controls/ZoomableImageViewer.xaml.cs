using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace MediaCommentEditor.App.Controls;

public partial class ZoomableImageViewer : UserControl
{
    public static readonly DependencyProperty ImageSourceProperty =
        DependencyProperty.Register(
            nameof(ImageSource),
            typeof(BitmapSource),
            typeof(ZoomableImageViewer),
            new PropertyMetadata(null, OnImageSourceChanged));

    private bool _isFitMode = true;
    private bool _isPanning;
    private Point _panStart;
    private Point _originOffset;

    public ZoomableImageViewer()
    {
        InitializeComponent();
    }

    public BitmapSource? ImageSource
    {
        get => (BitmapSource?)GetValue(ImageSourceProperty);
        set => SetValue(ImageSourceProperty, value);
    }

    private static void OnImageSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ZoomableImageViewer viewer)
        {
            BitmapSource? src = e.NewValue as BitmapSource;
            viewer.ImageElement.Source = src;
            viewer._isFitMode = true;
            viewer.DimensionsLabel.Text = src is null ? string.Empty : $"{src.PixelWidth} × {src.PixelHeight}";
            viewer.ResetToFit();
        }
    }

    private void Viewport_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isFitMode)
        {
            ResetToFit();
        }
    }

    private void ResetToFit()
    {
        BitmapSource? src = ImageSource;
        if (src is null || src.PixelWidth <= 0 || src.PixelHeight <= 0)
        {
            ScaleTransform.ScaleX = 1;
            ScaleTransform.ScaleY = 1;
            TranslateTransform.X = 0;
            TranslateTransform.Y = 0;
            ZoomLabel.Text = "Fit";
            return;
        }

        double vw = Viewport.ActualWidth;
        double vh = Viewport.ActualHeight;
        if (vw <= 1 || vh <= 1)
        {
            return;
        }

        double scale = Math.Min(vw / src.Width, vh / src.Height);
        if (scale > 1.0)
        {
            scale = 1.0;
        }

        ScaleTransform.ScaleX = scale;
        ScaleTransform.ScaleY = scale;
        TranslateTransform.X = (vw - src.Width * scale) / 2.0;
        TranslateTransform.Y = (vh - src.Height * scale) / 2.0;
        ZoomLabel.Text = $"Fit ({Math.Round(scale * 100)}%)";
    }

    private void SetZoom(double newScale, Point? center = null)
    {
        BitmapSource? src = ImageSource;
        if (src is null) return;

        newScale = Math.Clamp(newScale, 0.05, 16.0);
        _isFitMode = false;

        Point anchor = center ?? new Point(Viewport.ActualWidth / 2.0, Viewport.ActualHeight / 2.0);
        double oldScale = ScaleTransform.ScaleX;
        double ratio = newScale / oldScale;

        TranslateTransform.X = anchor.X - (anchor.X - TranslateTransform.X) * ratio;
        TranslateTransform.Y = anchor.Y - (anchor.Y - TranslateTransform.Y) * ratio;
        ScaleTransform.ScaleX = newScale;
        ScaleTransform.ScaleY = newScale;
        ZoomLabel.Text = $"{Math.Round(newScale * 100)}%";
    }

    private void Viewport_OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ImageSource is null) return;
        double factor = e.Delta > 0 ? 1.18 : 1.0 / 1.18;
        Point cursor = e.GetPosition(Viewport);
        SetZoom(ScaleTransform.ScaleX * factor, cursor);
        e.Handled = true;
    }

    private void Viewport_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ImageSource is null) return;
        if (e.ClickCount == 2)
        {
            _isFitMode = true;
            ResetToFit();
            return;
        }

        _isPanning = true;
        _panStart = e.GetPosition(Viewport);
        _originOffset = new Point(TranslateTransform.X, TranslateTransform.Y);
        Viewport.CaptureMouse();
        Viewport.Cursor = Cursors.Hand;
    }

    private void Viewport_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning) return;
        Point current = e.GetPosition(Viewport);
        _isFitMode = false;
        TranslateTransform.X = _originOffset.X + (current.X - _panStart.X);
        TranslateTransform.Y = _originOffset.Y + (current.Y - _panStart.Y);
    }

    private void Viewport_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        _isPanning = false;
        Viewport.ReleaseMouseCapture();
        Viewport.Cursor = Cursors.Arrow;
    }

    private void FitButton_Click(object sender, RoutedEventArgs e)
    {
        _isFitMode = true;
        ResetToFit();
    }

    private void ActualSizeButton_Click(object sender, RoutedEventArgs e)
    {
        BitmapSource? src = ImageSource;
        if (src is null) return;
        _isFitMode = false;
        ScaleTransform.ScaleX = 1.0;
        ScaleTransform.ScaleY = 1.0;
        TranslateTransform.X = (Viewport.ActualWidth - src.Width) / 2.0;
        TranslateTransform.Y = (Viewport.ActualHeight - src.Height) / 2.0;
        ZoomLabel.Text = "100%";
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => SetZoom(ScaleTransform.ScaleX * 1.25);

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => SetZoom(ScaleTransform.ScaleX / 1.25);
}
