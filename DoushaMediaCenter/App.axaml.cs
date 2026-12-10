using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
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
        Log.CaptureTrace();
        AppSettings = new JsonSettings<AppSettings>(Settings.AppSettings.FileName);
        Log.MinimumLevel = AppSettings.Value.LogLevel;
        Log.MaxEntries = AppSettings.Value.MaxLogLines;
        Database = new ResourceDatabase(Path.Combine(AppContext.BaseDirectory, ResourceDatabase.FileName));
        UiSettings = new JsonSettings<UiSettings>(Settings.UiSettings.FileName);
        Theme = new ThemeManager(UiSettings);
        Layout = new JsonSettings<LayoutSettings>(LayoutSettings.FileName);
        Tasks = new TaskCenter();
        Tasks.Scheduler.SetCapacity(ResourcePools.Transfer, AppSettings.Value.MaxTransfers);
        Files = new FileRegistry(Database, Tasks);
    }

    public static new App Current => (App)Application.Current!;

    public JsonSettings<AppSettings> AppSettings { get; }

    public ResourceDatabase Database { get; }

    public JsonSettings<UiSettings> UiSettings { get; }

    public ThemeManager Theme { get; }

    public JsonSettings<LayoutSettings> Layout { get; }

    public TaskCenter Tasks { get; }

    public FileRegistry Files { get; }

    public override void OnFrameworkInitializationCompleted()
    {
        // Fail fast if resource.db is missing or unreadable.
        using (Database.Open())
        {
        }
        Theme.Load();
        Log.Info("App", $"Started, database {Database.FilePath}");

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(desktop.Args?.FirstOrDefault());
        }

        base.OnFrameworkInitializationCompleted();
    }
}
