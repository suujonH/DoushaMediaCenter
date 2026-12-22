using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DoushaMediaCenter.Data;
using Material.Icons;

namespace DoushaMediaCenter.Controls;

/// <summary>
/// One pipeline stage of a job: a vector icon that turns into a ring with the percentage while running.
/// Drawn directly in Render so hundreds of rows stay cheap.
/// </summary>
public sealed class StageIcon : Control
{
    public static readonly StyledProperty<JobStage> StageProperty =
        AvaloniaProperty.Register<StageIcon, JobStage>(nameof(Stage));

    public static readonly StyledProperty<StageState> StateProperty =
        AvaloniaProperty.Register<StageIcon, StageState>(nameof(State));

    public static readonly StyledProperty<double?> ProgressProperty =
        AvaloniaProperty.Register<StageIcon, double?>(nameof(Progress));

    private const double Size = 28;

    private static readonly IBrush Grey = new SolidColorBrush(Color.Parse("#8A8A8A"));
    private static readonly IBrush Blue = new SolidColorBrush(Color.Parse("#3B82F6"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#E5484D"));

    private static readonly IBrush[] StageBrushes =
    [
        new SolidColorBrush(Color.Parse("#8B5CF6")), // archive
        new SolidColorBrush(Color.Parse("#30A46C")), // confirm
        new SolidColorBrush(Color.Parse("#0EA5E9")), // bucket
        new SolidColorBrush(Color.Parse("#F59E0B")), // transcode
        new SolidColorBrush(Color.Parse("#EC4899")), // process
    ];

    private static readonly Geometry[] Glyphs = new[]
    {
        MaterialIconKind.ArchiveOutline, MaterialIconKind.ClipboardCheckOutline, MaterialIconKind.CloudUploadOutline, MaterialIconKind.MovieOutline, MaterialIconKind.PackageVariantClosed,
    }.Select(Icons.PathOf).ToArray();
    private static readonly Geometry Cross = Icons.PathOf(MaterialIconKind.CloseThick), Pause = Icons.PathOf(MaterialIconKind.PauseCircle);

    private DispatcherTimer? _spin;

    static StageIcon()
    {
        AffectsRender<StageIcon>(StageProperty, StateProperty, ProgressProperty);
        AffectsMeasure<StageIcon>(StageProperty);
        StateProperty.Changed.AddClassHandler<StageIcon>((icon, _) => icon.UpdateSpin());
        ProgressProperty.Changed.AddClassHandler<StageIcon>((icon, _) => icon.UpdateSpin());
    }

    public JobStage Stage { get => GetValue(StageProperty); set => SetValue(StageProperty, value); }
    public StageState State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public double? Progress { get => GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateSpin();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _spin?.Stop();
    }

    // Only an indeterminate running ring needs a timer.
    private void UpdateSpin()
    {
        var spinning = State == StageState.Running && Progress == null && VisualRoot != null;
        if (spinning)
        {
            _spin ??= new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render, (_, _) => InvalidateVisual());
            _spin.Start();
        }
        else
        {
            _spin?.Stop();
        }
        Cursor = State is StageState.Running or StageState.Paused or StageState.Failed ? new Cursor(StandardCursorType.Hand) : null;
    }

    public override void Render(DrawingContext context)
    {
        // Transparent fill so the whole cell is clickable.
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Size, Size));
        var center = new Point(Size / 2, Size / 2);
        const double radius = 12;
        var state = State;

        switch (state)
        {
            case StageState.NotStarted:
                DrawGlyph(context, Grey, 0.4, 18);
                break;
            case StageState.Done:
                DrawGlyph(context, StageBrushes[(int)Stage], 1, 18);
                break;
            case StageState.Failed:
                DrawGlyph(context, Grey, 0.7, 18);
                Draw(context, Cross, Red, new Rect(14, 14, 14, 14));
                break;
            default:
                DrawRing(context, center, radius, state == StageState.Paused);
                break;
        }
    }

    private void DrawGlyph(DrawingContext context, IBrush brush, double opacity, double size)
    {
        using var _ = context.PushOpacity(opacity);
        Draw(context, Glyphs[(int)Stage], brush, new Rect((Size - size) / 2, (Size - size) / 2, size, size));
    }

    /// <summary>The library's canvas is 24×24.</summary>
    private static void Draw(DrawingContext context, Geometry icon, IBrush brush, Rect at)
    {
        using var _ = context.PushTransform(Matrix.CreateScale(at.Width / 24, at.Height / 24) * Matrix.CreateTranslation(at.X, at.Y));
        context.DrawGeometry(brush, null, icon);
    }

    private void DrawRing(DrawingContext context, Point center, double radius, bool paused)
    {
        var brush = paused ? Grey : Blue;
        using var _ = context.PushOpacity(paused ? 0.7 : 1);
        context.DrawEllipse(null, new Pen(Grey, 2.5) { Brush = new SolidColorBrush(Color.Parse("#8A8A8A"), 0.25) }, center, radius, radius);

        double start, sweep;
        if (Progress is { } p)
        {
            start = -90;
            sweep = Math.Clamp(p, 0, 100) / 100 * 360;
        }
        else
        {
            start = Environment.TickCount64 % 1000 / 1000.0 * 360 - 90;
            sweep = 100;
        }
        if (sweep > 0.5)
            context.DrawGeometry(null, new Pen(brush, 2.5, lineCap: PenLineCap.Round), Arc(center, radius, start, Math.Min(sweep, 359.9)));

        if (Progress is { } value)
        {
            var text = new FormattedText(Math.Floor(value).ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, Typeface.Default, 9, brush);
            context.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
        }
        else
        {
            DrawGlyph(context, brush, 1, 14);
        }

        if (paused)
        {
            // Small pause badge at the lower right.
            context.DrawEllipse(Brushes.White, null, new Point(22, 22), 4.5, 4.5);
            Draw(context, Pause, Red, new Rect(15.5, 15.5, 13, 13));
        }
    }

    private static StreamGeometry Arc(Point center, double radius, double startDeg, double sweepDeg)
    {
        Point At(double deg) => new(center.X + radius * Math.Cos(deg * Math.PI / 180), center.Y + radius * Math.Sin(deg * Math.PI / 180));
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        ctx.BeginFigure(At(startDeg), false);
        ctx.ArcTo(At(startDeg + sweepDeg), new Size(radius, radius), 0, sweepDeg > 180, SweepDirection.Clockwise);
        ctx.EndFigure(false);
        return geometry;
    }
}
