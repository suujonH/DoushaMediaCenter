using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Theming;

namespace DoushaMediaCenter;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public App()
    {
        AppSettings = new JsonSettings<AppSettings>(Settings.AppSettings.FileName);
        Database = new ResourceDatabase(Path.Combine(AppContext.BaseDirectory, ResourceDatabase.FileName));
        UiSettings = new JsonSettings<UiSettings>(Settings.UiSettings.FileName);
        Theme = new ThemeManager(UiSettings);
        Tasks = new TaskCenter();
        Files = new FileRegistry(new FileStore(Database), Tasks);
    }

    public static new App Current => (App)Application.Current!;

    public JsonSettings<AppSettings> AppSettings { get; }

    public ResourceDatabase Database { get; }

    public JsonSettings<UiSettings> UiSettings { get; }

    public ThemeManager Theme { get; }

    public TaskCenter Tasks { get; }

    public FileRegistry Files { get; }

    public override void OnFrameworkInitializationCompleted()
    {
        // Fail fast if resource.db is missing or unreadable.
        using (Database.Open())
        {
        }
        Theme.Load();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(desktop.Args?.FirstOrDefault());
        }

        base.OnFrameworkInitializationCompleted();
    }
}
