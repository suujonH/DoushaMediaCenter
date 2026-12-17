using Avalonia;
using Avalonia.Controls;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Scraping;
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
        form.Tip("例如 zh-CN、zh-TW、ja-JP、en-US");

        form.Section("TMDb");
        var key = form.Text("API Key", () => scrape.TmdbApiKey, v => scrape.TmdbApiKey = v, secret: true, width: 228);
        ((SettingItem)form.Panel.Children[^1]).HeaderExtra = LinkIcon("https://www.themoviedb.org/settings/api", "申请 API Key");
        AddKeyTest(form, key, async () =>
        {
            var provider = libraries.FindProvider("TmdbMovie")!;
            var results = await provider.SearchAsync("The Matrix", 1999);
            return results.Count > 0 ? null : "连接成功，但没有搜索结果";
        });

        form.Section("MetaTube");
        form.Text("使用的站点", () => string.Join(", ", scrape.MetaTubeProviders), v =>
        {
            scrape.MetaTubeProviders = (v ?? "").Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            libraries.ResetProviders();
        }, "全部");
        form.Text("标题模板", () => scrape.MetaTubeTitle, v =>
        {
            scrape.MetaTubeTitle = v;
            // Titles found before were made with the old one.
            libraries.ResetProviders();
        }, TitleTemplate.Default);
        form.Tip("可用：" + string.Join(" ", TitleTemplate.Names.Select(n => $"{{{n}}}")));
        AddTest(form, "MetaTube 服务", async () =>
        {
            var names = await libraries.ListMetaTubeProvidersAsync();
            return names.Count == 0 ? "服务器没有站点" : $"连接正常：{string.Join(", ", names)}";
        });

        var advanced = form.Advanced();
        advanced.Text("TMDb API 地址", () => scrape.TmdbApiUrl, v => scrape.TmdbApiUrl = v, "https://api.themoviedb.org/3");
        advanced.Text("TMDb 图片地址", () => scrape.TmdbImageUrl, v => scrape.TmdbImageUrl = v, "https://image.tmdb.org/t/p/original");
        advanced.Text("MetaTube 服务器", () => scrape.MetaTubeUrl, v =>
        {
            scrape.MetaTubeUrl = v;
            libraries.ResetProviders();
        }, App.Current.MetaTube.IsAvailable ? "本机（自动启动）" : "http://nas:8080");
        advanced.Text("MetaTube 令牌", () => scrape.MetaTubeToken, v => scrape.MetaTubeToken = v, secret: true, width: 228);
        Content = form.Panel;
    }

    /// <summary>A small "open in browser" icon.</summary>
    private static Button LinkIcon(string url, string tip)
    {
        var button = new Button
        {
            Padding = new Thickness(4), Background = Avalonia.Media.Brushes.Transparent,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Content = new PathIcon
            {
                Width = 12, Height = 12, Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#3B82F6")),
                Data = Avalonia.Media.Geometry.Parse("M14,3 H21 V10 H19 V6.4 L10.4,15 L9,13.6 L17.6,5 H14 Z M3,5 H11 V7 H5 V19 H17 V13 H19 V21 H3 Z"),
            },
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                Log.Warning("Settings", $"Could not open {url}: {e.Message}");
            }
        };
        return button;
    }

    /// <summary>A 测试 button after the key's 显示: success (null) plays the green tick, anything else is shown under the row.</summary>
    private void AddKeyTest(SettingsForm form, TextBox key, Func<Task<string?>> test)
    {
        var button = new Button { Content = "测试", Padding = new Thickness(8, 4) };
        var error = new TextBlock
        {
            FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false,
            Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E5484D")),
        };
        void Show(string? text)
        {
            error.Text = text;
            error.IsVisible = text != null;
        }
        key.TextChanged += (_, _) => Show(null);
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            Show(null);
            try
            {
                var problem = await test();
                Show(problem);
                if (problem == null)
                    (TopLevel.GetTopLevel(this) as SettingsWindow)?.ShowSuccess();
            }
            catch (Exception e)
            {
                Show(e.Message);
            }
            button.IsEnabled = true;
        };
        // The key box and its 显示 button share a panel.
        ((Panel)key.Parent!).Children.Add(button);
        form.Panel.Children.Add(error);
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
