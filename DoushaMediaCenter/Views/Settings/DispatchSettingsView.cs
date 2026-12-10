using System.Net.NetworkInformation;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>分发 Worker: the embedded dispatch server, the join secret and a ready-made worker command.</summary>
public sealed class DispatchSettingsView : UserControl
{
    public DispatchSettingsView()
    {
        var settings = App.Current.Pipeline;
        var dispatch = settings.Value.Dispatch;
        var form = new SettingsForm(() =>
        {
            settings.Save();
            App.Current.SettingsChanged();
        });

        form.Toggle("启用分发服务", () => dispatch.Enabled, v => dispatch.Enabled = v);
        form.Number("端口", () => dispatch.Port, v => dispatch.Port = (int)v, 1, 65535);
        var status = form.Note("");
        void ShowStatus() => status.Text = App.Current.DispatchStatus;
        Action onStatus = () => Avalonia.Threading.Dispatcher.UIThread.Post(ShowStatus);
        AttachedToVisualTree += (_, _) =>
        {
            ShowStatus();
            App.Current.DispatchStatusChanged += onStatus;
        };
        DetachedFromVisualTree += (_, _) => App.Current.DispatchStatusChanged -= onStatus;

        form.Section("加入 Worker");
        var secret = form.Copyable("加入密钥", dispatch.JoinSecret ?? "");
        var command = form.Copyable("Worker 命令", Command(dispatch), 360);
        form.Note("在转码机上运行这条命令即可加入；之后启动 Worker 不需要参数。");
        var regenerate = new Button { Content = "重新生成密钥", Padding = new Thickness(10, 4) };
        regenerate.Click += (_, _) =>
        {
            dispatch.JoinSecret = DispatchSettings.NewSecret();
            settings.Save();
            secret.Text = dispatch.JoinSecret;
            command.Text = Command(dispatch);
        };
        form.Row("已加入的 Worker 不受影响", regenerate);

        form.Section("每台 Worker");
        form.Number("同时任务数", () => dispatch.MaxSlots, v => dispatch.MaxSlots = (int)v, 1, 16);
        form.Number("CPU 上限 (%)", () => dispatch.CpuLimit, v => dispatch.CpuLimit = (int)v, 10, 100, 10);

        var advanced = form.Advanced();
        advanced.Text("对外地址", () => dispatch.PublicHost, v =>
        {
            dispatch.PublicHost = v;
            command.Text = Command(dispatch);
        }, LanAddress() ?? "自动");
        advanced.Number("无响应收回 (分钟)", () => dispatch.ReclaimMinutes, v => dispatch.ReclaimMinutes = (int)v, 5, 600, 5);
        advanced.Number("源文件链接有效期 (小时)", () => dispatch.SourceUrlHours, v => dispatch.SourceUrlHours = (int)v, 1, 168);

        Content = form.Panel;
    }

    private static string Command(DispatchSettings dispatch) =>
        $"dousha-worker --server http://{(string.IsNullOrWhiteSpace(dispatch.PublicHost) ? LanAddress() ?? "localhost" : dispatch.PublicHost)}:{dispatch.Port} --join {dispatch.JoinSecret}";

    /// <summary>The IPv4 address of the first active interface with a gateway (the LAN address), else any non-loopback one.</summary>
    public static string? LanAddress()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => (Properties: n.GetIPProperties(), Interface: n))
                .OrderByDescending(n => n.Properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .SelectMany(n => n.Properties.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            return candidates.FirstOrDefault()?.Address.ToString();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }
}
