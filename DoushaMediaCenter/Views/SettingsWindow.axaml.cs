using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Views;

public partial class SettingsWindow : ChromeWindow
{
    public SettingsWindow()
    {
        InitializeComponent();

        var pages = SettingsPages.Create();
        Categories.ItemsSource = pages;
        Categories.SelectionChanged += (_, _) =>
        {
            // A grouping node without a page of its own keeps the current page.
            if (Categories.SelectedItem is SettingsPage { Content: { } content })
                PageHost.Content = content;
        };
        Categories.SelectedItem = pages.FirstOrDefault();
    }

    /// <summary>Plays the green tick in the middle of the page.</summary>
    public void ShowSuccess() => Success.Play();

    public void SelectPage(string title)
    {
        if (Categories.ItemsSource?.OfType<SettingsPage>().FirstOrDefault(p => p.Title == title) is { } page)
            Categories.SelectedItem = page;
    }
}
