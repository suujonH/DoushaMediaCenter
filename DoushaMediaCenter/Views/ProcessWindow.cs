using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Processing of one video (from the transcode list's menu). 视频: 去除 LOGO — the logos are found on opening (the ones in
/// corners are ticked), shown on a frame, and repainted with LTX-Video; the file is then replaced (new hash).
/// 音频: nothing yet.
/// </summary>
public sealed class ProcessWindow : ChromeWindow
{
    private readonly TranscodeJobRecord _job;
    private readonly Action<TranscodeJobRecord> _replaced;
    private readonly ContentControl _video = new();
    private CancellationTokenSource? _running;

    public ProcessWindow(TranscodeJobRecord job, Action<TranscodeJobRecord> replaced)
    {
        _job = job;
        _replaced = replaced;
        Title = $"处理 · {job.FileName}";
        Width = 760;
        Height = 620;
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new TabControl
        {
            Margin = new Thickness(12, 4, 12, 12),
            ItemsSource = new[]
            {
                new TabItem { Header = "视频", Content = _video },
                new TabItem
                {
                    Header = "音频",
                    Content = new TextBlock { Text = "暂无", Opacity = 0.6, Margin = new Thickness(4, 16) },
                },
            },
        };
        _video.Content = Busy("正在查找 LOGO");
        Opened += (_, _) => _ = DetectAsync();
        // Repainting runs until it is cancelled; closing asks it to stop.
        Closing += (_, _) => _running?.Cancel();
    }

    private static Control Busy(string text) => new StackPanel
    {
        Spacing = 10, Margin = new Thickness(4, 24), HorizontalAlignment = HorizontalAlignment.Center,
        Children = { new ProgressBar { IsIndeterminate = true, Width = 240, Height = 4 }, new TextBlock { Text = text, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center } },
    };

    private async Task DetectAsync()
    {
        try
        {
            var found = await Task.Run(() => App.Current.Transcode.DetectLogosAsync(_job.Sha256));
            ShowLogos(found);
        }
        catch (Exception e)
        {
            Log.Error("Delogo", $"查找 {_job.FileName} 的 LOGO 失败：{e.Message}");
            _video.Content = new TextBlock { Text = $"查找 LOGO 失败：{e.Message}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 16) };
        }
    }

    /// <summary>The frame with every logo found outlined; ticked ones (the corners at first) are removed.</summary>
    private void ShowLogos(LogoDetection found)
    {
        var accent = this.FindResource("SystemControlForegroundAccentBrush") as IBrush ?? Brushes.DodgerBlue;
        var picture = new Panel { Width = found.Width, Height = found.Height };
        if (found.Frame != null)
            picture.Children.Add(new Image { Source = new Bitmap(found.Frame), Width = found.Width, Height = found.Height });
        // Transparent background: the canvas takes the drags that mark a region (in source pixels, the Viewbox scales).
        var overlay = new Canvas { Width = found.Width, Height = found.Height, Background = Brushes.Transparent };
        picture.Children.Add(overlay);

        var picks = new WrapPanel { ItemSpacing = 16, LineSpacing = 4 };
        var chosen = new List<(LogoBox Box, CheckBox Check)>();
        var start = new Button { Content = "去除 LOGO", Classes = { "accent" }, Padding = new Thickness(16, 5) };
        void Update() => start.IsEnabled = _running == null && chosen.Any(c => c.Check.IsChecked == true);
        void Add(LogoBox box, bool ticked)
        {
            var outline = new Rectangle { Width = box.W + 8, Height = box.H + 8, StrokeThickness = 4 };
            Canvas.SetLeft(outline, box.X - 4);
            Canvas.SetTop(outline, box.Y - 4);
            overlay.Children.Add(outline);
            var check = new CheckBox { IsChecked = ticked, Content = $"{Where(box, found)} · {box.W}×{box.H}" };
            void Paint()
            {
                outline.Stroke = check.IsChecked == true ? accent : new SolidColorBrush(Colors.White, 0.6);
                outline.StrokeDashArray = check.IsChecked == true ? null : [3, 3];
            }
            check.IsCheckedChanged += (_, _) =>
            {
                Paint();
                Update();
            };
            Paint();
            picks.Children.Add(check);
            chosen.Add((box, check));
            Update();
        }
        foreach (var box in found.Boxes)
            Add(box, box.Corner);

        // Dragging on the picture marks a region (moving logos are not found by detection).
        var drawing = new Rectangle { Stroke = accent, StrokeThickness = 3, IsVisible = false };
        overlay.Children.Add(drawing);
        Point? from = null;
        Rect Marked(Point to) => new Rect(from!.Value, to).Intersect(new Rect(0, 0, found.Width, found.Height));
        overlay.PointerPressed += (_, e) =>
        {
            if (_running != null || !e.GetCurrentPoint(overlay).Properties.IsLeftButtonPressed)
                return;
            from = e.GetPosition(overlay);
            e.Pointer.Capture(overlay);
        };
        overlay.PointerMoved += (_, e) =>
        {
            if (from == null)
                return;
            var r = Marked(e.GetPosition(overlay));
            Canvas.SetLeft(drawing, r.X);
            Canvas.SetTop(drawing, r.Y);
            drawing.Width = r.Width;
            drawing.Height = r.Height;
            drawing.IsVisible = true;
        };
        overlay.PointerReleased += (_, e) =>
        {
            if (from == null)
                return;
            var r = Marked(e.GetPosition(overlay));
            from = null;
            drawing.IsVisible = false;
            e.Pointer.Capture(null);
            if (r.Width >= 16 && r.Height >= 16)
                Add(new LogoBox((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height), true);
        };

        var moving = new CheckBox { Content = "LOGO 会移动（逐帧跟踪）" };
        var status = new TextBlock { Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, IsVisible = false };
        var cancel = new Button { Content = "取消", Padding = new Thickness(16, 5), IsVisible = false };
        status.Text = found.Boxes.Count == 0 ? "没有找到 LOGO，可在画面上拖动框选" : "可在画面上拖动框选更多区域";

        start.Click += async (_, _) =>
        {
            var boxes = chosen.Where(c => c.Check.IsChecked == true).Select(c => c.Box).ToList();
            _running = new CancellationTokenSource();
            Update();
            bar.IsVisible = cancel.IsVisible = true;
            bar.Value = 0;
            var progress = new Progress<(double Done, string Text)>(p =>
            {
                bar.Value = p.Done;
                status.Text = $"{p.Text}  {p.Done:P0}";
            });
            try
            {
                var token = _running.Token;
                var track = moving.IsChecked == true;
                await Task.Run(() => App.Current.Transcode.RemoveLogosAsync(_job.Sha256, boxes, track, found.At, token, progress));
                status.Text = "已完成，已替换本地文件与归档";
                if (App.Current.Transcode.Store.Get(_job.Id) is { } updated)
                    _replaced(updated);
            }
            catch (OperationCanceledException)
            {
                status.Text = "已取消";
            }
            catch (Exception e)
            {
                Log.Error("Delogo", $"去除 {_job.FileName} 的 LOGO 失败：{e.Message}");
                status.Text = $"失败：{e.Message}";
            }
            finally
            {
                _running = null;
                bar.IsVisible = cancel.IsVisible = false;
                Update();
            }
        };
        cancel.Click += (_, _) => _running?.Cancel();

        var actions = new DockPanel { LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, start } };
        DockPanel.SetDock(buttons, Avalonia.Controls.Dock.Right);
        actions.Children.Add(buttons);
        actions.Children.Add(status);

        var body = new DockPanel { Margin = new Thickness(4, 12, 4, 4) };
        var bottom = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(0, 12, 0, 0),
            Children = { picks, moving, bar, actions },
        };
        DockPanel.SetDock(bottom, Avalonia.Controls.Dock.Bottom);
        body.Children.Add(bottom);
        body.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = picture });
        _video.Content = body;
    }

    private static string Where(LogoBox box, LogoDetection found)
    {
        var cx = box.X + box.W / 2.0;
        var cy = box.Y + box.H / 2.0;
        var v = cy < found.Height / 3.0 ? "上" : cy > found.Height * 2 / 3.0 ? "下" : "";
        var h = cx < found.Width / 3.0 ? "左" : cx > found.Width * 2 / 3.0 ? "右" : "";
        return h + v is { Length: > 0 } where ? where : "中间";
    }
}
