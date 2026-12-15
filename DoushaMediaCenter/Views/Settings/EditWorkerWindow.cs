using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>"编辑 Worker": change the custom domain.</summary>
public sealed class EditWorkerWindow : ChromeWindow
{
    private readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private bool _busy;

    public EditWorkerWindow()
    {
        var worker = App.Current.Pipeline.Value.Cloudflare.Worker;
        Title = $"编辑 Worker · {worker?.Name}";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var picker = new DomainPicker();
        _ = picker.LoadAsync(worker?.ZoneName, worker?.Hostname);
        var save = new Button { Content = "保存", Padding = new Thickness(16, 5), Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Right };
        save.Click += async (_, _) =>
        {
            if (_busy)
                return;
            _busy = true;
            save.IsEnabled = false;
            var error = await picker.ApplyAsync(line => SetStatus(line));
            if (error != null)
            {
                SetStatus(error, true);
                save.IsEnabled = true;
                _busy = false;
                return;
            }
            _busy = false;
            Close(true);
        };
        Content = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(24, 16, 24, 20),
            Children =
            {
                new TextBlock { Text = "域名", FontWeight = FontWeight.SemiBold },
                picker.View,
                _status,
                save,
            },
        };
    }

    private void SetStatus(string? text, bool error = false)
    {
        _status.Text = text;
        if (error)
            _status.Foreground = new SolidColorBrush(Color.Parse("#E5484D"));
        else
            _status.ClearValue(TextBlock.ForegroundProperty); // a null brush would draw nothing
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_busy)
            e.Cancel = true;
        base.OnClosing(e);
    }
}
