using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace DoushaMediaCenter.Controls;

public sealed record TimelineTrack(string Id, Color Color, IReadOnlyList<(double Start, double End)> Ranges, bool Selected,
    IReadOnlyList<(double Start, double End)>? Matches = null);

/// <summary>One row per selection with the time ranges the model detected; a playhead; clicking seeks.</summary>
public sealed class SelectionTimeline : Control
{
    private const double RowHeight = 14;
    private const double RowGap = 4;

    private static readonly IBrush RowBack = new SolidColorBrush(Color.Parse("#20808080"));

    private IReadOnlyList<TimelineTrack> _tracks = [];
    private double _duration;
    private double _position;
    private bool _dragging;

    public double Position
    {
        get => _position;
        set
        {
            if (_position == value)
                return;
            _position = value;
            InvalidateVisual();
        }
    }

    public event Action<double>? SeekRequested;
    public event Action<string>? TrackClicked;

    public void Set(IReadOnlyList<TimelineTrack> tracks, double duration)
    {
        var rows = Math.Max(1, _tracks.Count);
        _tracks = tracks;
        _duration = duration;
        if (Math.Max(1, tracks.Count) != rows)
            InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(0, Math.Max(1, _tracks.Count) * (RowHeight + RowGap));

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        // Transparent fill so the whole strip receives the pointer.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var rows = Math.Max(1, _tracks.Count);
        for (var i = 0; i < rows; i++)
        {
            var top = i * (RowHeight + RowGap);
            context.DrawRectangle(RowBack, null, new Rect(0, top, width, RowHeight), 3, 3);
            if (i >= _tracks.Count || _duration <= 0)
                continue;
            var track = _tracks[i];
            // Matches not added yet: faint, under the used ranges.
            var faint = new SolidColorBrush(track.Color, 0.22);
            foreach (var (start, end) in track.Matches ?? [])
            {
                var x0 = width * Math.Clamp(start / _duration, 0, 1);
                var x1 = width * Math.Clamp(end / _duration, 0, 1);
                context.FillRectangle(faint, new Rect(x0, top, Math.Max(2, x1 - x0), RowHeight));
            }
            var brush = new SolidColorBrush(track.Color, track.Selected ? 0.9 : 0.55);
            foreach (var (start, end) in track.Ranges)
            {
                var x0 = width * Math.Clamp(start / _duration, 0, 1);
                var x1 = width * Math.Clamp(end / _duration, 0, 1);
                context.FillRectangle(brush, new Rect(x0, top, Math.Max(2, x1 - x0), RowHeight));
            }
        }
        if (_duration > 0)
        {
            var x = Math.Round(width * Math.Clamp(_position / _duration, 0, 1));
            context.FillRectangle(Brushes.White, new Rect(x - 1, 0, 2, Bounds.Height));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || _duration <= 0 || Bounds.Width <= 0)
            return;
        _dragging = true;
        e.Pointer.Capture(this);
        var p = point.Position;
        var row = (int)(p.Y / (RowHeight + RowGap));
        Seek(p.X);
        if (row >= 0 && row < _tracks.Count)
            TrackClicked?.Invoke(_tracks[row].Id);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging)
            Seek(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
            return;
        _dragging = false;
        e.Pointer.Capture(null);
    }

    private void Seek(double x) =>
        SeekRequested?.Invoke(Math.Clamp(x / Bounds.Width, 0, 1) * _duration);
}
