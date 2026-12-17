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
    private LayoutSwitcher _layouts = null!;
    private PlayerPanel _playerPanel = null!;
    private MetadataPanel _metadataPanel = null!;
    private TranscodePanel _transcodePanel = null!;
    private BitrateView _bitrateView = null!;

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
        var transcodePanel = _transcodePanel = new TranscodePanel(App.Current.Transcode);
        var metadataPanel = _metadataPanel = new MetadataPanel(_player);
        var libraryPanel = new LibraryPanel(App.Current.Libraries);
        var bitrateView = _bitrateView = new BitrateView();
        // Choosing in 媒体库 limits the transcode list to the files under that choice.
        libraryPanel.ScopeChanged += transcodePanel.ShowOnly;
        // And a file picked in the list is selected in 媒体库, while the list stays as it is.
        transcodePanel.JobSelected += job =>
        {
            if (job != null)
                libraryPanel.Reveal(job.Sha256);
        };
        transcodePanel.ShowAllRequested += libraryPanel.ClearSelection;
        libraryPanel.BitrateWanted += transcodePanel.SetBitrate;
        var panels = new[]
        {
            playerDockable,
            MainDockLayout.CreatePanel(MainDockLayout.MetadataId, "元数据", metadataPanel),
            MainDockLayout.CreatePanel(MainDockLayout.TasksId, "任务中心", new TasksPanel(App.Current.Tasks)),
            MainDockLayout.CreatePanel(MainDockLayout.LogId, "日志", new LogPanel()),
            MainDockLayout.CreatePanel(MainDockLayout.TranscodeId, "转码", transcodePanel),
            MainDockLayout.CreatePanel(MainDockLayout.WorkersId, "转码节点", new WorkersPanel(App.Current.Transcode)),
            MainDockLayout.CreatePanel(MainDockLayout.LibraryId, "媒体库", libraryPanel),
            MainDockLayout.CreatePanel(MainDockLayout.BitrateId, "码率图", bitrateView),
        }.ToDictionary(d => d.Id);

        var saved = App.Current.Layout.Value;
        _layouts = new LayoutSwitcher(factory, saved, panels, LayoutKind.Unsorted);
        factory.InitLayout(_layouts.Root);
        Dock.Factory = factory;
        Dock.Layout = _layouts.Root;
        _layouts.Attach(this);
        RestoreWindowSize(saved);

        var layoutController = new LayoutController(factory, _layouts.Root);
        layoutController.Register(playerDockable, "媒体", "播放器");
        layoutController.Register(panels[MainDockLayout.MetadataId], "媒体", "元数据");
        layoutController.Register(panels[MainDockLayout.BitrateId], "媒体", "码率图");
        layoutController.Register(panels[MainDockLayout.TasksId], "工具", "任务中心");
        layoutController.Register(panels[MainDockLayout.LogId], "工具", "日志");
        layoutController.Register(panels[MainDockLayout.TranscodeId], "转码", "转码列表");
        layoutController.Register(panels[MainDockLayout.WorkersId], "转码", "转码节点");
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
        transcodePanel.JobSelected += job =>
        {
            if (job == null)
            {
                // Deselecting keeps the video shown; removing it from the list clears the player and metadata.
                if (_shownJob != null && transcodePanel.AllJobs.All(j => j.Id != _shownJob.Id))
                {
                    _shownJob = null;
                    _playerPanel.Clear();
                    ShowNothing();
                }
                return;
            }
            _layouts.Request(LayoutKind.Video);
            if (job.Id == _shownJob?.Id && job.Sha256 == _shownJob.Sha256 && !_playerPanel.Blank)
                return;
            ShowJob(job);
        };
        // A library, 媒体, 分组 or 未分类 is no video, and a video without a job has nothing to show.
        libraryPanel.Chosen += (kind, file) =>
        {
            _layouts.Request(kind);
            if (kind == LayoutKind.Video && file != null && file == _shownJob?.Sha256)
                return;
            transcodePanel.ClearSelection();
            ShowNothing();
        };
        ShowNothing();
        libraryPanel.SelectUnsorted();
        OpenMenuItem.Click += async (_, _) => await OpenForPlaybackAsync();

        SettingsMenuItem.Click += (_, _) => ShowSettings();
        AboutMenuItem.Click += (_, _) => new AboutWindow().ShowDialog(this);

        if (initialPath != null)
        {
            _metadataPanel.ShowRecorded(null);
            _playerPanel.Blank = false;
            _player.Open(initialPath);
        }
    }

    /// <summary>Blanks the panels about a single video.</summary>
    private void ShowNothing()
    {
        _playerPanel.Blank = true;
        _metadataPanel.ShowRecorded(() => []);
        _bitrateView.Show(null, null);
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
            _transcodePanel.ClearSelection();
            _shownJob = null;
            _bitrateView.Show(null, null);
            _metadataPanel.ShowRecorded(null);
            _playerPanel.OpenDirect(path);
        }
    }

    /// <param name="page">Title of the settings page to show, e.g. "转码节点".</param>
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

    /// <summary>Selecting reads only the database; the file (local, else the NAS copy) is opened on play.</summary>
    private void ShowJob(TranscodeJobRecord job)
    {
        _shownJob = job;
        _bitrateView.Show(job.Sha256, job.FileName);
        // View only; output settings are edited in 转码设置 (list menu).
        _metadataPanel.ShowFile(job.Sha256, () => App.Current.Transcode.DescribeFile(job.Sha256, job.FileName, job.SourcePath), () => DeleteTagsAsync(job),
            _playerPanel.ShowAt, _player.SelectTracks);
        // The files next to it in the list are prepared in the background (nearest first, the one below before the
        // one above), so selecting one of them is instant.
        var jobs = _transcodePanel.AllJobs.ToList();
        var at = jobs.FindIndex(j => j.Id == job.Id);
        _metadataPanel.Prepare(jobs.Select((j, i) => (Job: j, Distance: i > at ? 2 * (i - at) - 1 : 2 * (at - i)))
            .OrderBy(x => x.Distance).Select(x => x.Job)
            .Where(j => j.Sha256 != job.Sha256).DistinctBy(j => j.Sha256)
            .Select(j => (j.Sha256, (Func<IReadOnlyList<Playback.MetadataEntry>>)(() => App.Current.Transcode.DescribeFile(j.Sha256, j.FileName, j.SourcePath)),
                (Func<Task>)(() => DeleteTagsAsync(j)))));
        _playerPanel.CueVideo(job.Sha256, job.FileName, () => App.Current.Transcode.LocateSource(job),
            App.Current.Transcode.PreviewFrameAsync(job), App.Current.Transcode.RecordedDuration(job.Sha256));
    }

    /// <summary>删除属性和个人信息: shows what goes, then rewrites the file (archive and local copy) with a progress bar.</summary>
    private async Task DeleteTagsAsync(TranscodeJobRecord job)
    {
        var tags = App.Current.Transcode.FileTagsToDelete(job.Sha256);
        if (tags.Count == 0)
            return;
        var done = await DeleteTagsDialog.ShowAsync(this, job.FileName, tags.Select(t => (t.Name, t.Value)).ToList(), async progress =>
        {
            try
            {
                await Task.Run(() => App.Current.Transcode.DeleteFileTagsAsync(job.Sha256, progress));
            }
            catch (Exception ex)
            {
                Log.Error("Metadata", $"删除 {job.FileName} 的属性失败：{ex.Message}");
                throw;
            }
        });
        // The file was rewritten under a new hash (and maybe a new name); show it again from the job.
        if (done && _shownJob?.Id == job.Id && App.Current.Transcode.Store.Get(job.Id) is { } updated)
            ShowJob(updated);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
            return;
        var settings = App.Current.Layout;
        _layouts.Store();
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
