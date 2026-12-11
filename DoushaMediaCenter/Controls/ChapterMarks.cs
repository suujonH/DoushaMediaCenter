using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using DoushaMediaCenter.Playback;

namespace DoushaMediaCenter.Controls;

/// <summary>Ticks at chapter starts, drawn over a seek slider's track (inset by half its thumb).</summary>
public sealed class ChapterMarks : Control
{
    private IReadOnlyList<ChapterMark> _chapters = [];
    private TimeSpan _duration;

    public ChapterMarks()
    {
        IsHitTestVisible = false;
    }

    /// <summary>Distance from each edge to where the track starts and ends (half the thumb width).</summary>
    public double Inset { get; set; } = 10;

    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<ChapterMarks, IBrush?>(nameof(Brush), Brushes.White);

    static ChapterMarks() => AffectsRender<ChapterMarks>(BrushProperty);

    public IBrush? Brush
    {
        get => GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    public void Set(IReadOnlyList<ChapterMark> chapters, TimeSpan duration)
    {
        if (ReferenceEquals(chapters, _chapters) && duration == _duration)
            return;
        _chapters = chapters;
        _duration = duration;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_duration <= TimeSpan.Zero || _chapters.Count == 0)
            return;
        var width = Bounds.Width - 2 * Inset;
        var middle = Bounds.Height / 2;
        foreach (var chapter in _chapters)
        {
            // The first chapter usually starts at 0: no tick at the very start.
            if (chapter.Start <= TimeSpan.FromSeconds(0.5))
                continue;
            var x = Inset + width * Math.Clamp(chapter.Start / _duration, 0, 1);
            context.FillRectangle(Brush ?? Brushes.White, new Rect(Math.Round(x) - 1, middle - 5, 2, 10));
        }
    }
}
