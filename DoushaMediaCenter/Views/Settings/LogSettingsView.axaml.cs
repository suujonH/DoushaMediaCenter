using Avalonia.Controls;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Views.Settings;

public partial class LogSettingsView : UserControl
{
    public LogSettingsView()
    {
        InitializeComponent();

        var settings = App.Current.AppSettings;
        LevelPicker.ItemsSource = Enum.GetValues<LogLevel>();
        LevelPicker.SelectedItem = settings.Value.LogLevel;
        MaxLines.Value = settings.Value.MaxLogLines;

        // Changes apply immediately; there is no Save button.
        LevelPicker.SelectionChanged += (_, _) =>
        {
            if (LevelPicker.SelectedItem is not LogLevel level)
                return;
            Log.MinimumLevel = settings.Value.LogLevel = level;
            settings.Save();
        };
        MaxLines.ValueChanged += (_, e) =>
        {
            if (e.NewValue is not { } value)
                return;
            Log.MaxEntries = settings.Value.MaxLogLines = (int)value;
            settings.Save();
        };
    }
}
