using Avalonia.Controls;
using Avalonia.Threading;
using DoushaMediaCenter.Playback;

namespace DoushaMediaCenter.Views;

/// <summary>Descriptive tags of the current video as a name/value list.</summary>
public partial class MetadataPanel : UserControl
{
    public MetadataPanel() : this(null)
    {
    }

    public MetadataPanel(IMediaPlayer? player)
    {
        InitializeComponent();
        if (player == null)
            return;
        Show(player.State);
        player.StateChanged += state => Dispatcher.UIThread.Post(() => Show(state));
    }

    private void Show(PlaybackState state)
    {
        var entries = state.IsLoaded ? state.Metadata : [];
        if (!ReferenceEquals(Entries.ItemsSource, entries))
            Entries.ItemsSource = entries;
    }
}
