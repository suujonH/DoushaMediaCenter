using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DoushaMediaCenter.Controls;

/// <summary>A small turning icon that shows something is being worked on; it only animates while visible.</summary>
public sealed class BusyIcon : Control
{
    private const double TurnMs = 900;
    private static readonly IBrush Brush = new SolidColorBrush(Color.Parse("#3B82F6"));

    private static readonly Geometry Loading = Icons.PathOf(Material.Icons.MaterialIconKind.Loading);

    private bool _pending;

    public BusyIcon()
    {
        Width = Height = 18;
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
        var angle = Environment.TickCount64 % (long)TurnMs / TurnMs * 2 * Math.PI;
        // Around the middle of the library's 24×24 canvas.
        using (context.PushTransform(Matrix.CreateTranslation(-12, -12) * Matrix.CreateRotation(angle) * Matrix.CreateScale(Bounds.Width / 24, Bounds.Height / 24)
                                     * Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2)))
            context.DrawGeometry(Brush, null, Loading);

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
