using Avalonia.Controls;
using Dock.Avalonia.Controls;
using Dock.Model.Avalonia;
using Dock.Model.Core;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Docking;
using DoushaMediaCenter.Playback.Mpv;
using DoushaMediaCenter.Views;

namespace DoushaMediaCenter;

public partial class MainWindow : ChromeWindow
{
    private const string AppTitle = "DoushaMediaCenter";

    private readonly MpvPlayer _player = new();
    private SettingsWindow? _settingsWindow;

    public MainWindow() : this(null)
    {
    }

    public MainWindow(string? initialPath)
    {
        InitializeComponent();

        var playerPanel = new PlayerPanel(_player);
        var factory = new Factory
        {
            // Lets panels be dragged out into their own windows.
            DefaultHostWindowLocator = () => new HostWindow(),
        };
        var layout = MainDockLayout.Create(factory, playerPanel);
        factory.InitLayout(layout);
        Dock.Factory = factory;
        Dock.Layout = layout;

        var playerDockable = factory.FindDockable(layout, d => d.Id == MainDockLayout.PlayerId)!;
        var documents = (IDock)factory.FindDockable(layout, d => d.Id == MainDockLayout.DocumentsId)!;
        var layoutController = new LayoutController(factory, layout, documents);
        layoutController.Register(playerDockable, "Media", "播放器");
        layoutController.Register(MainDockLayout.CreateMetadata(new MetadataPanel(_player)), "Media", "元数据");
        layoutController.Register(MainDockLayout.CreateTasks(new TasksPanel(App.Current.Tasks)), "Tools", "任务中心");
        layoutController.Register(MainDockLayout.CreateLog(new LogPanel()), "Tools", "Log");
        layoutController.Attach();
        layoutController.Populate(LayoutMenu);
        // A hidden player should not keep playing.
        layoutController.PanelClosed += d =>
        {
            if (d == playerDockable)
                _player.Pause();
        };
        playerPanel.TitleChanged += name =>
        {
            Title = name ?? AppTitle;
            playerDockable.Title = name ?? "播放器";
        };

        playerPanel.FilesDropped += paths => _ = App.Current.Files.RegisterAllAsync(paths);

        SettingsMenuItem.Click += (_, _) => ShowSettings();
        AboutMenuItem.Click += (_, _) => new AboutWindow().ShowDialog(this);

        if (initialPath != null)
            _player.Open(initialPath);

    }

    private void ShowSettings()
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow();
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _player.Dispose();
    }
}
