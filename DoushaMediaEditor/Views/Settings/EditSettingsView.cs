using Avalonia.Controls;
using DoushaMediaCenter.Edit;
using DoushaMediaEditor;

namespace DoushaMediaCenter.Views.Settings;

/// <summary>The editor's settings: defaults for selection scanning, the working folder, engine and model paths.</summary>
public sealed class EditSettingsView : UserControl
{
    private sealed record IntervalOption(string Text, double Value)
    {
        public override string ToString() => Text;
    }

    public EditSettingsView()
    {
        var settings = App.Current.Settings;
        var edit = settings.Value.Edit;
        var form = new SettingsForm(settings.Save);

        // One option per EditSettings.Intervals entry, in the same order.
        var intervals = EditSettings.Intervals
            .Select(v => new IntervalOption(v == 0 ? "每帧" : $"{v:0.##} 秒", v)).ToList();
        form.Choice("扫描间隔", intervals, () => intervals.First(o => o.Value == edit.EffectiveInterval),
            v => edit.ScanInterval = v.Value);
        form.Tip("新选区的默认间隔，可在窗口里逐个修改");
        form.Slider("检测阈值", () => edit.Threshold, v => edit.Threshold = v, 0.05, 0.95, 0.05, "0.00");

        var advanced = form.Advanced();
        advanced.Folder("工作目录", () => settings.Value.WorkingDirectory, v => settings.Value.WorkingDirectory = v,
            EditorPaths.DefaultWorkingDirectory);
        advanced.Tip("试看文件、模型和扫描结果放在这里，窗口关闭时删除");
        advanced.Text("Python", () => edit.Python, v => edit.Python = string.IsNullOrWhiteSpace(v) ? "python" : v.Trim());
        advanced.Folder("LTX 模型目录", () => edit.LtxModel, v => edit.LtxModel = v ?? "");
        advanced.Text("基础检测模型", () => edit.BaseModel, v => edit.BaseModel = v ?? "");
        advanced.Number("训练轮数", () => edit.TrainEpochs, v => edit.TrainEpochs = (int)v, 1, 100);
        advanced.Number("遮罩扩展 (像素)", () => edit.MaskDilate, v => edit.MaskDilate = (int)v, 0, 64);
        advanced.Toggle("使用 TensorRT", () => edit.UseTensorRt, v => edit.UseTensorRt = v);
        Control? prompt = null, seed = null;
        void ShowLtx()
        {
            if (prompt != null && seed != null)
                prompt.IsVisible = seed.IsVisible = edit.Engine == "ltx";
        }
        advanced.Choice("去除引擎", new[] { "ltx", "opencv" }, () => edit.Engine, v =>
        {
            edit.Engine = v;
            ShowLtx();
        });
        // Shown only for the LTX engine; empty prompt = the built-in one.
        var promptBox = advanced.Text("LTX 提示词", () => edit.LtxPrompt, v => edit.LtxPrompt = v?.Trim() ?? "",
            "Cinematic film footage. The scene continues naturally…", width: 360);
        promptBox.AcceptsReturn = true;
        promptBox.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        prompt = promptBox.Parent as Control;
        advanced.Tip("只描述画面，写出文字或台标会让模型画出字；留空使用默认");
        seed = advanced.Number("LTX 种子", () => edit.LtxSeed, v => edit.LtxSeed = (int)v, 0, int.MaxValue).Parent as Control;
        advanced.Tip("换一个数字会得到不同的结果");
        ShowLtx();
        Content = form.Panel;
    }
}
