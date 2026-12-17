using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DoushaMedia.Shared;
using DoushaMediaCenter.Catalog;
using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Dispatch;
using DoushaMediaCenter.Edit;
using DoushaMediaCenter.Library;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Mcp;
using DoushaMediaCenter.MediaLibrary;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Sync;
using DoushaMediaCenter.Tasks;
using DoushaMediaCenter.Theming;
using DoushaMediaCenter.Transcode;
using DoushaMediaCenter.Transcode.Adopt;

namespace DoushaMediaCenter;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Dragging a tab shows a small tab-sized preview (not the whole panel), like VS Code.
        Dock.Settings.DockSettings.ShowDockablePreviewOnDrag = false;
    }

    public App()
    {
        Log.CaptureTrace();
        // Shared code (mpv player, edit engine) logs through SharedLog.
        SharedLog.Sink = (level, source, message) => Log.Write(level switch
        {
            SharedLogLevel.Debug => LogLevel.Debug,
            SharedLogLevel.Info => LogLevel.Info,
            SharedLogLevel.Warning => LogLevel.Warning,
            _ => LogLevel.Error,
        }, source, message);
        AppDatabase = AppDatabase.Prepare(AppContext.BaseDirectory);
        Database = ResourceDatabase.Prepare(AppContext.BaseDirectory);
        LegacyMigration.Run(AppDatabase, Database);
        Log.AttachDatabase(AppDatabase);
        AppSettings = new JsonSettings<AppSettings>(AppDatabase, "app", Settings.AppSettings.FileName);
        UiSettings = new JsonSettings<UiSettings>(Settings.UiSettings.FileName);
        Theme = new ThemeManager(UiSettings);
        Layout = new JsonSettings<LayoutSettings>(LayoutSettings.FileName);
        Tasks = new TaskCenter();
        Files = new FileRegistry(Database, Tasks);
        Pipeline = new JsonSettings<PipelineSettings>(AppDatabase, "pipeline", PipelineSettings.FileName);
        StorageClients.Cloudflare = () => Pipeline.Value.Cloudflare;
        Workers = new WorkerStore(AppDatabase);
        if (Pipeline.Value.Normalize())
            Pipeline.Save();
        Storages = new StorageStore(AppDatabase);
        LegacyMigration.MigrateStorages(Storages, Database, Pipeline);
        LegacyMigration.MigrateLibraryStreaming(Storages, Database);
        Storages.EnsureImageStorage();
        Storages.Defaults = () => Pipeline.Value.Storage.DefaultLocations;
        FillDefaultLocations();
        Storages.Changed += FillDefaultLocations;
        Transcode = new TranscodeService(Database, Pipeline, Tasks, Files, Storages);
        Files.ArchivedAs = Transcode.Archives.ShaOf;
        Transcode.GpuOnly = () => Pipeline.Value.GpuOnly;
        Purge = new PurgeStore(Database);
        PurgeService = new PurgeService(Purge, Storages, r => Transcode.StorageFactory(r));
        Organizer = new ArchiveOrganizer(Database, Storages, r => Transcode.StorageFactory(r), Tasks);
        // Libraries must exist before DispatchService: the dispatch storage reads library data.
        MetaTube = new Scraping.MetaTubeServer(Path.Combine(AppContext.BaseDirectory, Scraping.MetaTubeServer.FileName),
            Path.Combine(AppContext.BaseDirectory, "cache", "metatube"));
        Libraries = new LibraryService(Database, Pipeline, metaTube: MetaTube);
        Libraries.Store.Changed += Organizer.RequestAll;
        Adoptions = new AdoptionService(Database, Transcode, Libraries.Store, Storages, Purge, Tasks);
        Transcode.FileRekeyed += Adoptions.OnFileReplaced;
        Transcode.CompletedLocally += OnStreamUploaded;
        Transcode.AddedToUnsorted += sha => _ = Task.Run(() => Libraries.AddUnsortedImagesAsync(sha));
        Transcode.ArchiveCompleted += _ => Organizer.RequestAll();
        Transcode.ArchiveCompleted += Transcode.DeleteLocalSource;
        DispatchService = new DispatchService(Transcode.Store, Workers, () => Pipeline.Value.Dispatch,
            new StorageDispatchStorage(Storages, Transcode, Libraries.Store), purge: Purge,
            reportUrl: () => Pipeline.Value.Publish is { Mode: PublishMode.Sync, BackendUrl: { Length: > 0 } url } ? url.Trim().TrimEnd('/') : null);
        DispatchService.Completed += OnStreamUploaded;
        Dispatch = new DispatchServer(DispatchService, () => Pipeline.Value.Dispatch, SetDispatchStatus);
        PipelineSettingsChanged += () => _ = Dispatch.ApplyAsync();
        PipelineSettingsChanged += () => _ = Task.Run(Transcode.StartPendingWork);
        Libraries.LocateLocal = sha => Transcode.LocateSource(sha);
        Publisher = new CatalogPublisher(Database, Pipeline);
        Sync = new SyncService(Database, Pipeline);
        var cfHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
        Cloudflare = new CloudflareClient(cfHttp, () => Pipeline.Value.Cloudflare.ApiToken);
        CloudflareUsage = new CloudflareUsageService(Cloudflare, () => Pipeline.Value.Cloudflare,
            new JsonSettings<CloudflareUsageData>(AppDatabase, "cloudflare-usage"));
        WorkerBundle = new WorkerBundle(new HttpClient { Timeout = TimeSpan.FromMinutes(10) }, () => Pipeline.Value.Cloudflare,
            Path.Combine(AppContext.BaseDirectory, "cache", "worker"));
        Deployer = new WorkerDeployer(Cloudflare, WorkerBundle, Pipeline, Storages, StorageClients.Effective, cfHttp);
        Sync.ConfigSource = () => SyncConfigBuilder.Build(Storages.List(), Workers.ListTokenHashes());
        Sync.Images = new ImagePublisher(Database, Storages, r => Transcode.StorageFactory(r), new MediaLibrary.ImageImporter(Database, new HttpClient()).Read);
        Sync.JobReports = DispatchService.ApplyReports;
        Sync.RemoteApplied = () =>
        {
            Libraries.Store.NotifyExternalChange(); // library panel refresh + archive organizer
            Transcode.Store.NotifyExternalChange();
        };
        Storages.Changed += Deployer.RequestSecretSync;
        Storages.Changed += Sync.Kick;
        Workers.Changed += Sync.Kick;
        PipelineSettingsChanged += Deployer.RequestSecretSync;
        PipelineSettingsChanged += Sync.Kick;
        Publishing = new PublishScheduler(Publisher, Sync, Pipeline);
        // Not Changed: progress reports would keep restarting the debounce while any job runs.
        Transcode.Store.ContentChanged += Publishing.Kick;
        Libraries.Store.Changed += Publishing.Kick;
        Mcp = new McpHost(this);
    }

    private void FillDefaultLocations()
    {
        if (StreamingTarget.FillDefaults(Storages, Pipeline.Value.Storage))
            Pipeline.Save();
    }

    /// <summary>The poster is taken from the source file, which may go afterwards.</summary>
    private void OnStreamUploaded(string sha256) => _ = Task.Run(async () =>
    {
        try
        {
            await Libraries.AddUnsortedImagesAsync(sha256);
        }
        finally
        {
            Transcode.DeleteLocalSource(sha256);
        }
    });

    public static new App Current => (App)Application.Current!;

    private System.Threading.Timer? _adoptionTimer;

    public JsonSettings<AppSettings> AppSettings { get; }

    public AppDatabase AppDatabase { get; }

    public ResourceDatabase Database { get; }

    public WorkerStore Workers { get; }

    public JsonSettings<UiSettings> UiSettings { get; }

    public ThemeManager Theme { get; }

    public JsonSettings<LayoutSettings> Layout { get; }

    public TaskCenter Tasks { get; }

    public FileRegistry Files { get; }

    public JsonSettings<PipelineSettings> Pipeline { get; }

    public StorageStore Storages { get; }

    /// <summary>The app's own MetaTube server, used when none is set.</summary>
    public Scraping.MetaTubeServer MetaTube { get; }

    public TranscodeService Transcode { get; }

    public DispatchService DispatchService { get; }

    public DispatchServer Dispatch { get; }

    public LibraryService Libraries { get; }

    public PurgeStore Purge { get; }

    public AdoptionService Adoptions { get; }

    public PurgeService PurgeService { get; }

    public ArchiveOrganizer Organizer { get; }

    public CatalogPublisher Publisher { get; }

    public SyncService Sync { get; }

    public CloudflareClient Cloudflare { get; }

    public CloudflareUsageService CloudflareUsage { get; }

    public WorkerBundle WorkerBundle { get; }

    public WorkerDeployer Deployer { get; }

    public PublishScheduler Publishing { get; }

    public McpHost Mcp { get; }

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
        // Fail fast if app.db or resource.db is missing or unreadable.
        using (AppDatabase.Open())
        {
        }
        using (Database.Open())
        {
        }
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { Args: var args } headless && McpHost.IsStdioMode(args))
        {
            // Agent-spawned: serve MCP over stdin/stdout with no window (and no servers), exit when the client leaves.
            Log.Info("App", $"MCP stdio mode, database {Database.FilePath}");
            headless.Exit += (_, _) => MetaTube.Dispose();
            headless.Exit += (_, _) => Log.Flush();
            _ = Mcp.RunStdioAsync().ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => headless.Shutdown()), TaskScheduler.Default);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        Theme.Load();
        _ = Dispatch.ApplyAsync();
        _ = Mcp.Server.ApplyAsync();
        // Unfinished jobs pick up archiving / uploading again (stages a previous session left Running).
        _ = Task.Run(Transcode.StartPendingWork);
        // Only the GUI process confirms and uploads adopted encodes (a stdio MCP process would race it).
        Libraries.Store.Changed += Adoptions.RequestCheck;
        Adoptions.Checking += Transcode.StartFiled;
        Transcode.Confirmed += Adoptions.RequestCheck;
        Storages.Changed += Adoptions.RequestCheck;
        PipelineSettingsChanged += Adoptions.RequestCheck;
        Adoptions.BeingTried = Views.ImportWindow.Lists;
        Adoptions.Start();
        _ = Task.Run(() => QualityStore.Default.Pending.Resume(Tasks, Adoptions, Library.LocalPaths.Find));
        // Placements made by another process (stdio MCP, sync) raise no event here: look again every minute.
        _adoptionTimer = new System.Threading.Timer(_ => Adoptions.RequestCheck(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        PurgeService.Start();
        Organizer.RequestAll();
        Sync.Start();
        CloudflareUsage.Start();
        Log.Info("App", $"Started, database {Database.FilePath}");

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(desktop.Args?.FirstOrDefault());
            // Let workers see a clean stop rather than a dropped connection.
            desktop.Exit += (_, _) => Dispatch.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            desktop.Exit += (_, _) => Mcp.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            desktop.Exit += (_, _) => PurgeService.Dispose();
            desktop.Exit += (_, _) => _adoptionTimer?.Dispose();
            desktop.Exit += (_, _) => Publishing.Dispose();
            desktop.Exit += (_, _) => Sync.Dispose();
            desktop.Exit += (_, _) => CloudflareUsage.Dispose();
            desktop.Exit += (_, _) => MetaTube.Dispose();
            // Registered last so the shutdown messages above are persisted too.
            desktop.Exit += (_, _) => Log.Flush();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
