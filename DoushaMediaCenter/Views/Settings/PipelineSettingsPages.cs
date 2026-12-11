using Avalonia.Controls;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>存储: NAS archive, S3 distribution and media buckets.</summary>
public sealed class StorageSettingsView : UserControl
{
    public StorageSettingsView()
    {
        var settings = App.Current.Pipeline;
        var storage = settings.Value.Storage;
        // Saving also lets the transcode list pick up work (archive, auto-upload) the new settings allow.
        var form = new SettingsForm(() =>
        {
            settings.Save();
            App.Current.SettingsChanged();
        });

        form.Section("NAS 归档目录");
        form.Folder("归档目录", () => storage.ArchiveRoot, v => storage.ArchiveRoot = v, @"\\nas\MediaArchive");
        form.Tip("原始文件永久保存在这里，按 SHA-256 命名");
        AddTest(form, "测试归档目录", () => Task.Run(() => TestFolder(storage.ArchiveRoot)));

        AddBucket(form, "S3 分发桶", "待转码的源文件，转码结束后自动删除", storage.Distribution);
        form.Toggle("自动上传分发桶", () => storage.AutoUploadBucket, v => storage.AutoUploadBucket = v);
        form.Tip("开：文件加入转码列表后立即上传源文件；关：确认编码时再上传，也可手动上传");
        AddBucket(form, "S3 媒体桶", "转码产物，播放端从这里读取", storage.Media);

        var advanced = form.Advanced();
        advanced.Folder("工作目录", () => storage.WorkingDirectory, v => storage.WorkingDirectory = v,
            storage.EffectiveWorkingDirectory);
        advanced.Tip("程序自己保存的媒体副本，确认编码后删除");

        Content = form.Panel;
    }

    /// <summary>A button that runs a check and shows "连接正常" or the error next to it.</summary>
    private static void AddTest(SettingsForm form, string header, Func<Task<string?>> test)
    {
        var button = new Button { Content = "测试", Padding = new Avalonia.Thickness(10, 4) };
        var result = new TextBlock { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, MaxWidth = 320,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12 };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            result.Text = "测试中…";
            string? error;
            try
            {
                error = await test();
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            result.Text = error ?? "连接正常";
            button.IsEnabled = true;
        };
        form.Row(header, SettingsForm.Horizontal(result, button));
    }

    private static string? TestFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "未设置";
        if (!Directory.Exists(path))
            return "无法访问该目录";
        try
        {
            var probe = Path.Combine(path, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "不可写入：" + e.Message;
        }
    }

    private static void AddBucket(SettingsForm form, string title, string note, S3Location bucket)
    {
        form.Section(title);
        form.Text("桶名", () => bucket.Bucket, v => bucket.Bucket = v);
        form.Tip(note);
        form.Text("服务地址", () => bucket.Endpoint, v => bucket.Endpoint = v, "AWS");
        form.Text("Access Key ID", () => bucket.AccessKeyId, v => bucket.AccessKeyId = v);
        form.Text("Secret Access Key", () => bucket.SecretAccessKey, v => bucket.SecretAccessKey = v, secret: true, width: 228);
        AddTest(form, $"测试{title}", async () =>
        {
            if (!bucket.IsConfigured)
                return "请先填写桶名、Access Key ID 和 Secret Access Key";
            using var s3 = new Transcode.S3Storage(bucket);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await s3.TestAsync(timeout.Token);
        });
        var advanced = form.Advanced($"{title} · 高级");
        advanced.Text("区域", () => bucket.Region, v => bucket.Region = v ?? "us-east-1", "us-east-1");
        advanced.Toggle("路径式访问（ForcePathStyle）", () => bucket.ForcePathStyle, v => bucket.ForcePathStyle = v);
    }
}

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
        form.Text("Backend 地址", () => publish.BackendUrl, v => publish.BackendUrl = v, "https://media.example.com");
        form.Text("令牌", () => publish.Token, v => publish.Token = v, secret: true, width: 228);
        form.Tip("管理员令牌或 Backend 的 API Key");
        var advanced = form.Advanced();
        advanced.Text("媒体公开地址", () => publish.MediaBaseUrl, v => publish.MediaBaseUrl = v, "https://cdn.example.com");
        advanced.Row("已发布版本", new TextBlock { Text = publish.CatalogVersion.ToString(), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        Content = form.Panel;
    }
}
