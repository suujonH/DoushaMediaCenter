using Avalonia;
using Avalonia.Controls;

namespace DoushaMediaCenter.Controls;

/// <summary>
/// Shows <see cref="Reveal"/> (0–1) of its child's height. The child is always measured at full size, so shared
/// column widths (e.g. a name column) do not change while it is folded.
/// </summary>
public sealed class Fold : Decorator
{
    public static readonly StyledProperty<double> RevealProperty =
        AvaloniaProperty.Register<Fold, double>(nameof(Reveal), 1);

    static Fold()
    {
        AffectsMeasure<Fold>(RevealProperty);
        ClipToBoundsProperty.OverrideDefaultValue<Fold>(true);
    }

    public double Reveal
    {
        get => GetValue(RevealProperty);
        set => SetValue(RevealProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child == null)
            return default;
        Child.Measure(availableSize.WithHeight(double.PositiveInfinity));
        var size = Child.DesiredSize;
        return new Size(size.Width, size.Height * Math.Clamp(Reveal, 0, 1));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(0, 0, finalSize.Width, Child.DesiredSize.Height));
        return finalSize;
    }
}
