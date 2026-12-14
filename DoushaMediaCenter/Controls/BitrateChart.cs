using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using DoushaMediaCenter.Library;

namespace DoushaMediaCenter.Controls;

/// <summary>Bitrate curve of a video's packets: average (filled) and per-second peak (line) per pixel column, with zoom, pan and a hover tooltip.</summary>
public sealed class BitrateChart : Control
{
    private const double MarginLeft = 64, MarginRight = 10, MarginTop = 10, MarginBottom = 24;
    private const double MinSpanSeconds = 0.5;
    private const double ZoomFactor = 0.8;

    private static readonly IBrush FillBrush = new SolidColorBrush(Color.Parse("#593B82F6"));
    private static readonly IPen AveragePen = new Pen(new SolidColorBrush(Color.Parse("#3B82F6")), 1);
    private static readonly IPen PeakPen = new Pen(new SolidColorBrush(Color.Parse("#CC93C5FD")), 1);
    private static readonly IBrush KeyBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.Parse("#20808080")), 1);
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#8A8A8A"));
    private static readonly IBrush TipBackground = new SolidColorBrush(Color.Parse("#E6202020"));
    private static readonly IPen HoverPen = new Pen(new SolidColorBrush(Color.Parse("#808080")), 1);

    private PacketSizes? _data;
    private double[] _perSecond = [];
    private double _axis;
    private double _from, _to;
    private double? _hoverX;
    private bool _dragging;
    private double _dragStartX, _dragStartFrom;

    public BitrateChart()
    {
        ClipToBounds = true;
        DoubleTapped += (_, _) =>
        {
            _from = 0;
            _to = _axis;
            InvalidateVisual();
        };
    }

    /// <param name="data">Packets to draw; null clears the chart.</param>
    /// <param name="axisSeconds">Full time axis; when longer than the data (live), the curve fills from the left.</param>
    /// <param name="keepView">Keep the current zoom/pan (live updates); otherwise show everything.</param>
    public void SetData(PacketSizes? data, double? axisSeconds = null, bool keepView = false)
    {
        _data = data;
        _perSecond = data == null ? [] : BitrateMath.PerSecondKbps(data);
        _axis = Math.Max(data?.DurationSeconds ?? 0, axisSeconds ?? 0);
        if (!keepView || _to - _from <= 0 || _axis <= 0)
        {
            _from = 0;
            _to = _axis;
        }
        else
        {
            var span = Math.Min(_to - _from, _axis);
            _from = Math.Clamp(_from, 0, _axis - span);
            _to = _from + span;
        }
        InvalidateVisual();
    }

    private Rect Plot => new(MarginLeft, MarginTop, Math.Max(0, Bounds.Width - MarginLeft - MarginRight),
        Math.Max(0, Bounds.Height - MarginTop - MarginBottom));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var plot = Plot;
        if (_data == null || _axis <= 0 || plot.Width <= 0 || plot.Height <= 0 || _to <= _from)
            return;

        var count = Math.Max(1, (int)Math.Floor(plot.Width));
        var buckets = BitrateMath.Bucket(_data, _perSecond, _from, _to, count);
        if (buckets.Length == 0)
            return;

        var m = 0.0;
        foreach (var b in buckets)
            m = Math.Max(m, Math.Max(b.MaxKbps, b.AverageKbps));
        var step = BitrateMath.NiceStep(m <= 0 ? 1000 : m * 1.05, 5);
        var yMax = m <= 0 ? step * 5 : Math.Ceiling(m * 1.05 / step) * step;
        double Y(double kbps) => plot.Bottom - Math.Clamp(kbps / yMax, 0, 1) * plot.Height;

        // Horizontal grid and left labels.
        for (var k = 0; k * step <= yMax + step * 1e-6; k++)
        {
            var y = Y(k * step);
            context.DrawLine(GridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Text(BitrateMath.FormatKbps(k * step), 11, TextBrush);
            context.DrawText(label, new Point(plot.Left - 6 - label.Width, y - label.Height / 2));
        }

        // Time ticks.
        var span = _to - _from;
        var tStep = BitrateMath.NiceTimeStep(span, Math.Max(2, (int)(plot.Width / 90)));
        for (var t = Math.Ceiling(_from / tStep) * tStep; t <= _to + 1e-9; t += tStep)
        {
            var x = plot.Left + (t - _from) / span * plot.Width;
            context.DrawLine(GridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var label = Text(BitrateMath.FormatTime(t, tStep < 1), 11, TextBrush);
            context.DrawText(label, new Point(x - label.Width / 2, plot.Bottom + 5));
        }

        using (context.PushClip(plot))
        {
            // Buckets that start past the data (live) are not drawn.
            var valid = 0;
            while (valid < buckets.Length && buckets[valid].StartSeconds < _data.DurationSeconds)
                valid++;
            if (valid > 0)
            {
                var fill = new StreamGeometry();
                using (var g = fill.Open())
                {
                    g.BeginFigure(new Point(plot.Left, plot.Bottom), true);
                    for (var i = 0; i < valid; i++)
                    {
                        var y = Y(buckets[i].AverageKbps);
                        g.LineTo(new Point(plot.Left + i, y));
                        g.LineTo(new Point(plot.Left + i + 1, y));
                    }
                    g.LineTo(new Point(plot.Left + valid, plot.Bottom));
                    g.EndFigure(true);
                }
                context.DrawGeometry(FillBrush, null, fill);

                var outline = new StreamGeometry();
                using (var g = outline.Open())
                {
                    g.BeginFigure(new Point(plot.Left, Y(buckets[0].AverageKbps)), false);
                    for (var i = 0; i < valid; i++)
                    {
                        var y = Y(buckets[i].AverageKbps);
                        g.LineTo(new Point(plot.Left + i, y));
                        g.LineTo(new Point(plot.Left + i + 1, y));
                    }
                    g.EndFigure(false);
                }
                context.DrawGeometry(null, AveragePen, outline);

                if (span / count >= 1 && valid > 1)
                {
                    var peak = new StreamGeometry();
                    using (var g = peak.Open())
                    {
                        g.BeginFigure(new Point(plot.Left + 0.5, Y(buckets[0].MaxKbps)), false);
                        for (var i = 1; i < valid; i++)
                            g.LineTo(new Point(plot.Left + i + 0.5, Y(buckets[i].MaxKbps)));
                        g.EndFigure(false);
                    }
                    context.DrawGeometry(null, PeakPen, peak);
                }
            }

            // Key frame ticks, only when they stay readable.
            var samples = _data.Samples;
            var lo = BitrateMath.LowerBound(samples, (int)Math.Floor(_from * 1000));
            var hi = BitrateMath.LowerBound(samples, (int)Math.Ceiling(_to * 1000));
            var keys = 0;
            for (var i = lo; i < hi; i++)
                if (samples[i].IsKey)
                    keys++;
            if (keys > 0 && keys <= plot.Width / 4)
            {
                for (var i = lo; i < hi; i++)
                {
                    if (!samples[i].IsKey)
                        continue;
                    var x = plot.Left + (samples[i].PtsMs / 1000.0 - _from) / span * plot.Width;
                    context.DrawRectangle(KeyBrush, null, new Rect(x - 0.5, plot.Bottom - 5, 1, 5));
                }
            }
        }

        // Hover line and tooltip.
        if (_hoverX is { } hx && hx >= plot.Left && hx <= plot.Right)
        {
            context.DrawLine(HoverPen, new Point(hx, plot.Top), new Point(hx, plot.Bottom));
            var bucket = buckets[Math.Clamp((int)(hx - plot.Left), 0, buckets.Length - 1)];
            if (bucket.StartSeconds < _data.DurationSeconds)
            {
                var lines = new List<string>
                {
                    $"{BitrateMath.FormatTime(bucket.StartSeconds, true)} – {BitrateMath.FormatTime(bucket.EndSeconds, true)}",
                    $"平均 {BitrateMath.FormatKbps(bucket.AverageKbps)}",
                };
                if (bucket.EndSeconds - bucket.StartSeconds >= 1)
                    lines.Add($"峰值 {BitrateMath.FormatKbps(bucket.MaxKbps)}");
                var text = Text(string.Join("\n", lines), 12, Brushes.White);
                var size = new Avalonia.Size(text.Width + 16, text.Height + 10);
                var x = hx + 12;
                if (x + size.Width > Bounds.Width)
                    x = hx - 12 - size.Width;
                x = Math.Clamp(x, 0, Math.Max(0, Bounds.Width - size.Width));
                var y = Math.Clamp(plot.Top + 4, 0, Math.Max(0, Bounds.Height - size.Height));
                context.DrawRectangle(TipBackground, null, new Rect(new Point(x, y), size), 4, 4);
                context.DrawText(text, new Point(x + 8, y + 5));
            }
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var plot = Plot;
        if (_data == null || _axis <= 0 || plot.Width <= 0)
            return;
        var span = _to - _from;
        var ratio = Math.Clamp((e.GetPosition(this).X - plot.Left) / plot.Width, 0, 1);
        var anchor = _from + ratio * span;
        var newSpan = Math.Clamp(span * Math.Pow(ZoomFactor, e.Delta.Y), Math.Min(MinSpanSeconds, _axis), _axis);
        _from = Math.Clamp(anchor - ratio * newSpan, 0, Math.Max(0, _axis - newSpan));
        _to = _from + newSpan;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_data == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _dragging = true;
        _dragStartX = e.GetPosition(this).X;
        _dragStartFrom = _from;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var x = e.GetPosition(this).X;
        _hoverX = x;
        var plot = Plot;
        if (_dragging && plot.Width > 0)
        {
            var span = _to - _from;
            _from = Math.Clamp(_dragStartFrom - (x - _dragStartX) / plot.Width * span, 0, Math.Max(0, _axis - span));
            _to = _from + span;
        }
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
            return;
        _dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverX = null;
        InvalidateVisual();
    }

    private static FormattedText Text(string text, double size, IBrush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, size, brush);
}
