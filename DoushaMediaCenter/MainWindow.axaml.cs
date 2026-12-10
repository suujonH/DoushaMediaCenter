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

        var playerDockable = factory.FindDockable(layout, d => d.Id == MainDockLayout.PlayerId);
        playerPanel.TitleChanged += name =>
        {
            Title = name ?? AppTitle;
            if (playerDockable != null)
                playerDockable.Title = name ?? "播放器";
        };

        if (initialPath != null)
            _player.Open(initialPath);

    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _player.Dispose();
    }
}
