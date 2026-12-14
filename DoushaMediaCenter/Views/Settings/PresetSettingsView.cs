using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>转码预设: the default preset, and editing, adding and removing presets.</summary>
public sealed class PresetSettingsView : UserControl
{
    public static readonly string[] EncoderPresets = ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];

    private readonly JsonSettings<PipelineSettings> _settings = App.Current.Pipeline;
    private readonly ComboBox _defaultPicker = new() { MinWidth = 200 };
    private readonly ComboBox _editPicker = new() { MinWidth = 200 };
    private readonly ContentControl _editor = new();

    public PresetSettingsView()
    {
        var value = _settings.Value;
        var form = new SettingsForm(_settings.Save);
        form.Row("默认预设", _defaultPicker);
        _defaultPicker.SelectionChanged += (_, _) =>
        {
            if (_defaultPicker.SelectedItem is TranscodePreset preset && value.DefaultPreset != preset.Name)
            {
                value.DefaultPreset = preset.Name;
                _settings.Save();
            }
        };
        form.Tip("加入转码列表后直接归档、上传并交给 Worker");

        form.Section("编辑预设");
        var add = new Button { Content = "新建", Padding = new Thickness(8, 4) };
        var copy = new Button { Content = "复制", Padding = new Thickness(8, 4) };
        var remove = new Button { Content = "删除", Padding = new Thickness(8, 4) };
        var reset = new Button { Content = "恢复默认", Padding = new Thickness(8, 4) };
        form.Row("预设", SettingsForm.Horizontal(_editPicker, add, copy, remove));
        form.Panel.Children.Add(_editor);
        form.Row("把所有预设恢复为内置默认", reset);
        var advanced = form.Advanced();
        advanced.Text("试编码 Python", () => value.Tools.Python,
            v => value.Tools.Python = string.IsNullOrWhiteSpace(v) ? "python" : v.Trim());
        advanced.Tip("「选择 CRF」的试编码用它运行，需要 opencv-python 和 numpy");

        _editPicker.SelectionChanged += (_, _) => ShowEditor(_editPicker.SelectedItem as TranscodePreset);
        add.Click += (_, _) => AddPreset(new TranscodePreset { Name = UniqueName("新预设") });
        copy.Click += (_, _) =>
        {
            if (_editPicker.SelectedItem is TranscodePreset preset)
            {
                var clone = preset.Clone();
                clone.Name = UniqueName(preset.Name + " 副本");
                AddPreset(clone);
            }
        };
        remove.Click += (_, _) =>
        {
            if (_editPicker.SelectedItem is not TranscodePreset preset || value.Presets.Count <= 1)
                return;
            value.Presets.Remove(preset);
            _settings.Save();
            Refresh(value.Presets.FirstOrDefault());
        };
        reset.Click += (_, _) =>
        {
            value.Presets = TranscodePreset.Defaults();
            value.DefaultPreset = TranscodePreset.StandardName;
            _settings.Save();
            Refresh(value.Presets[0]);
        };

        Refresh(value.FindPreset(value.DefaultPreset));
        Content = form.Panel;
    }

    private void AddPreset(TranscodePreset preset)
    {
        _settings.Value.Presets.Add(preset);
        _settings.Save();
        Refresh(preset);
    }

    private string UniqueName(string name)
    {
        var candidate = name;
        for (var i = 2; _settings.Value.Presets.Any(p => p.Name == candidate); i++)
            candidate = $"{name} {i}";
        return candidate;
    }

    private void Refresh(TranscodePreset? select)
    {
        var presets = _settings.Value.Presets.ToList();
        _defaultPicker.ItemsSource = presets;
        _defaultPicker.SelectedItem = _settings.Value.FindPreset(_settings.Value.DefaultPreset);
        _editPicker.ItemsSource = presets;
        _editPicker.SelectedItem = select;
    }

    private void ShowEditor(TranscodePreset? preset)
    {
        if (preset == null)
        {
            _editor.Content = null;
            return;
        }
        var value = _settings.Value;
        var form = new SettingsForm(_settings.Save);
        form.Text("名称", () => preset.Name, v =>
        {
            if (string.IsNullOrWhiteSpace(v) || value.Presets.Any(p => p != preset && p.Name == v))
                return;
            if (value.DefaultPreset == preset.Name)
                value.DefaultPreset = v;
            preset.Name = v;
        });

        var h265 = new CheckBox { Content = "H.265", IsChecked = preset.Codecs.Contains("h265") };
        var h264 = new CheckBox { Content = "H.264", IsChecked = preset.Codecs.Contains("h264") };
        void SetCodecs()
        {
            var codecs = new List<string>();
            if (h265.IsChecked == true) codecs.Add("h265");
            if (h264.IsChecked == true) codecs.Add("h264");
            if (codecs.Count == 0)
            {
                // At least one codec: undo the last uncheck.
                h265.IsChecked = true;
                return;
            }
            preset.Codecs = codecs;
            _settings.Save();
        }
        h265.IsCheckedChanged += (_, _) => SetCodecs();
        h264.IsCheckedChanged += (_, _) => SetCodecs();
        form.Row("视频编码", SettingsForm.Horizontal(h265, h264));
        form.Number("H.265 CRF", () => preset.CrfH265, v => preset.CrfH265 = v, 10, 40, 0.5, "0.0");
        form.Number("H.264 CRF", () => preset.CrfH264, v => preset.CrfH264 = v, 10, 40, 0.5, "0.0");
        form.Number("1080p 码率上限 H.265 (kbps)", () => preset.MaxKbps1080H265, v => preset.MaxKbps1080H265 = (int)v, 500, 50000, 500);
        form.Number("1080p 码率上限 H.264 (kbps)", () => preset.MaxKbps1080H264, v => preset.MaxKbps1080H264 = (int)v, 500, 50000, 500);
        form.Number("音频码率 (kbps，立体声)", () => preset.AudioKbps, v => preset.AudioKbps = (int)v, 32, 512, 16);
        form.Choice("最多声道", [2, 6, 8], () => preset.MaxAudioChannels, v => preset.MaxAudioChannels = v, 100);
        form.Toggle("包含字幕", () => preset.IncludeSubtitles, v => preset.IncludeSubtitles = v);

        var advanced = form.Advanced();
        advanced.Text("候选阶梯高度", () => string.Join(", ", preset.Heights), v =>
        {
            var heights = (v ?? "").Split([',', ' ', '，'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? h : 0)
                .Where(h => h is >= 144 and <= 4320).Distinct().OrderDescending().ToList();
            if (heights.Count > 0)
                preset.Heights = heights;
        }, "2160, 1440, 1080, 720, 480, 240");
        advanced.Tip("按源分辨率自动选取，不放大");
        advanced.Number("最多阶梯数（0 = 不限）", () => preset.MaxRungs, v => preset.MaxRungs = (int)v, 0, 10);
        advanced.Choice("编码速度", EncoderPresets, () => preset.EncoderPreset, v => preset.EncoderPreset = v);
        advanced.Number("分段时长 (秒)", () => preset.SegmentSeconds, v => preset.SegmentSeconds = (int)v, 2, 20);

        _editor.Content = form.Panel;
    }
}
