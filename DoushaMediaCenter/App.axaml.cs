using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Theming;
using DoushaMediaCenter.Transcode;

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
        Pipeline = new JsonSettings<PipelineSettings>(PipelineSettings.FileName);
        if (Pipeline.Value.Normalize())
            Pipeline.Save();
        Transcode = new TranscodeService(Database, Pipeline, Tasks, Files);
    }

    public static new App Current => (App)Application.Current!;

    public JsonSettings<AppSettings> AppSettings { get; }

    public ResourceDatabase Database { get; }

    public JsonSettings<UiSettings> UiSettings { get; }

    public ThemeManager Theme { get; }

    public JsonSettings<LayoutSettings> Layout { get; }

    public TaskCenter Tasks { get; }

    public FileRegistry Files { get; }

    public JsonSettings<PipelineSettings> Pipeline { get; }

    public TranscodeService Transcode { get; }

    /// <summary>Dispatch server state shown in Settings, e.g. "运行中：http://0.0.0.0:8780".</summary>
    public string DispatchStatus { get; private set; } = "未启动";

    public event Action? DispatchStatusChanged;

    /// <summary>Raised after pipeline settings that running services depend on were changed and saved.</summary>
    public event Action? PipelineSettingsChanged;

    public void SettingsChanged() => PipelineSettingsChanged?.Invoke();

    internal void SetDispatchStatus(string status)
    {
        DispatchStatus = status;
        DispatchStatusChanged?.Invoke();
    }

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
