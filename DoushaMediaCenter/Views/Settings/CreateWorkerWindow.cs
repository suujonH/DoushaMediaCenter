using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DoushaMediaCenter.Controls;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>"创建 Worker": name and deploy, then optionally pick a domain.</summary>
public sealed class CreateWorkerWindow : ChromeWindow
{
    private readonly ContentControl _page = new();
    private readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _name = new() { Text = "doushamedia", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _action = new() { Content = "创建", Padding = new Thickness(16, 5), Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Right };
    private bool _busy;
    private bool _created;
    private bool _done;

    public CreateWorkerWindow()
    {
        Title = "创建 Worker";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _action.Click += async (_, _) => await CreateAsync();
        _page.Content = new StackPanel
        {
            Spacing = 6,
            Children = { new TextBlock { Text = "名称", FontWeight = FontWeight.SemiBold }, _name },
        };
        Content = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(24, 16, 24, 20),
            Children = { _page, new ScrollViewer { MaxHeight = 160, Content = _status }, _action },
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

    private async Task CreateAsync()
    {
        if (_busy || _done)
            return;
        _busy = true;
        _action.IsEnabled = false;
        _name.IsEnabled = false;
        var lines = new List<string>();
        var progress = new Progress<string>(line =>
        {
            lines.Add(line);
            SetStatus(string.Join("\n", lines));
        });
        try
        {
            var deployer = App.Current.Deployer;
            if (!_created)
            {
                var name = (_name.Text ?? "").Trim();
                SetStatus("检查名称…");
                if (await deployer.CheckNameAsync(name, CancellationToken.None) is { } problem)
                {
                    SetStatus(problem, true);
                    _name.IsEnabled = true;
                    _action.IsEnabled = true;
                    _busy = false;
                    return;
                }
                _created = true;
                await deployer.CreateAsync(name, progress, CancellationToken.None);
            }
            else
                await deployer.UpdateAsync(progress, CancellationToken.None);
            _done = true;
            ShowDomain();
        }
        catch (Exception e)
        {
            SetStatus(e.Message, true);
            _action.Content = "重试";
            _action.IsEnabled = true;
        }
        _busy = false;
    }

    private void ShowDomain()
    {
        var picker = new DomainPicker();
        _ = picker.LoadAsync(null, null);
        _page.Content = new StackPanel
        {
            Spacing = 6,
            Children = { new TextBlock { Text = "域名", FontWeight = FontWeight.SemiBold }, picker.View },
        };
        SetStatus(null);
        _action.Content = "完成";
        _action.IsEnabled = true;
        _action.Click += async (_, _) =>
        {
            if (_busy)
                return;
            _busy = true;
            _action.IsEnabled = false;
            var error = await picker.ApplyAsync(line => SetStatus(line));
            if (error != null)
            {
                SetStatus(error, true);
                _action.IsEnabled = true;
                _busy = false;
                return;
            }
            _busy = false; // OnClosing refuses while busy
            Close(true);
        };
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_busy)
            e.Cancel = true;
        base.OnClosing(e);
    }
}
