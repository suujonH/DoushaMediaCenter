using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DoushaMediaCenter.Cloudflare;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>Cloudflare: API Key (never logged), connection test and the permissions it found missing.</summary>
public sealed class CloudflareSettingsView : UserControl
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public CloudflareSettingsView()
    {
        var settings = App.Current.Pipeline;
        var cf = settings.Value.Cloudflare;

        var box = new TextBox { Text = cf.ApiToken ?? "", PasswordChar = '•', HorizontalAlignment = HorizontalAlignment.Stretch };
        var test = new Button { Content = "测试连接", Padding = new Thickness(10, 4) };
        var show = new CheckBox { Content = "显示 API Key" };
        var create = new Button
        {
            Content = "创建 Key", Padding = new Thickness(4, 2), Background = Brushes.Transparent,
            Foreground = new SolidColorBrush(Color.Parse("#3B82F6")), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        var result = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };

        void Show(string? text, bool error = false)
        {
            result.Text = text;
            if (error)
                result.Foreground = new SolidColorBrush(Color.Parse("#E5484D"));
            else
                result.ClearValue(TextBlock.ForegroundProperty); // a null brush would draw nothing
        }

        if (cf.Verified)
            Show($"已连接：{cf.AccountName}");
        else if (cf.Missing.Count > 0)
            Show("缺少权限：" + string.Join("、", cf.Missing), true);

        box.TextChanged += (_, _) =>
        {
            var value = string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
            if (value == cf.ApiToken)
                return;
            cf.ApiToken = value;
            cf.Verified = false;
            settings.Save();
            Show(null);
        };
        show.IsCheckedChanged += (_, _) => box.PasswordChar = show.IsChecked == true ? '\0' : '•';
        create.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(CloudflareClient.CreateTokenUrl()) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                Show(e.Message, true);
            }
        };
        test.Click += async (_, _) =>
        {
            if (string.IsNullOrEmpty(cf.ApiToken))
            {
                Show("请先填写 API Key", true);
                return;
            }
            test.IsEnabled = false;
            Show("测试中…");
            try
            {
                var check = await new CloudflareClient(Http, () => cf.ApiToken).CheckAsync(CancellationToken.None);
                cf.TokenId = check.TokenId;
                cf.AccountId = check.AccountId;
                cf.AccountName = check.AccountName;
                cf.Missing = check.Missing.ToList();
                cf.Verified = check.Error == null && check.Missing.Count == 0;
                settings.Save();
                _ = App.Current.CloudflareUsage.RefreshAsync();
                if (check.Error != null)
                    Show(check.Error, true);
                else if (check.Missing.Count > 0)
                    Show("缺少权限：" + string.Join("、", check.Missing), true);
                else
                {
                    Show($"已连接：{check.AccountName}");
                    // Null when another page was opened meanwhile.
                    (TopLevel.GetTopLevel(this) as SettingsWindow)?.ShowSuccess();
                }
            }
            catch (Exception e)
            {
                Show(e.Message, true);
            }
            test.IsEnabled = true;
        };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(new TextBlock { Text = "API Key", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(test, 1);
        head.Children.Add(test);

        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        foot.Children.Add(show);
        Grid.SetColumn(create, 1);
        foot.Children.Add(create);

        Content = new StackPanel { Spacing = 8, Children = { head, box, foot, result, new CloudflareUsageView(App.Current.CloudflareUsage) } };
    }
}
