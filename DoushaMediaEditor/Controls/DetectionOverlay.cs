using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace DoushaMediaCenter.Controls;

public sealed record OverlayShape(Color Color, Rect Box, IReadOnlyList<Point>? Polygon, bool UserDrawn, bool Selected);

/// <summary>Draws selections over the video in source pixels (sized to the source and placed in a Viewbox); lets the user drag a box.</summary>
public sealed class DetectionOverlay : Control
{
    private const double MinSize = 8;

    private IReadOnlyList<OverlayShape> _shapes = [];
    private Point? _from;
    private Rect _drag;
    private bool _erasing;

    public bool CanDraw { get; set; }

    public event Action? DrawStarted;
    /// <summary>Source pixels, clipped to the frame, at least 8x8.</summary>
    public event Action<Rect>? BoxDrawn;
    /// <summary>Alt-drag: the rectangle to cut out of the user's boxes, in source pixels.</summary>
    public event Action<Rect>? EraseDrawn;

    public void Set(IReadOnlyList<OverlayShape> shapes)
    {
        _shapes = shapes;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        // Transparent fill so the overlay receives the pointer.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        foreach (var shape in _shapes)
        {
            var outline = shape.Selected ? new Pen(new SolidColorBrush(shape.Color), 1) : null;
            if (shape.UserDrawn)
            {
                var pen = new Pen(new SolidColorBrush(shape.Color), 2, new DashStyle([4, 3], 0));
                context.DrawRectangle(new SolidColorBrush(shape.Color, 0.18), pen, shape.Box);
                continue;
            }
            var fill = new SolidColorBrush(shape.Color, 0.35);
            if (shape.Polygon is { Count: > 2 } polygon)
            {
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    g.BeginFigure(polygon[0], true);
                    for (var i = 1; i < polygon.Count; i++)
                        g.LineTo(polygon[i]);
                    g.EndFigure(true);
                }
                context.DrawGeometry(fill, outline, geometry);
            }
            else
                context.DrawRectangle(fill, outline, shape.Box);
        }
        if (_from != null)
        {
            var color = _erasing ? Colors.OrangeRed : Colors.White;
            var pen = new Pen(new SolidColorBrush(color), 2, new DashStyle([4, 3], 0));
            context.DrawRectangle(new SolidColorBrush(color, 0.12), pen, _drag);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!CanDraw || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _from = e.GetPosition(this);
        _erasing = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        _drag = new Rect(_from.Value, new Size());
        e.Pointer.Capture(this);
        DrawStarted?.Invoke();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_from == null)
            return;
        _drag = Marked(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_from == null)
            return;
        var r = Marked(e.GetPosition(this));
        _from = null;
        e.Pointer.Capture(null);
        InvalidateVisual();
        if (_erasing)
        {
            if (r.Width >= 1 && r.Height >= 1)
                EraseDrawn?.Invoke(r);
        }
        else if (r.Width >= MinSize && r.Height >= MinSize)
            BoxDrawn?.Invoke(r);
    }

    private Rect Marked(Point to) => new Rect(_from!.Value, to).Intersect(new Rect(Bounds.Size));
}
