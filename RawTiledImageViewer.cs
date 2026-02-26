using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TiledViewer;

public sealed class RawTiledImageViewer : FrameworkElement, IScrollInfo
{
    private readonly RawTileRenderer _renderer = new();

    private bool _invalidateQueued;

    private bool _isPanning;
    private Point _panStartMouse;
    private Vector _panStartOffset;

    private double _extentWidth;
    private double _extentHeight;
    private double _viewportWidth;
    private double _viewportHeight;
    private double _horizontalOffset;
    private double _verticalOffset;

    public event EventHandler<ViewChangedEventArgs>? ViewChanged;

    public RawTiledImageViewer()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
    }

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => _extentWidth;
    public double ExtentHeight => _extentHeight;
    public double ViewportWidth => _viewportWidth;
    public double ViewportHeight => _viewportHeight;
    public double HorizontalOffset => _horizontalOffset;
    public double VerticalOffset => _verticalOffset;
    public ScrollViewer? ScrollOwner { get; set; }

    public bool HasImage => _renderer.HasImage;
    public int ImageWidth => _renderer.ImageWidth;
    public int ImageHeight => _renderer.ImageHeight;
    public PixelFormat ImagePixelFormat => _renderer.ImagePixelFormat;

    public void OpenRaw(string path, int width, int height, RawPixelFormat format)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("路径为空。");

        if (width <= 0 || height <= 0)
            throw new InvalidDataException("分辨率必须为正整数。");

        _renderer.OpenRaw(path, width, height, format);
        UpdateScalingMode();
        UpdateScrollInfo();
        InvalidateVisual();
    }

    public async Task OpenImageAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("路径为空。");

        await _renderer.OpenImageAsync(path);
        UpdateScalingMode();
        UpdateScrollInfo();
        InvalidateVisual();
    }

    public void ZoomToFit()
    {
        if (!_renderer.HasImage || ActualWidth <= 0 || ActualHeight <= 0) return;

        var sx = ActualWidth / _renderer.ImageWidth;
        var sy = ActualHeight / _renderer.ImageHeight;
        var s = Math.Min(sx, sy);

        _renderer.SetScale(ClampScale(s));
        UpdateScalingMode();

        var viewW = _renderer.ImageWidth * _renderer.Scale;
        var viewH = _renderer.ImageHeight * _renderer.Scale;
        _renderer.SetOffset((ActualWidth - viewW) / 2.0, (ActualHeight - viewH) / 2.0);
        _renderer.ClampOffset(ActualWidth, ActualHeight);
        SyncScrollOffsetsFromRenderer();
        UpdateScrollInfo();
        InvalidateVisual();
        RaiseViewChanged();
    }

    public void ZoomBy(double factor)
    {
        if (!_renderer.HasImage) return;

        var center = new Point(ActualWidth / 2.0, ActualHeight / 2.0);
        ZoomAt(center, factor);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
        var dpi = VisualTreeHelper.GetDpi(this);
        _renderer.Render(drawingContext, ActualWidth, ActualHeight, dpi, RequestInvalidate);
        drawingContext.Pop();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);

        if (!_renderer.HasImage) return;

        var factor = e.Delta > 0 ? 1.2 : 1 / 1.2;
        ZoomAt(e.GetPosition(this), factor);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        if (!_renderer.HasImage) return;

        _isPanning = true;
        _panStartMouse = e.GetPosition(this);
        _panStartOffset = new Vector(_renderer.OffsetX, _renderer.OffsetY);
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.LowQuality);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (!_isPanning || !_renderer.HasImage) return;

        var pos = e.GetPosition(this);
        var delta = pos - _panStartMouse;
        _renderer.SetOffset(_panStartOffset.X + delta.X, _panStartOffset.Y + delta.Y);
        _renderer.ClampOffset(ActualWidth, ActualHeight);
        SyncScrollOffsetsFromRenderer();
        UpdateScrollInfo();
        InvalidateVisual();
        RaiseViewChanged();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (!_isPanning) return;

        _isPanning = false;
        ReleaseMouseCapture();
        UpdateScalingMode();
        e.Handled = true;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var s = base.ArrangeOverride(finalSize);
        if (_renderer.HasImage)
        {
            _renderer.ClampOffset(s.Width, s.Height);
            SyncScrollOffsetsFromRenderer();
            UpdateScrollInfo();
            RaiseViewChanged();
        }
        return s;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        var h = double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height;
        return new Size(w, h);
    }

    private void ZoomAt(Point viewPoint, double factor)
    {
        var oldScale = _renderer.Scale;
        var newScale = ClampScale(oldScale * factor);

        if (Math.Abs(newScale - oldScale) < 0.0000001) return;

        var imgX = (viewPoint.X - _renderer.OffsetX) / oldScale;
        var imgY = (viewPoint.Y - _renderer.OffsetY) / oldScale;

        _renderer.SetScale(newScale);
        UpdateScalingMode();
        _renderer.SetOffset(viewPoint.X - imgX * newScale, viewPoint.Y - imgY * newScale);
        _renderer.ClampOffset(ActualWidth, ActualHeight);
        SyncScrollOffsetsFromRenderer();
        UpdateScrollInfo();
        InvalidateVisual();
        RaiseViewChanged();
    }

    private static double ClampScale(double s)
    {
        if (double.IsNaN(s) || double.IsInfinity(s)) return 1.0;

        return Math.Clamp(s, 0.02, 64.0);
    }

    private void RaiseViewChanged()
    {
        ViewChanged?.Invoke(this, new ViewChangedEventArgs(_renderer.Scale, _renderer.OffsetX, _renderer.OffsetY));
    }

    private void UpdateScalingMode()
    {
        RenderOptions.SetBitmapScalingMode(this, _renderer.Scale < 1.0 ? BitmapScalingMode.LowQuality : BitmapScalingMode.Linear);
    }

    private void RequestInvalidate()
    {
        if (_invalidateQueued) return;

        _invalidateQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _invalidateQueued = false;
            InvalidateVisual();
        }));
    }

    private void UpdateScrollInfo()
    {
        if (!_renderer.HasImage)
        {
            _extentWidth = 0;
            _extentHeight = 0;
            _viewportWidth = ActualWidth;
            _viewportHeight = ActualHeight;
            _horizontalOffset = 0;
            _verticalOffset = 0;
            ScrollOwner?.InvalidateScrollInfo();
            return;
        }

        _viewportWidth = ActualWidth;
        _viewportHeight = ActualHeight;
        _extentWidth = _renderer.ImageWidth * _renderer.Scale;
        _extentHeight = _renderer.ImageHeight * _renderer.Scale;
        _horizontalOffset = Math.Clamp(_horizontalOffset, 0, Math.Max(0, _extentWidth - _viewportWidth));
        _verticalOffset = Math.Clamp(_verticalOffset, 0, Math.Max(0, _extentHeight - _viewportHeight));
        ScrollOwner?.InvalidateScrollInfo();
    }

    private void SyncScrollOffsetsFromRenderer()
    {
        if (!_renderer.HasImage)
        {
            _horizontalOffset = 0;
            _verticalOffset = 0;
            return;
        }

        var viewW = _renderer.ImageWidth * _renderer.Scale;
        var viewH = _renderer.ImageHeight * _renderer.Scale;

        if (viewW <= ActualWidth)
            _horizontalOffset = 0;
        else
            _horizontalOffset = Math.Clamp(-_renderer.OffsetX, 0, Math.Max(0, viewW - ActualWidth));

        if (viewH <= ActualHeight)
            _verticalOffset = 0;
        else
            _verticalOffset = Math.Clamp(-_renderer.OffsetY, 0, Math.Max(0, viewH - ActualHeight));
    }

    public void LineDown() => SetVerticalOffset(_verticalOffset + 16);
    public void LineLeft() => SetHorizontalOffset(_horizontalOffset - 16);
    public void LineRight() => SetHorizontalOffset(_horizontalOffset + 16);
    public void LineUp() => SetVerticalOffset(_verticalOffset - 16);
    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (!_renderer.HasImage) return rectangle;

        SetHorizontalOffset(rectangle.X);
        SetVerticalOffset(rectangle.Y);
        return rectangle;
    }

    public void MouseWheelDown() => SetVerticalOffset(_verticalOffset + 48);
    public void MouseWheelLeft() => SetHorizontalOffset(_horizontalOffset - 48);
    public void MouseWheelRight() => SetHorizontalOffset(_horizontalOffset + 48);
    public void MouseWheelUp() => SetVerticalOffset(_verticalOffset - 48);
    public void PageDown() => SetVerticalOffset(_verticalOffset + _viewportHeight);
    public void PageLeft() => SetHorizontalOffset(_horizontalOffset - _viewportWidth);
    public void PageRight() => SetHorizontalOffset(_horizontalOffset + _viewportWidth);
    public void PageUp() => SetVerticalOffset(_verticalOffset - _viewportHeight);

    public void SetHorizontalOffset(double offset)
    {
        if (!_renderer.HasImage)
        {
            _horizontalOffset = 0;
            ScrollOwner?.InvalidateScrollInfo();
            return;
        }

        _horizontalOffset = Math.Clamp(offset, 0, Math.Max(0, _extentWidth - _viewportWidth));
        _renderer.SetOffset(-_horizontalOffset, _renderer.OffsetY);
        _renderer.ClampOffset(ActualWidth, ActualHeight);
        SyncScrollOffsetsFromRenderer();
        UpdateScrollInfo();
        InvalidateVisual();
        RaiseViewChanged();
    }

    public void SetVerticalOffset(double offset)
    {
        if (!_renderer.HasImage)
        {
            _verticalOffset = 0;
            ScrollOwner?.InvalidateScrollInfo();
            return;
        }

        _verticalOffset = Math.Clamp(offset, 0, Math.Max(0, _extentHeight - _viewportHeight));
        _renderer.SetOffset(_renderer.OffsetX, -_verticalOffset);
        _renderer.ClampOffset(ActualWidth, ActualHeight);
        SyncScrollOffsetsFromRenderer();
        UpdateScrollInfo();
        InvalidateVisual();
        RaiseViewChanged();
    }
}

