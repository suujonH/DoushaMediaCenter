using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views;

public partial class SettingsWindow : ChromeWindow
{
    public SettingsWindow()
    {
        InitializeComponent();

        var pages = SettingsPages.Create();
        CategoryPicker.ItemsSource = pages;
        CategoryPicker.PropertyChanged += (_, e) =>
        {
            if (e.Property == TreeComboBox.SelectedItemProperty)
                PageHost.Content = (CategoryPicker.SelectedItem as SettingsPage)?.Content;
        };
        CategoryPicker.SelectedItem = pages.FirstOrDefault();
    }
}
