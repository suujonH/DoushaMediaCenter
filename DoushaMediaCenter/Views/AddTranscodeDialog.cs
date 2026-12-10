using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views;

/// <summary>"加入转码": pick a preset (the default is preselected) and whether to confirm at once.</summary>
public sealed class AddTranscodeDialog : ChromeWindow
{
    private readonly ComboBox _presets;
    private readonly CheckBox _confirm;

    public AddTranscodeDialog(int fileCount, PipelineSettings settings)
    {
        Title = "加入转码";
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _presets = new ComboBox { ItemsSource = settings.Presets.ToList(), SelectedItem = settings.FindPreset(null), MinWidth = 220 };
        var description = new TextBlock { FontSize = 12, Opacity = 0.7, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 380 };
        _presets.SelectionChanged += (_, _) => description.Text = Describe(_presets.SelectedItem as TranscodePreset);
        description.Text = Describe(Preset);
        _confirm = new CheckBox { Content = "立即确认编码（归档到 NAS 并上传到分发桶）", IsChecked = settings.ConfirmOnAdd };

        var ok = new Button { Content = "加入转码", IsDefault = true, Padding = new Thickness(16, 5), Classes = { "accent" } };
        var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(16, 5) };
        ok.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);

        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(24, 16, 24, 20), Width = 400 };
        panel.Children.Add(new TextBlock { Text = $"{fileCount} 个文件", FontWeight = Avalonia.Media.FontWeight.SemiBold });
        panel.Children.Add(new SettingItem { Header = "预设", Content = _presets });
        panel.Children.Add(description);
        panel.Children.Add(_confirm);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, ok },
        });
        Content = panel;
    }

    public TranscodePreset Preset => _presets.SelectedItem as TranscodePreset ?? App.Current.Pipeline.Value.FindPreset(null);

    public bool ConfirmNow => _confirm.IsChecked == true;

    /// <summary>One line on what the preset makes; rungs and caps are fitted to each file.</summary>
    public static string Describe(TranscodePreset? preset) => preset == null ? "" :
        $"{string.Join(" + ", preset.Codecs.Select(c => c == "h264" ? $"H.264 CRF {preset.CrfH264:0.#}" : $"H.265 CRF {preset.CrfH265:0.#}"))} · " +
        $"阶梯 {string.Join("/", preset.Heights)}p 中按源分辨率选取{(preset.MaxRungs > 0 ? $"（最多 {preset.MaxRungs} 档）" : "")}，不放大 · " +
        $"1080p 上限 {(preset.Codecs.Contains("h265") ? preset.MaxKbps1080H265 : preset.MaxKbps1080H264)} kbps 按像素换算 · " +
        $"AAC {preset.AudioKbps} kbps（不超过源）{(preset.IncludeSubtitles ? " · 含字幕" : "")}";
}
