using Avalonia.Controls;
using Avalonia.Threading;
using DoushaMediaCenter.Playback;

namespace DoushaMediaCenter.Views;

/// <summary>
/// The selected video's recorded media info, or the player's tags when a file was opened just for playback.
/// </summary>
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

    private IReadOnlyList<MetadataEntry>? _recorded;

    /// <summary>Shows recorded info for the selected video; null goes back to following the player.</summary>
    public void ShowRecorded(IReadOnlyList<MetadataEntry>? entries)
    {
        _recorded = entries;
        Entries.ItemsSource = entries ?? [];
    }

    private void Show(PlaybackState state)
    {
        if (_recorded != null)
            return;
        var entries = state.IsLoaded ? state.Metadata : [];
        if (!ReferenceEquals(Entries.ItemsSource, entries))
            Entries.ItemsSource = entries;
    }
}
