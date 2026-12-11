using Avalonia.Controls;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Theming;

namespace DoushaMediaCenter.Views.Settings;

public partial class GlobalSettingsView : UserControl
{
    public GlobalSettingsView()
    {
        InitializeComponent();

        var theme = App.Current.Theme;
        (theme.Current switch
        {
            ThemeMode.Light => LightTheme,
            ThemeMode.Dark => DarkTheme,
            _ => SystemTheme,
        }).IsChecked = true;

        // Changes apply immediately; there is no Save button.
        SystemTheme.IsCheckedChanged += (_, _) => { if (SystemTheme.IsChecked == true) theme.Set(ThemeMode.System); };
        LightTheme.IsCheckedChanged += (_, _) => { if (LightTheme.IsChecked == true) theme.Set(ThemeMode.Light); };
        DarkTheme.IsCheckedChanged += (_, _) => { if (DarkTheme.IsChecked == true) theme.Set(ThemeMode.Dark); };

        var pipeline = App.Current.Pipeline;
        var storage = pipeline.Value.Storage;
        var transfer = pipeline.Value.Transfer;
        var form = new SettingsForm(() =>
        {
            pipeline.Save();
            // Re-applies slots and speed limits (StartPendingWork) and lets waiting jobs start.
            App.Current.SettingsChanged();
        }, Sections);

        form.Section("工作目录");
        // Shown as it is stored, relative to the program when inside its folder; left empty, it goes back to ./temp.
        var workBox = form.Folder("工作目录",
            () => string.IsNullOrWhiteSpace(storage.WorkingDirectory) ? StorageSettings.DefaultWorkingDirectory : storage.WorkingDirectory,
            v => storage.WorkingDirectory = string.IsNullOrWhiteSpace(v) ? StorageSettings.DefaultWorkingDirectory : StorageSettings.RelativeToApp(v));
        void Normalize()
        {
            var shown = string.IsNullOrWhiteSpace(workBox.Text) ? StorageSettings.DefaultWorkingDirectory
                : StorageSettings.RelativeToApp(workBox.Text.Trim());
            if (shown != workBox.Text)
                workBox.Text = shown;
        }
        workBox.LostFocus += (_, _) => Normalize();
        // A folder picked with 浏览… arrives while the box is not focused.
        workBox.TextChanged += (_, _) =>
        {
            if (!workBox.IsFocused && !string.IsNullOrWhiteSpace(workBox.Text))
                Normalize();
        };
        form.Tip("播放和处理优先用本地原片，没有就直接读归档目录；只有编辑需要完整下载时才放在这里");

        form.Section("上传");
        form.Number("同时上传数量", () => transfer.MaxConcurrentUploads, v => transfer.MaxConcurrentUploads = (int)v,
            1, TransferSettings.MaxUploadsLimit);
        form.Tip("归档到 NAS 和上传分发桶合计");
        form.Number("上传限速 (KB/s，0 为不限)", () => transfer.UploadLimitKBps, v => transfer.UploadLimitKBps = (int)v,
            0, 10_000_000, 512);
        form.Tip("所有上传合计");
        form.Number("下载限速 (KB/s，0 为不限)", () => transfer.DownloadLimitKBps, v => transfer.DownloadLimitKBps = (int)v,
            0, 10_000_000, 512);
        form.Tip("本程序从 NAS 归档读回数据的速度；播放和 ffmpeg 直接读取不受限");
    }
}
