using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DoushaMediaCenter.Controls;

/// <summary>A small turning arc that shows something is being worked on; it only animates while visible.</summary>
public sealed class BusyIcon : Control
{
    private const double Thickness = 2;
    private const double TurnMs = 900;
    private static readonly IBrush Brush = new SolidColorBrush(Color.Parse("#3B82F6"));

    private bool _pending;

    public BusyIcon()
    {
        Width = Height = 16;
        IsHitTestVisible = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _pending = false;
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (!IsEffectivelyVisible)
            return;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = (Math.Min(Bounds.Width, Bounds.Height) - Thickness) / 2;
        var start = Environment.TickCount64 % (long)TurnMs / TurnMs * 2 * Math.PI;
        Point At(double angle) => center + new Vector(Math.Cos(angle) * radius, Math.Sin(angle) * radius);
        var arc = new StreamGeometry();
        using (var g = arc.Open())
        {
            g.BeginFigure(At(start), false);
            g.ArcTo(At(start + 1.5 * Math.PI), new Size(radius, radius), 0, true, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(Brush, Thickness, lineCap: PenLineCap.Round), arc);

        if (_pending || TopLevel.GetTopLevel(this) is not { } top)
            return;
        _pending = true;
        top.RequestAnimationFrame(_ =>
        {
            _pending = false;
            InvalidateVisual();
        });
    }
}
