using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using Aprillz.MewUI.Resources;
using MewUI.Material.Controls;

namespace LingCat_Desktop.Ui.Components;

internal sealed class ZoomableImagePreview
{
    private const double Step = 1.25;
    private const double MinZoom = 0.25;
    private const double MaxZoom = 8;
    private readonly TextBlock _percent = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _minus;
    private readonly Button _plus;

    public ZoomableImagePreview(ImageSource source)
    {
        var canvas = new ImageCanvas(source);
        Viewport = canvas;
        _minus = new TextButton().Content("−").MinWidth(40).ToolTip("缩小").OnClick(() => canvas.ZoomTo(canvas.Zoom / Step));
        _plus = new TextButton().Content("+").MinWidth(40).ToolTip("放大").OnClick(() => canvas.ZoomTo(canvas.Zoom * Step));
        Controls = new StackPanel().Horizontal().Spacing(4).Children(_minus, _percent, _plus,
            new TextButton().Content("适应窗口").OnClick(() => canvas.ZoomTo(1)));
        canvas.ZoomChanged = () =>
        {
            _percent.Text = $"{Math.Round(canvas.Zoom * 100)}%";
            _minus.IsEnabled = canvas.Zoom > MinZoom;
            _plus.IsEnabled = canvas.Zoom < MaxZoom;
        };
        canvas.ZoomChanged();
    }

    public FrameworkElement Viewport { get; }
    public StackPanel Controls { get; }

    private sealed class ImageCanvas(ImageSource source) : FrameworkElement
    {
        private readonly Size _imageSize = OrientationTransform.GetOrientedSize(source.Orientation,
            Math.Max(1, source.PixelWidth), Math.Max(1, source.PixelHeight));
        private IImage? _bitmap;
        private Point _offset;
        private Point? _drag;

        public double Zoom { get; private set; } = 1;
        public Action? ZoomChanged { get; set; }

        private Rect ImageRect
        {
            get
            {
                double scale = Zoom * Math.Min(Bounds.Width / _imageSize.Width, Bounds.Height / _imageSize.Height);
                double width = _imageSize.Width * scale, height = _imageSize.Height * scale;
                return new Rect(Math.Max(0, (Bounds.Width - width) / 2) - _offset.X,
                    Math.Max(0, (Bounds.Height - height) / 2) - _offset.Y, width, height);
            }
        }

        private bool CanPan => ImageRect.Width > Bounds.Width + 1 || ImageRect.Height > Bounds.Height + 1;

        public void ZoomTo(double zoom, Point? pointer = null)
        {
            zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
            if (zoom == Zoom) return;
            EndDrag();
            var point = pointer ?? new Point(Bounds.Width / 2, Bounds.Height / 2);
            var before = ImageRect;
            Zoom = zoom;
            var after = ImageRect;
            if (before.Width > 0 && before.Height > 0)
            {
                double x = Math.Clamp((point.X - before.X) / before.Width, 0, 1);
                double y = Math.Clamp((point.Y - before.Y) / before.Height, 0, 1);
                PanTo(Math.Max(0, (Bounds.Width - after.Width) / 2) + after.Width * x - point.X,
                    Math.Max(0, (Bounds.Height - after.Height) / 2) + after.Height * y - point.Y);
            }
            ZoomChanged?.Invoke();
            UpdateCursor();
            InvalidateVisual();
        }

        private void PanTo(double x, double y)
        {
            var rect = ImageRect;
            var offset = new Point(Math.Clamp(x, 0, Math.Max(0, rect.Width - Bounds.Width)),
                Math.Clamp(y, 0, Math.Max(0, rect.Height - Bounds.Height)));
            if (offset == _offset) return;
            _offset = offset;
            InvalidateVisual();
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            PanTo(_offset.X, _offset.Y);
            UpdateCursor();
            InvalidateVisual();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Handled) return;
            if (e.ControlKey && e.Delta.Y != 0)
                ZoomTo(Zoom * Math.Pow(Step, e.Delta.Y), e.GetPosition(this));
            else if (CanPan)
                PanTo(_offset.X - 48 * (e.Delta.X + (e.ShiftKey ? e.Delta.Y : 0)),
                    _offset.Y - (e.ShiftKey ? 0 : 48 * e.Delta.Y));
            else return;
            e.Handled = true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Handled || e.Button != MouseButton.Left || !CanPan || FindVisualRoot() is not Window window) return;
            window.CaptureMouse(this);
            if (!IsMouseCaptured) return;
            _drag = e.GetPosition(this);
            UpdateCursor();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_drag is not { } previous) return;
            if (!e.LeftButton || !CanPan) { EndDrag(); return; }
            var point = e.GetPosition(this);
            _drag = point;
            PanTo(_offset.X + previous.X - point.X, _offset.Y + previous.Y - point.Y);
            e.Handled = true;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButton.Left || _drag is null) return;
            EndDrag();
            e.Handled = true;
        }

        protected override void OnMewPropertyChanged(MewProperty property)
        {
            base.OnMewPropertyChanged(property);
            if (property == IsMouseCapturedProperty && !IsMouseCaptured)
            {
                _drag = null;
                UpdateCursor();
            }
        }

        private void EndDrag()
        {
            if (_drag is null) return;
            _drag = null;
            if (IsMouseCaptured && FindVisualRoot() is Window window) window.ReleaseMouseCapture();
            UpdateCursor();
        }

        private void UpdateCursor() => Cursor = _drag is not null ? CursorType.SizeAll : CanPan ? CursorType.Hand : CursorType.Arrow;

        protected override void OnRender(IGraphicsContext context)
        {
            if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
            // Repaint the entire viewport before drawing the image at its current position.
            context.FillRectangle(Bounds, UiTheme.WindowBackground);
            _bitmap ??= source.CreateImage(GetGraphicsFactory());
            var size = OrientationTransform.GetOrientedSize(source.Orientation, _bitmap.PixelWidth, _bitmap.PixelHeight);
            var rect = ImageRect;
            context.Save();
            try
            {
                context.SetClip(Bounds);
                context.DrawImageOriented(_bitmap, source.Orientation, _bitmap.PixelWidth, _bitmap.PixelHeight,
                    new Rect(0, 0, size.Width, size.Height),
                    new Rect(Bounds.X + rect.X, Bounds.Y + rect.Y, rect.Width, rect.Height));
            }
            finally { context.Restore(); }
        }

        protected override void OnDispose()
        {
            _bitmap?.Dispose();
            _bitmap = null;
            base.OnDispose();
        }
    }
}
