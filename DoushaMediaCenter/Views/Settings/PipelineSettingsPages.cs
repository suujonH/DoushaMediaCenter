using Avalonia.Controls;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Sync;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>音频: loudness normalisation.</summary>
public sealed class AudioSettingsView : UserControl
{
    public AudioSettingsView()
    {
        var settings = App.Current.Pipeline;
        var audio = settings.Value.Audio;
        var form = new SettingsForm(settings.Save);
        form.Toggle("响度归一化", () => audio.Normalize, v => audio.Normalize = v);
        form.Number("响度目标 (LUFS)", () => audio.LoudnessTarget, v => audio.LoudnessTarget = v, -40, -5, 0.5, "0.0");
        form.Tip("常用 -16（网络/移动端）、-23（广播）");
        var advanced = form.Advanced();
        advanced.Number("真峰值上限 (dBTP)", () => audio.TruePeak, v => audio.TruePeak = v, -9, 0, 0.5, "0.0");
        Content = form.Panel;
    }
}

/// <summary>发布: the backend (Jellyfin address and API key) and the publish status.</summary>
public sealed class PublishSettingsView : UserControl
{
    public PublishSettingsView()
    {
        var settings = App.Current.Pipeline;
        var publish = settings.Value.Publish;
        var form = new SettingsForm(settings.Save);
        form.Toggle("自动发布", () => publish.AutoPublish, v => publish.AutoPublish = v);
        var address = form.Text("Jellyfin 地址", () => publish.BackendUrl, v => publish.BackendUrl = v, "https://media.example.com");
        form.Text("API Key", () => publish.Token, v => publish.Token = v, secret: true, width: 228);
        form.Tip("Jellyfin 控制台 › API 密钥");
        var test = new Button { Content = "测试连接", Padding = new Avalonia.Thickness(8, 4) };
        var result = new TextBlock { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        form.Row("", SettingsForm.Horizontal(test, result));

        // The Worker carries the address as a variable: tell it once the field is left, not on each key.
        var applied = publish.BackendUrl;
        void Apply()
        {
            if (applied == publish.BackendUrl)
                return;
            applied = publish.BackendUrl;
            App.Current.SettingsChanged();
        }
        address.LostFocus += (_, _) => Apply();
        DetachedFromVisualTree += (_, _) => Apply();
        test.Click += async (_, _) =>
        {
            test.IsEnabled = false;
            result.Text = "测试中…";
            Apply();
            result.Text = await TestAsync(publish.BackendUrl, publish.Token);
            test.IsEnabled = true;
        };

        var publishing = App.Current.Publishing;
        var status = new TextBlock { Text = publishing.Status, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var now = new Button { Content = "立即发布", Padding = new Avalonia.Thickness(8, 4) };
        now.Click += async (_, _) =>
        {
            now.IsEnabled = false;
            try
            {
                await publishing.PublishNowAsync();
            }
            catch (Exception ex)
            {
                status.Text = ex.Message;
            }
            finally
            {
                now.IsEnabled = true;
            }
        };
        form.Row("发布状态", SettingsForm.Horizontal(now, status));

        void OnStatus() => Avalonia.Threading.Dispatcher.UIThread.Post(() => status.Text = publishing.Status);
        AttachedToVisualTree += (_, _) =>
        {
            publishing.StatusChanged += OnStatus;
            status.Text = publishing.Status;
        };
        DetachedFromVisualTree += (_, _) => publishing.StatusChanged -= OnStatus;
        Content = form.Panel;
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>The server answers, and accepts the API key.</summary>
    private static async Task<string> TestAsync(string? address, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https"))
            return "请先填写地址和 API Key";
        try
        {
            using var info = await Http.GetAsync(url.AbsoluteUri.TrimEnd('/') + "/System/Info/Public");
            if (!info.IsSuccessStatusCode)
                return $"地址无法访问（HTTP {(int)info.StatusCode}）";
            await new AdminUsersClient(Http, url, key).ListAsync();
            return "已连接";
        }
        catch (AdminUsersException e)
        {
            return e.Status is 401 or 403 ? "API Key 无效" : e.Status == 404 ? "服务器不支持用户管理接口" : $"连接失败（HTTP {e.Status}）";
        }
        catch (Exception e)
        {
            return $"连接失败：{e.Message}";
        }
    }
}
