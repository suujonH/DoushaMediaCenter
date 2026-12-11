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
        var form = new SettingsForm(settings.Save);

        form.Section("NAS 归档目录");
        form.Folder("归档目录", () => storage.ArchiveRoot, v => storage.ArchiveRoot = v, @"\\nas\MediaArchive");
        form.Note("原始文件永久保存在这里，按 <SHA-256 前两位>/<SHA-256>.<扩展名> 存放。");
        AddTest(form, "测试归档目录", () => Task.Run(() => TestFolder(storage.ArchiveRoot)));
        form.Toggle("归档后删除原片", () => storage.DeleteOriginalAfterArchive, v => storage.DeleteOriginalAfterArchive = v);
        form.Note("开启后，确认编码时 NAS 副本经 SHA-256 校验无误，才删除拖入的原文件（相当于移动到 NAS）。之后播放读取 NAS 副本。");

        AddBucket(form, "S3 分发桶", "待转码的源文件（source/<SHA-256>），转码结束后自动删除。", storage.Distribution);
        AddBucket(form, "S3 媒体桶", "转码产物（media/<SHA-256>/），由 Worker 上传，播放端读取。", storage.Media);

        var advanced = form.Advanced();
        advanced.Folder("工作目录", () => storage.WorkingDirectory, v => storage.WorkingDirectory = v,
            storage.EffectiveWorkingDirectory);
        advanced.Note("程序自己保存的媒体副本放在这里。确认编码后只删除这个目录里的文件；从其他位置拖入的原文件不会被删除。");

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
        form.Text("服务地址", () => bucket.Endpoint, v => bucket.Endpoint = v, "https://s3.example.com（留空为 AWS）");
        form.Text("Access Key ID", () => bucket.AccessKeyId, v => bucket.AccessKeyId = v);
        form.Text("Secret Access Key", () => bucket.SecretAccessKey, v => bucket.SecretAccessKey = v, secret: true, width: 228);
        form.Note(note);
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
        form.Note("EBU R128 两遍 loudnorm。常用：-16（网络/移动端）、-23（广播）。");
        var advanced = form.Advanced();
        advanced.Number("真峰值上限 (dBTP)", () => audio.TruePeak, v => audio.TruePeak = v, -9, 0, 0.5, "0.0");
        form.Note("音频码率在转码预设里设置，且永远不高于源音轨码率。");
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
        form.Text("令牌", () => publish.Token, v => publish.Token = v, "管理员令牌或 Backend 的 API Key", secret: true, width: 228);
        form.Note("发布时把 catalog.db 上传到 Backend（POST /dousha/v1/catalog）。");
        var advanced = form.Advanced();
        advanced.Text("媒体公开地址", () => publish.MediaBaseUrl, v => publish.MediaBaseUrl = v, "可选，例如 https://cdn.example.com");
        advanced.Note($"已发布版本：{publish.CatalogVersion}");
        Content = form.Panel;
    }
}
