using Avalonia.Controls;
using DoushaMediaCenter.Settings;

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

/// <summary>发布: backend URL and token for uploading catalog.db.</summary>
public sealed class PublishSettingsView : UserControl
{
    public PublishSettingsView()
    {
        var settings = App.Current.Pipeline;
        var publish = settings.Value.Publish;
        var form = new SettingsForm(settings.Save);
        form.Toggle("自动发布", () => publish.AutoPublish, v => publish.AutoPublish = v);
        form.Text("Backend 地址", () => publish.BackendUrl, v => publish.BackendUrl = v, "https://media.example.com");
        form.Text("令牌", () => publish.Token, v => publish.Token = v, secret: true, width: 228);
        form.Tip("管理员令牌或 Backend 的 API Key");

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

        var advanced = form.Advanced();
        const string catalogMode = "catalog.db（旧 Backend）";
        const string syncMode = "同步（新后端）";
        advanced.Choice("发布方式", new[] { catalogMode, syncMode },
            () => publish.Mode == PublishMode.Sync ? syncMode : catalogMode,
            v => publish.Mode = v == syncMode ? PublishMode.Sync : PublishMode.Catalog, 220);
        advanced.Text("媒体公开地址", () => publish.MediaBaseUrl, v => publish.MediaBaseUrl = v, "https://cdn.example.com");
        advanced.Row("已发布版本", new TextBlock { Text = publish.CatalogVersion.ToString(), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        Content = form.Panel;
    }
}
