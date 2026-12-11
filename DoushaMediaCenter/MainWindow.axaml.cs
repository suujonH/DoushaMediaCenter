using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Dock.Avalonia.Controls;
using Dock.Model.Avalonia;
using Dock.Model.Controls;
using Dock.Model.Core;
using DoushaMediaCenter.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Docking;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Playback.Mpv;
using DoushaMediaCenter.Views;

namespace DoushaMediaCenter;

public partial class MainWindow : ChromeWindow
{
    private const string AppTitle = "DoushaMediaCenter";

    private readonly MpvPlayer _player = new();
    private SettingsWindow? _settingsWindow;
    private IRootDock? _layout;
    private PlayerPanel _playerPanel = null!;
    private MetadataPanel _metadataPanel = null!;

    public MainWindow() : this(null)
    {
    }

    public MainWindow(string? initialPath)
    {
        InitializeComponent();

        var playerPanel = _playerPanel = new PlayerPanel(_player);
        var factory = new Factory
        {
            // Lets panels be dragged out into their own windows.
            DefaultHostWindowLocator = () => new ChromeHostWindow(),
        };
        var playerDockable = MainDockLayout.CreatePanel(MainDockLayout.PlayerId, "播放器", playerPanel);
        var transcodePanel = new TranscodePanel(App.Current.Transcode);
        var metadataPanel = _metadataPanel = new MetadataPanel(_player);
        var panels = new[]
        {
            playerDockable,
            MainDockLayout.CreatePanel(MainDockLayout.MetadataId, "元数据", metadataPanel),
            MainDockLayout.CreatePanel(MainDockLayout.TasksId, "任务中心", new TasksPanel(App.Current.Tasks)),
            MainDockLayout.CreatePanel(MainDockLayout.LogId, "日志", new LogPanel()),
            MainDockLayout.CreatePanel(MainDockLayout.TranscodeId, "转码", transcodePanel),
            MainDockLayout.CreatePanel(MainDockLayout.WorkersId, "Worker", new WorkersPanel(App.Current.Transcode)),
            MainDockLayout.CreatePanel(MainDockLayout.LibraryId, "媒体库", new LibraryPanel(App.Current.Libraries)),
        }.ToDictionary(d => d.Id);

        var saved = App.Current.Layout.Value;
        var layout = MainDockLayout.Restore(factory, saved, panels) ?? MainDockLayout.CreateDefault(factory, playerDockable);
        factory.InitLayout(layout);
        Dock.Factory = factory;
        Dock.Layout = layout;
        _layout = layout;
        RestoreWindowSize(saved);

        var layoutController = new LayoutController(factory, layout);
        layoutController.Register(playerDockable, "媒体", "播放器");
        layoutController.Register(panels[MainDockLayout.MetadataId], "媒体", "元数据");
        layoutController.Register(panels[MainDockLayout.TasksId], "工具", "任务中心");
        layoutController.Register(panels[MainDockLayout.LogId], "工具", "日志");
        layoutController.Register(panels[MainDockLayout.TranscodeId], "转码", "转码列表");
        layoutController.Register(panels[MainDockLayout.WorkersId], "转码", "Worker");
        layoutController.Register(panels[MainDockLayout.LibraryId], "媒体库", "媒体库");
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

        // Dropping a video means adding it to the transcode list; the player shows the selected job.
        playerPanel.FilesDropped += paths => _ = transcodePanel.AddDroppedAsync(paths);
        var metadataDockable = panels[MainDockLayout.MetadataId];
        metadataPanel.DirtyChanged += () => metadataDockable.IsModified = metadataPanel.IsDirty;
        transcodePanel.JobSelected += async job =>
        {
            if (job == null || job.Id == _shownJob?.Id && job.Sha256 == _shownJob.Sha256)
                return;
            // Unsaved metadata edits belong to the video shown before; settle them first.
            if (!await ConfirmMetadataAsync())
                return;
            ShowJob(job);
        };
        factory.DockableClosing += (_, e) =>
        {
            if (e.Dockable != metadataDockable || !metadataPanel.IsDirty)
                return;
            e.Cancel = true;
            Dispatcher.UIThread.Post(async () =>
            {
                if (await ConfirmMetadataAsync())
                    factory.CloseDockable(metadataDockable);
            });
        };
        // Ctrl+S saves the metadata edits from any window, floating panels included.
        InputElement.KeyDownEvent.AddClassHandler<TopLevel>((top, e) =>
        {
            if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control && metadataPanel.IsDirty)
            {
                e.Handled = true;
                _ = metadataPanel.SaveAsync();
            }
        }, RoutingStrategies.Tunnel);
        OpenMenuItem.Click += async (_, _) => await OpenForPlaybackAsync();

        SettingsMenuItem.Click += (_, _) => ShowSettings();
        AboutMenuItem.Click += (_, _) => new AboutWindow().ShowDialog(this);

        if (initialPath != null)
            _player.Open(initialPath);

    }

    /// <summary>Plays a file without adding it to the transcode list.</summary>
    private async Task OpenForPlaybackAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "打开视频（仅播放，不加入转码列表）",
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
        {
            _metadataPanel.ShowRecorded(null);
            _playerPanel.OpenDirect(path);
        }
    }

    /// <param name="page">Title of the settings page to show, e.g. "分发 Worker".</param>
    public void ShowSettings(string? page = null)
    {
        if (_settingsWindow != null)
        {
            if (page != null)
                _settingsWindow.SelectPage(page);
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow();
        if (page != null)
            _settingsWindow.SelectPage(page);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show(this);
    }

    // Placement in the normal state, kept up to date while the window is neither maximized nor minimized.
    private PixelPoint? _normalPosition;
    private double _normalWidth, _normalHeight;
    private bool _maximized;

    private void RestoreWindowSize(LayoutSettings saved)
    {
        if (saved.WindowWidth is > 0 and var width && saved.WindowHeight is > 0 and var height)
        {
            Width = Math.Max(width, MinWidth);
            Height = Math.Max(height, MinHeight);
        }
        if (saved.WindowX is { } x && saved.WindowY is { } y)
        {
            var position = new PixelPoint(x, y);
            // Same screen as last time, wherever it now sits among the others.
            if (saved.ScreenX is { } sx && saved.ScreenY is { } sy &&
                Screens.All.FirstOrDefault(s => s.DisplayName == saved.Screen) is { } screen)
                position = screen.Bounds.Position + (position - new PixelPoint(sx, sy));
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = position;
            _normalPosition = position;
        }
        _normalWidth = Width;
        _normalHeight = Height;
        // Maximizing after placing the window maximizes it on that screen.
        if (saved.Maximized)
            WindowState = WindowState.Maximized;
        _maximized = saved.Maximized;

        PositionChanged += (_, e) =>
        {
            if (WindowState == WindowState.Normal)
                _normalPosition = e.Point;
        };
        SizeChanged += (_, _) =>
        {
            if (WindowState != WindowState.Normal)
                return;
            _normalWidth = Width;
            _normalHeight = Height;
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized)
                _maximized = WindowState is WindowState.Maximized or WindowState.FullScreen;
        };
    }

    private TranscodeJobRecord? _shownJob;
    private bool _closeConfirmed;

    /// <summary>Selecting reads only the database; the file (local, else the NAS copy) is opened on play.</summary>
    private void ShowJob(TranscodeJobRecord job)
    {
        _shownJob = job;
        // Fields that need no re-encoding are edited here and written into the file on save (Ctrl+S);
        // output settings are edited in 转码设置 (list menu).
        _metadataPanel.ShowMetadata(
            pending => App.Current.Transcode.Describe(job.Sha256, job.FileName, DescribeMode.Metadata, pending),
            pending => SaveMetadataAsync(job, pending));
        _playerPanel.CueVideo(job.Sha256, job.FileName, () => App.Current.Transcode.LocateSource(job),
            App.Current.Transcode.PreviewFrameAsync(job));
    }

    private async Task<bool> SaveMetadataAsync(TranscodeJobRecord job, IReadOnlyDictionary<string, string?> pending)
    {
        try
        {
            await Task.Run(() => App.Current.Transcode.SaveMetadataAsync(job.Sha256, pending));
        }
        catch (Exception ex)
        {
            Log.Error("Metadata", $"保存 {job.FileName} 的元数据失败：{ex.Message}");
            return false;
        }
        // The file was rewritten under a new hash (and maybe a new name); show it again from the job.
        Dispatcher.UIThread.Post(() =>
        {
            if (_shownJob?.Id == job.Id && App.Current.Transcode.Store.Get(job.Id) is { } updated)
                ShowJob(updated);
        });
        return true;
    }

    /// <summary>Asks to save unsaved metadata edits. False when the user cancels (or saving fails).</summary>
    private async Task<bool> ConfirmMetadataAsync()
    {
        if (!_metadataPanel.IsDirty)
            return true;
        switch (await SaveChangesDialog.AskAsync(this, _shownJob?.FileName ?? "元数据"))
        {
            case SaveChoice.Save:
                return await _metadataPanel.SaveAsync();
            case SaveChoice.Discard:
                _metadataPanel.DiscardChanges();
                return true;
            default:
                return false;
        }
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closeConfirmed && _metadataPanel.IsDirty)
        {
            e.Cancel = true;
            if (await ConfirmMetadataAsync())
            {
                _closeConfirmed = true;
                Close();
            }
            return;
        }
        base.OnClosing(e);
        if (e.Cancel || _layout == null)
            return;
        var settings = App.Current.Layout;
        MainDockLayout.Capture(_layout, settings.Value);
        var placement = settings.Value;
        placement.Maximized = _maximized;
        placement.WindowWidth = _normalWidth;
        placement.WindowHeight = _normalHeight;
        if (_normalPosition is { } position)
        {
            placement.WindowX = position.X;
            placement.WindowY = position.Y;
            var screen = Screens.ScreenFromPoint(position) ?? Screens.ScreenFromWindow(this);
            placement.Screen = screen?.DisplayName;
            placement.ScreenX = screen?.Bounds.X;
            placement.ScreenY = screen?.Bounds.Y;
        }
        settings.Save();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _player.Dispose();
    }
}
