using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using DoushaMediaCenter.Library;

namespace DoushaMediaCenter.Controls;

/// <summary>Times are seconds on the source timeline. Frames: (time, bytes). Vmaf: (time, score 0..100). Spans: covered ranges.</summary>
public sealed record ChartOverlay(string Name, Avalonia.Media.Color Color,
    IReadOnlyList<(double Time, int Size)> Frames, IReadOnlyList<(double Time, float Vmaf)> Vmaf,
    IReadOnlyList<(double Start, double End)> Spans);

[Flags]
public enum ChartMetrics { None = 0, Bitrate = 1, Vmaf = 2, FrameRate = 4 }

/// <summary>
/// Bitrate curve of a video's packets: average (filled) and per-second peak (line) per pixel column, with zoom, pan and a hover
/// tooltip. VMAF and the frame rate (dashed) have their own axes on the right.
/// </summary>
public sealed class BitrateChart : Control
{
    private const double MarginLeft = 64, MarginRight = 10, MarginRightAxis = 40, MarginTop = 10, MarginBottom = 24;
    private const double MinSpanSeconds = 0.5;
    private const double ZoomFactor = 0.8;
    /// <summary>Smoothing width as a share of the visible columns, so it looks the same at every zoom.</summary>
    private const double SmoothShare = 1 / 60.0;

    private static readonly IBrush FillBrush = new SolidColorBrush(Color.Parse("#593B82F6"));
    private static readonly IPen AveragePen = new Pen(new SolidColorBrush(Color.Parse("#3B82F6")), 1);
    private static readonly IPen PeakPen = new Pen(new SolidColorBrush(Color.Parse("#CC93C5FD")), 1);
    private static readonly IBrush KeyBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.Parse("#20808080")), 1);
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#8A8A8A"));
    private static readonly IBrush TipBackground = new SolidColorBrush(Color.Parse("#E6202020"));
    private static readonly IDashStyle FrameRateDash = new DashStyle([4, 3], 0);
    private static readonly IPen SourceFrameRatePen = new Pen(new SolidColorBrush(Color.Parse("#3B82F6")), 1.5, FrameRateDash);
    private static readonly IBrush SkippedBrush = new SolidColorBrush(Color.Parse("#80808080"));
    private static readonly IPen HoverPen = new Pen(new SolidColorBrush(Color.Parse("#808080")), 1);

    /// <summary>Overlay with time-sorted arrays, ready for per-column queries.</summary>
    private sealed class Prepared
    {
        public required ChartOverlay Overlay;
        public required double[] FrameTimes;
        public required int[] FrameSizes;
        public required double[] VmafTimes;
        public required float[] VmafValues;
        public required (double Start, double End)[] Spans;
    }

    private PacketSizes? _data;
    private double? _axisParam;
    private Prepared[] _overlays = [];
    private double[] _times = [];
    private ChartMetrics _metrics = ChartMetrics.Bitrate | ChartMetrics.Vmaf;
    private bool _showSource = true;
    private double[] _perSecond = [];
    private double _axis;
    private double _from, _to;
    private double? _hoverX;
    private bool _dragging;
    private double _dragStartX, _dragStartFrom;
    private bool _smooth;
    private IReadOnlyList<(double Start, double End)> _skipped = [];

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

    /// <summary>Draws all curves smoothed; the tooltip keeps the exact numbers.</summary>
    public bool Smooth
    {
        get => _smooth;
        set
        {
            _smooth = value;
            InvalidateVisual();
        }
    }

    /// <summary>Which curves are drawn.</summary>
    public ChartMetrics Metrics
    {
        get => _metrics;
        set
        {
            _metrics = value;
            InvalidateVisual();
        }
    }

    /// <summary>Whether the curves of the packets are drawn, or only the overlays.</summary>
    public bool ShowSource
    {
        get => _showSource;
        set
        {
            if (_showSource == value)
                return;
            _showSource = value;
            InvalidateVisual();
        }
    }

    private bool Shows(ChartMetrics metric) => (_metrics & metric) != 0;

    private bool VmafAxis => Shows(ChartMetrics.Vmaf) && _overlays.Any(o => o.VmafTimes.Length > 0);

    private bool FrameRateAxis => Shows(ChartMetrics.FrameRate) && (_showSource && _times.Length > 1 || _overlays.Any(o => o.FrameTimes.Length > 1));

    /// <summary>Ranges (seconds) that do not count; grayed over the curves.</summary>
    public IReadOnlyList<(double Start, double End)> Skipped
    {
        get => _skipped;
        set
        {
            if (_skipped.SequenceEqual(value))
                return;
            _skipped = value;
            InvalidateVisual();
        }
    }

    /// <param name="data">Packets to draw; null clears the chart.</param>
    /// <param name="axisSeconds">Full time axis; when longer than the data (live), the curve fills from the left.</param>
    /// <param name="keepView">Keep the current zoom/pan (live updates); otherwise show everything.</param>
    public void SetData(PacketSizes? data, double? axisSeconds = null, bool keepView = false)
    {
        _data = data;
        _axisParam = axisSeconds;
        _perSecond = data == null ? [] : BitrateMath.PerSecondKbps(data);
        _times = data == null ? [] : Array.ConvertAll(data.Samples, s => s.PtsMs / 1000.0);
        _axis = ComputeAxis();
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

    private double ComputeAxis()
    {
        var axis = Math.Max(_data?.DurationSeconds ?? 0, _axisParam ?? 0);
        foreach (var o in _overlays)
        {
            if (o.FrameTimes.Length > 0)
                axis = Math.Max(axis, o.FrameTimes[^1]);
            foreach (var sp in o.Spans)
                axis = Math.Max(axis, sp.End);
        }
        return axis;
    }

    /// <summary>Replaces the overlays (measured records drawn over the source curve); keeps the zoom.</summary>
    public void SetOverlays(IReadOnlyList<ChartOverlay> overlays)
    {
        _overlays = overlays.Select(Prepare).ToArray();
        var oldAxis = _axis;
        var wasFull = _from <= 1e-9 && _to >= oldAxis - 1e-9;
        _axis = ComputeAxis();
        if (wasFull || _to - _from <= 0 || _axis <= 0)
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

    private static Prepared Prepare(ChartOverlay o)
    {
        var frames = o.Frames.OrderBy(f => f.Time).ToArray();
        var vmaf = o.Vmaf.Where(v => !float.IsNaN(v.Vmaf)).OrderBy(v => v.Time).ToArray();
        return new Prepared
        {
            Overlay = o,
            FrameTimes = frames.Select(f => f.Time).ToArray(),
            FrameSizes = frames.Select(f => f.Size).ToArray(),
            VmafTimes = vmaf.Select(v => v.Time).ToArray(),
            VmafValues = vmaf.Select(v => v.Vmaf).ToArray(),
            Spans = o.Spans.OrderBy(sp => sp.Start).ToArray(),
        };
    }

    /// <summary>Per pixel column: kbps, mean VMAF and frame rate of an overlay, NaN where the column is outside its spans / has no data.</summary>
    private (double[] Kbps, double[] Vmaf, double[] Fps) Series(Prepared o, int count)
    {
        var fps = new double[count];
        var kbps = new double[count];
        var vmaf = new double[count];
        var dt = (_to - _from) / count;
        // Columns shorter than a second would see single frames; average over at least one second instead.
        var window = Math.Max(dt, 1.0);
        for (var c = 0; c < count; c++)
        {
            kbps[c] = vmaf[c] = fps[c] = double.NaN;
            var t0 = _from + c * dt;
            var t1 = t0 + dt;
            var tc = (t0 + t1) / 2;
            var si = -1;
            for (var i = 0; i < o.Spans.Length; i++)
            {
                if (o.Spans[i].End > t0 && o.Spans[i].Start < t1)
                {
                    si = i;
                    break;
                }
            }
            if (si < 0)
                continue;
            var a = Math.Max(tc - window / 2, o.Spans[si].Start);
            var b = Math.Min(tc + window / 2, o.Spans[si].End);
            if (b - a <= 1e-6)
                continue;

            long bytes = 0;
            for (var i = BitrateMath.LowerBound(o.FrameTimes, a); i < o.FrameTimes.Length && o.FrameTimes[i] < b; i++)
                bytes += o.FrameSizes[i];
            kbps[c] = bytes * 8.0 / (b - a) / 1000;
            if (Shows(ChartMetrics.FrameRate))
                fps[c] = BitrateMath.FrameRate(o.FrameTimes, a, b, o.Spans[si].End + 0.001);

            double sum = 0;
            var n = 0;
            for (var i = BitrateMath.LowerBound(o.VmafTimes, a); i < o.VmafTimes.Length && o.VmafTimes[i] < b; i++)
            {
                sum += o.VmafValues[i];
                n++;
            }
            if (n > 0)
                vmaf[c] = sum / n;
        }
        return (kbps, vmaf, fps);
    }

    /// <summary>Frame rate of the packets per pixel column, over at least one second.</summary>
    private double[] SourceFrameRate(int count)
    {
        var result = new double[count];
        var dt = (_to - _from) / count;
        var window = Math.Max(dt, 1.0);
        for (var c = 0; c < count; c++)
        {
            var center = _from + (c + 0.5) * dt;
            var (a, b) = (Math.Max(0, center - window / 2), Math.Min(center + window / 2, _data!.DurationSeconds));
            result[c] = b > a && center < _data.DurationSeconds ? BitrateMath.FrameRate(_times, a, b) : double.NaN;
        }
        return result;
    }

    private static void DrawSeries(DrawingContext context, IPen pen, double left, double[] values, Func<double, double> y)
    {
        var geo = new StreamGeometry();
        var any = false;
        using (var g = geo.Open())
        {
            var open = false;
            for (var c = 0; c < values.Length; c++)
            {
                if (double.IsNaN(values[c]))
                {
                    if (open)
                        g.EndFigure(false);
                    open = false;
                    continue;
                }
                var p = new Point(left + c + 0.5, y(values[c]));
                if (!open)
                {
                    g.BeginFigure(p, false);
                    open = true;
                    // A lone column still shows as a short dash.
                    g.LineTo(new Point(p.X + 0.5, p.Y));
                }
                else
                {
                    g.LineTo(p);
                }
                any = true;
            }
            if (open)
                g.EndFigure(false);
        }
        if (any)
            context.DrawGeometry(null, pen, geo);
    }

    private double RightMargin => Math.Max(MarginRight, (VmafAxis ? MarginRightAxis : 0) + (FrameRateAxis ? MarginRightAxis : 0));

    private Rect Plot => new(MarginLeft, MarginTop, Math.Max(0, Bounds.Width - MarginLeft - RightMargin),
        Math.Max(0, Bounds.Height - MarginTop - MarginBottom));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var plot = Plot;
        if ((_data == null && _overlays.Length == 0) || _axis <= 0 || plot.Width <= 0 || plot.Height <= 0 || _to <= _from)
            return;

        var count = Math.Max(1, (int)Math.Floor(plot.Width));
        var buckets = _data == null ? [] : BitrateMath.Bucket(_data, _perSecond, _from, _to, count);
        if (_data != null && buckets.Length == 0)
            return;

        var series = _overlays.Select(o => Series(o, count)).ToArray();

        // Buckets that start past the data (live) are not drawn.
        var valid = 0;
        while (_data != null && valid < buckets.Length && buckets[valid].StartSeconds < _data.DurationSeconds)
            valid++;
        double[] Curve(double[] values) => _smooth ? BitrateMath.Smooth(values, count * SmoothShare) : values;
        var sourceKbps = _showSource && Shows(ChartMetrics.Bitrate);
        var average = Curve(buckets.Take(valid).Select(b => b.AverageKbps).ToArray());
        var highest = Curve(buckets.Take(valid).Select(b => b.MaxKbps).ToArray());
        var curves = series.Select(s => (Kbps: Curve(s.Kbps), Vmaf: Curve(s.Vmaf), s.Fps)).ToArray();
        var (showKbps, showVmaf, showFps) = (Shows(ChartMetrics.Bitrate), VmafAxis, FrameRateAxis);
        var sourceFps = showFps && _showSource && _data != null ? SourceFrameRate(count) : [];

        var m = sourceKbps ? average.Concat(highest).DefaultIfEmpty(0).Max() : 0;
        foreach (var sr in curves)
            foreach (var v in sr.Kbps)
                if (!double.IsNaN(v))
                    m = Math.Max(m, v);
        var step = BitrateMath.NiceStep(m <= 0 ? 1000 : m * 1.05, 5);
        var yMax = m <= 0 ? step * 5 : Math.Ceiling(m * 1.05 / step) * step;
        double Y(double kbps) => plot.Bottom - Math.Clamp(kbps / yMax, 0, 1) * plot.Height;

        // Horizontal grid and left labels.
        for (var k = 0; showKbps && k * step <= yMax + step * 1e-6; k++)
        {
            var y = Y(k * step);
            context.DrawLine(GridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Text(BitrateMath.FormatKbps(k * step), 11, TextBrush);
            context.DrawText(label, new Point(plot.Left - 6 - label.Width, y - label.Height / 2));
        }

        // Right axis: VMAF, from a round value below the lowest shown score up to 100 (scores sit high, 0-100 would flatten them).
        var vMin = curves.SelectMany(sr => sr.Vmaf).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Min();
        var vLow = Math.Clamp(Math.Floor((vMin - 2) / 5) * 5, 0, 90);
        var vRange = 100 - vLow;
        var bottom = plot.Bottom;
        var height = plot.Height;
        Func<double, double> vmafY = v => bottom - Math.Clamp((v - vLow) / vRange, 0, 1) * height;
        if (showVmaf)
        {
            var vStep = vRange <= 10 ? 2 : vRange <= 25 ? 5 : vRange <= 50 ? 10 : 20;
            for (var v = vLow; v <= 100 + 1e-9; v += vStep)
            {
                var label = Text(v.ToString("0", CultureInfo.InvariantCulture), 11, TextBrush);
                context.DrawText(label, new Point(plot.Right + 6, vmafY(v) - label.Height / 2));
                if (!showKbps)
                    context.DrawLine(GridPen, new Point(plot.Left, vmafY(v)), new Point(plot.Right, vmafY(v)));
            }
            var title = Text("VMAF", 11, TextBrush);
            context.DrawText(title, new Point(plot.Right - title.Width - 4, plot.Top + 2));
        }

        // Outermost axis: frame rate, from 0.
        var fMax = curves.SelectMany(sr => sr.Fps).Concat(sourceFps).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
        var fStep = Math.Max(1, BitrateMath.NiceStep(fMax * 1.1, 6));
        var fTop = Math.Max(fStep, Math.Ceiling(fMax * 1.1 / fStep) * fStep);
        Func<double, double> fpsY = v => bottom - Math.Clamp(v / fTop, 0, 1) * height;
        if (showFps)
        {
            var left = plot.Right + 6 + (showVmaf ? MarginRightAxis : 0);
            for (var v = 0.0; v <= fTop + 1e-9; v += fStep)
            {
                var label = Text(v.ToString("0.#", CultureInfo.InvariantCulture), 11, TextBrush);
                context.DrawText(label, new Point(left, fpsY(v) - label.Height / 2));
                if (!showKbps && !showVmaf)
                    context.DrawLine(GridPen, new Point(plot.Left, fpsY(v)), new Point(plot.Right, fpsY(v)));
            }
            var title = Text("fps", 11, TextBrush);
            context.DrawText(title, new Point(plot.Right - title.Width - 4, plot.Top + (showVmaf ? 18 : 2)));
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
            // Covered ranges of the overlays, visible even when far zoomed out.
            foreach (var o in _overlays)
            {
                var c = o.Overlay.Color;
                var shade = new SolidColorBrush(Color.FromArgb(28, c.R, c.G, c.B));
                foreach (var (start, end) in o.Spans)
                {
                    if (end <= _from || start >= _to)
                        continue;
                    var x0 = plot.Left + (Math.Max(start, _from) - _from) / span * plot.Width;
                    var x1 = plot.Left + (Math.Min(end, _to) - _from) / span * plot.Width;
                    context.DrawRectangle(shade, null, new Rect(x0, plot.Top, Math.Max(2, x1 - x0), plot.Height));
                }
            }

            if (valid > 0 && sourceKbps)
            {
                var fill = new StreamGeometry();
                using (var g = fill.Open())
                {
                    g.BeginFigure(new Point(plot.Left, plot.Bottom), true);
                    for (var i = 0; i < valid; i++)
                    {
                        var y = Y(average[i]);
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
                    g.BeginFigure(new Point(plot.Left, Y(average[0])), false);
                    for (var i = 0; i < valid; i++)
                    {
                        var y = Y(average[i]);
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
                        g.BeginFigure(new Point(plot.Left + 0.5, Y(highest[0])), false);
                        for (var i = 1; i < valid; i++)
                            g.LineTo(new Point(plot.Left + i + 0.5, Y(highest[i])));
                        g.EndFigure(false);
                    }
                    context.DrawGeometry(null, PeakPen, peak);
                }
            }

            // Key frame ticks, only when they stay readable.
            var samples = _showSource && _data != null ? _data.Samples : [];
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

            if (showFps)
                DrawSeries(context, SourceFrameRatePen, plot.Left, sourceFps, fpsY);

            // Overlay curves: bit rate on the left axis, VMAF and frame rate on the right ones.
            for (var k = 0; k < _overlays.Length; k++)
            {
                var brush = new SolidColorBrush(_overlays[k].Overlay.Color);
                var pen = new Pen(brush, 1.5);
                if (showKbps)
                    DrawSeries(context, pen, plot.Left, curves[k].Kbps, Y);
                if (showVmaf)
                    DrawSeries(context, pen, plot.Left, curves[k].Vmaf, vmafY);
                if (showFps)
                    DrawSeries(context, new Pen(brush, 1.5, FrameRateDash), plot.Left, curves[k].Fps, fpsY);
            }

            foreach (var (start, end) in _skipped)
            {
                // To the edge of the plot where the range reaches the end of the file.
                var x0 = plot.Left + Math.Max(0, start - _from) / span * plot.Width;
                var x1 = plot.Left + Math.Min(span, end - _from) / span * plot.Width;
                if (x1 > x0)
                    context.FillRectangle(SkippedBrush, new Rect(x0, plot.Top, x1 - x0, plot.Height));
            }
        }

        // Hover line and tooltip.
        if (_hoverX is { } hx && hx >= plot.Left && hx <= plot.Right)
        {
            context.DrawLine(HoverPen, new Point(hx, plot.Top), new Point(hx, plot.Bottom));
            var col = Math.Clamp((int)(hx - plot.Left), 0, count - 1);
            var lines = new List<string>();
            if (_data != null && buckets[Math.Clamp(col, 0, buckets.Length - 1)] is { } bucket && bucket.StartSeconds < _data.DurationSeconds)
            {
                lines.Add($"{BitrateMath.FormatTime(bucket.StartSeconds, true)} – {BitrateMath.FormatTime(bucket.EndSeconds, true)}");
                if (sourceKbps)
                    lines.Add($"平均 {BitrateMath.FormatKbps(bucket.AverageKbps)}");
                if (sourceKbps && bucket.EndSeconds - bucket.StartSeconds >= 1)
                    lines.Add($"峰值 {BitrateMath.FormatKbps(bucket.MaxKbps)}");
                if (sourceFps.Length > 0 && !double.IsNaN(sourceFps[col]))
                    lines.Add($"帧率 {FpsText(sourceFps[col])}");
            }
            else if (_data == null)
            {
                var t = _from + (hx - plot.Left) / plot.Width * span;
                lines.Add(BitrateMath.FormatTime(t, true));
            }
            for (var k = 0; k < _overlays.Length; k++)
            {
                if (double.IsNaN(series[k].Kbps[col]))
                    continue;
                var line = _overlays[k].Overlay.Name;
                if (showKbps)
                    line += "  " + BitrateMath.FormatKbps(series[k].Kbps[col]);
                if (showVmaf && !double.IsNaN(series[k].Vmaf[col]))
                    line += $"  VMAF {series[k].Vmaf[col]:0.0}";
                if (showFps && !double.IsNaN(series[k].Fps[col]))
                    line += "  " + FpsText(series[k].Fps[col]);
                lines.Add(line);
            }
            if (lines.Count > 0)
            {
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
        if (_axis <= 0 || plot.Width <= 0)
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
        if (_axis <= 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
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

    private static string FpsText(double fps) => fps.ToString("0.##", CultureInfo.InvariantCulture) + "fps";

    private static FormattedText Text(string text, double size, IBrush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, size, brush);
}
