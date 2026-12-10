using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using DoushaMediaCenter.Views.Settings;

namespace DoushaMediaCenter.Mcp;

/// <summary>MCP: on/off, status and a one-click client config; port and token under 高级.</summary>
public sealed class McpSettingsView : UserControl
{
    public McpSettingsView()
    {
        var host = App.Current.Mcp;
        var mcp = host.Settings.Value;
        var form = new SettingsForm(() => _ = host.SaveAndApplyAsync());

        form.Toggle("启用 MCP 服务", () => mcp.Enabled, v => mcp.Enabled = v);
        var status = form.Note("");
        void ShowStatus() => status.Text = host.Status;
        Action onStatus = () => Dispatcher.UIThread.Post(ShowStatus);
        AttachedToVisualTree += (_, _) =>
        {
            ShowStatus();
            host.StatusChanged += onStatus;
        };
        DetachedFromVisualTree += (_, _) => host.StatusChanged -= onStatus;

        var copy = new Button { Content = "复制配置", Padding = new Thickness(10, 4) };
        var copied = new TextBlock { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Opacity = 0.6 };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(copy)?.Clipboard is not { } clipboard)
                return;
            await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, host.ClientConfig());
            copied.Text = "已复制";
        };
        form.Row("Agent 配置 (.mcp.json)", SettingsForm.Horizontal(copy, copied));
        form.Note("只监听本机 127.0.0.1。配置同时包含 HTTP 与 stdio（--mcp-stdio，无窗口）两种接入方式，粘贴到 Agent 的 .mcp.json 即可。");

        var advanced = form.Advanced();
        advanced.Number("端口", () => mcp.Port, v => mcp.Port = (int)v, 1, 65535);
        var token = advanced.Text("访问令牌", () => mcp.Token, v => mcp.Token = v, "不需要令牌", secret: true);
        var generate = new Button { Content = "生成令牌", Padding = new Thickness(10, 4) };
        generate.Click += (_, _) => token.Text = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        advanced.Row("客户端以 Authorization: Bearer 发送", generate);

        Content = form.Panel;
    }
}
