using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Views;

/// <summary>选择 CRF of one transcode job (from the transcode list's menu): test encodes and the CRF of each rung, see EncodePage.</summary>
public sealed class CrfWindow : ChromeWindow
{
    private readonly TranscodeJobRecord _job;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ContentControl _page = new() { Margin = new Thickness(12, 4, 12, 12) };
    private readonly TextBlock _status = new()
    {
        Text = "正在查找文件",
        Opacity = 0.7,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
    };
    private EncodePage? _encodePage;
    private bool _closed;

    public CrfWindow(TranscodeJobRecord job)
    {
        _job = job;
        Title = $"选择 CRF · {job.FileName}";
        Width = 1280;
        Height = 800;
        MinWidth = 960;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _page.Content = _status;
        Content = _page;
        Opened += (_, _) => _ = OpenAsync();
    }

    private async Task OpenAsync()
    {
        try
        {
            // The NAS may be slow: never look for the file on the UI thread.
            var source = await Task.Run(() => App.Current.Transcode.LocateOrFetchAsync(_job, null, CancellationToken.None));
            if (_closed)
                return;
            if (source == null)
            {
                _status.Text = "找不到本地文件或 NAS 归档";
                return;
            }
            var geometry = await App.Current.Edit.InfoAsync(source, _lifetime.Token);
            if (_closed)
                return;
            _encodePage = new EncodePage(_job, source, geometry);
            _page.Content = _encodePage;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Error("Crf", $"打开 {_job.FileName} 的选择 CRF 窗口失败：{e.Message}");
            if (!_closed)
                _status.Text = $"打开失败：{e.Message}";
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closed = true;
        _lifetime.Cancel();
        _encodePage?.Shutdown();
        // Trial files of this window go away (the session is keyed by the job's hash).
        var (svc, sha) = (App.Current.Edit, _job.Sha256);
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            svc.Sessions.Delete(sha);
        });
    }
}
