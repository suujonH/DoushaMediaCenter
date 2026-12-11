using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.Views;

/// <summary>
/// One video's output settings: the metadata rows, editable (codec, tracks kept, language…). A first version, opened
/// from the transcode list's menu; the edits are what later processing follows.
/// </summary>
public sealed class TranscodeSettingsWindow : ChromeWindow
{
    public TranscodeSettingsWindow(TranscodeJobRecord job)
    {
        Title = $"转码设置 - {job.FileName}";
        Width = 560;
        Height = 760;
        MinWidth = 360;
        MinHeight = 300;
        var panel = new MetadataPanel();
        panel.ShowRecorded(() => App.Current.Transcode.Describe(job.Sha256, job.FileName),
            (key, value) => App.Current.Transcode.SetMetadata(job.Sha256, key, value));
        Content = panel;
    }
}
