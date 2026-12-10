using Avalonia.Controls;
using DoushaMediaCenter.Tasks;

namespace DoushaMediaCenter.Views.Settings;

public partial class TaskSettingsView : UserControl
{
    public TaskSettingsView()
    {
        InitializeComponent();

        var settings = App.Current.AppSettings;
        MaxTransfers.Value = settings.Value.MaxTransfers;

        // Changes apply immediately; there is no Save button.
        MaxTransfers.ValueChanged += (_, e) =>
        {
            if (e.NewValue is not { } value)
                return;
            settings.Value.MaxTransfers = (int)value;
            settings.Save();
            App.Current.Tasks.Scheduler.SetCapacity(ResourcePools.Transfer, (int)value);
        };
    }
}
