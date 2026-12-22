using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Views.Scrape;

namespace DoushaMediaCenter.Views;

/// <summary>The line at the bottom of the main window: how busy CPU, RAM, GPU and VRAM are, every second.</summary>
public sealed class LoadBar : UserControl
{
    private readonly Cell _cpu = new("CPU"), _ram = new("RAM"), _gpu = new("GPU"), _vram = new("VRAM");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private SystemLoad? _load;
    private bool _reading;

    public LoadBar()
    {
        Content = new Border
        {
            Height = 26, Padding = new Thickness(12, 0), BorderThickness = new Thickness(0, 1, 0, 0), [!Border.BorderBrushProperty] = Ui.Line,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 18, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { _cpu, _ram, _gpu, _vram },
            },
        };
        _timer.Tick += (_, _) => _ = ReadAsync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
        _ = ReadAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }

    private async Task ReadAsync()
    {
        if (_reading || TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.Minimized })
            return;
        _reading = true;
        try
        {
            // The driver may take a moment, above all the first time.
            var sample = await Task.Run(() => (_load ??= new SystemLoad()).Read());
            _cpu.Show(sample.Cpu);
            _ram.Show(sample.Ram, sample.RamUsed, sample.RamTotal);
            _gpu.Show(sample.Gpu);
            _vram.Show(sample.Vram, sample.VramUsed ?? 0, sample.VramTotal ?? 0);
        }
        finally
        {
            _reading = false;
        }
    }

    internal static IBrush BrushOf(double percent) => percent < 40 ? Ui.Green : percent < 80 ? Ui.Amber : Ui.Red;

    /// <summary>A name and its value; hidden while there is none.</summary>
    private sealed class Cell : StackPanel
    {
        // As wide as "100%", so nothing moves.
        private readonly TextBlock _value = new() { Width = 34, FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };

        public Cell(string name)
        {
            (Orientation, Spacing, IsVisible, Background) = (Orientation.Horizontal, 6, false, Brushes.Transparent);
            Children.AddRange([Ui.Gray(name), _value]);
        }

        public void Show(double? percent, ulong used = 0, ulong total = 0)
        {
            IsVisible = percent != null;
            if (percent is not { } p)
                return;
            _value.Text = $"{p:0}%";
            _value.Foreground = BrushOf(p);
            if (total > 0)
                ToolTip.SetTip(this, $"{used / 1073741824.0:0.0} / {total / 1073741824.0:0.0} GB");
        }
    }
}
