using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DoushaMediaCenter.Controls;

/// <summary>A green circle and tick that draw themselves once per <see cref="Play"/>, stay a moment and fade out.</summary>
public sealed class SuccessCheck : Control
{
    // Milliseconds from the start: circle drawn, tick drawn, fade begins, gone.
    private const double CircleEnd = 350, TickEnd = 650, FadeStart = 1700, End = 2100;

    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#22A55B")).ToImmutable();

    private double _time = End;
    private int _run;

    public SuccessCheck()
    {
        Width = Height = 96;
        IsHitTestVisible = false;
    }

    /// <summary>Starts the animation, from the beginning if it is already running.</summary>
    public void Play()
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;
        var run = ++_run;
        TimeSpan? start = null;
        void Frame(TimeSpan now)
        {
            if (run != _run)
                return;
            start ??= now;
            Show((now - start.Value).TotalMilliseconds);
            if (_time < End)
                top.RequestAnimationFrame(Frame);
        }
        top.RequestAnimationFrame(Frame);
    }

    /// <summary>Draws the animation as it looks this many milliseconds after the start.</summary>
    internal void Show(double time)
    {
        _time = time;
        Opacity = 1 - Math.Clamp((time - FadeStart) / (End - FadeStart), 0, 1);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_time >= End)
            return;
        var size = Math.Min(Bounds.Width, Bounds.Height);
        var pen = new Pen(Green, size / 14, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = (size - pen.Thickness) / 2;

        var circle = Ease(_time / CircleEnd);
        if (circle >= 1)
            context.DrawEllipse(null, pen, center, radius, radius);
        else if (circle > 0)
        {
            // Clockwise from the top.
            var angle = circle * 2 * Math.PI;
            var arc = new StreamGeometry();
            using (var g = arc.Open())
            {
                g.BeginFigure(center - new Point(0, radius), false);
                g.ArcTo(center + new Point(Math.Sin(angle) * radius, -Math.Cos(angle) * radius), new Size(radius, radius), 0,
                    angle > Math.PI, SweepDirection.Clockwise);
                g.EndFigure(false);
            }
            context.DrawGeometry(null, pen, arc);
        }

        var tick = Ease((_time - CircleEnd) / (TickEnd - CircleEnd));
        if (tick <= 0)
            return;
        Point At(double x, double y) => center + new Point(x * size, y * size);
        Point a = At(-0.21, 0.02), b = At(-0.06, 0.17), c = At(0.22, -0.14);
        double first = Point.Distance(a, b), second = Point.Distance(b, c), drawn = tick * (first + second);
        var path = new StreamGeometry();
        using (var g = path.Open())
        {
            g.BeginFigure(a, false);
            g.LineTo(a + (b - a) * Math.Min(1, drawn / first));
            if (drawn > first)
                g.LineTo(b + (c - b) * ((drawn - first) / second));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, path);
    }

    private static double Ease(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return 1 - Math.Pow(1 - t, 3);
    }
}
