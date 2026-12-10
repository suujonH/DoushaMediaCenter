using Avalonia;
using Avalonia.Controls;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>刮削: TMDb and MetaTube access and the metadata language.</summary>
public sealed class ScrapeSettingsView : UserControl
{
    public ScrapeSettingsView()
    {
        var settings = App.Current.Pipeline;
        var scrape = settings.Value.Scraping;
        var libraries = App.Current.Libraries;
        var form = new SettingsForm(settings.Save);

        form.Text("元数据语言", () => scrape.Language, v => scrape.Language = v, $"{ScrapeSettings.SystemLanguage()}（跟随系统）", width: 200);
        form.Note("BCP 47 语言代码，例如 zh-CN、zh-TW、ja-JP、en-US。留空则跟随系统界面语言。");

        form.Section("TMDb");
        form.Text("API Key", () => scrape.TmdbApiKey, v => scrape.TmdbApiKey = v, "v3 API Key 或 v4 读访问令牌", secret: true, width: 228);
        form.Note("在 themoviedb.org › 设置 › API 申请。用于“TMDb 电影”和“TMDb 剧集”。");
        AddTest(form, "测试 TMDb", async () =>
        {
            var provider = libraries.FindProvider("TmdbMovie")!;
            var results = await provider.SearchAsync("The Matrix", 1999);
            return results.Count > 0 ? null : "连接成功，但没有搜索结果";
        });

        form.Section("MetaTube");
        form.Text("服务器地址", () => scrape.MetaTubeUrl, v =>
        {
            scrape.MetaTubeUrl = v;
            libraries.ResetProviders();
        }, "http://nas:8080");
        form.Text("令牌", () => scrape.MetaTubeToken, v => scrape.MetaTubeToken = v, "服务器设置了 TOKEN 时填写", secret: true, width: 228);
        form.Text("使用的提供者", () => string.Join(", ", scrape.MetaTubeProviders), v =>
        {
            scrape.MetaTubeProviders = (v ?? "").Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            libraries.ResetProviders();
        }, "留空 = 服务器上的全部提供者");
        form.Note("自建的 MetaTube 服务器。添加媒体时每个提供者是一个刮削站点。");
        AddTest(form, "读取提供者列表", async () =>
        {
            var names = await libraries.ListMetaTubeProvidersAsync();
            return names.Count == 0 ? "服务器没有提供者" : $"连接正常：{string.Join(", ", names)}";
        });

        var advanced = form.Advanced();
        advanced.Text("TMDb API 地址", () => scrape.TmdbApiUrl, v => scrape.TmdbApiUrl = v, "https://api.themoviedb.org/3");
        advanced.Text("TMDb 图片地址", () => scrape.TmdbImageUrl, v => scrape.TmdbImageUrl = v, "https://image.tmdb.org/t/p/original");
        advanced.Note("可填写反向代理地址。");
        Content = form.Panel;
    }

    /// <summary>A button that runs a check; null = "连接正常", other text is shown as is.</summary>
    private static void AddTest(SettingsForm form, string header, Func<Task<string?>> test)
    {
        var button = new Button { Content = "测试", Padding = new Thickness(10, 4) };
        var result = new TextBlock
        {
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, MaxWidth = 320,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12,
        };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            result.Text = "测试中…";
            try
            {
                result.Text = await test() ?? "连接正常";
            }
            catch (Exception e)
            {
                result.Text = e.Message;
            }
            button.IsEnabled = true;
        };
        form.Row(header, SettingsForm.Horizontal(result, button));
    }
}
