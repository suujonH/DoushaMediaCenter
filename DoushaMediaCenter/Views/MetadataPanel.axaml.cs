using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DoushaMediaCenter.Playback;

namespace DoushaMediaCenter.Views;

/// <summary>
/// The selected video's recorded media info, or the player's tags when a file was opened just for playback.
/// Editable fields are changed in place: text on Enter or when focus leaves, check boxes at once.
/// </summary>
public partial class MetadataPanel : UserControl
{
    private Func<IReadOnlyList<MetadataEntry>>? _load;
    private Action<string, string?>? _save;
    private bool _recorded;

    public MetadataPanel() : this(null)
    {
    }

    public MetadataPanel(IMediaPlayer? player)
    {
        InitializeComponent();
        Entries.AddHandler(KeyDownEvent, OnEditKeyDown, RoutingStrategies.Tunnel);
        Entries.AddHandler(LostFocusEvent, (_, e) =>
        {
            if (e.Source is TextBox box)
                Commit(box);
        });
        Entries.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, e) =>
        {
            if (e.Source is CheckBox { DataContext: MetadataEntry { IsFlagEdit: true } entry } box && box.IsChecked != entry.IsChecked)
                CommitFlag(entry, box.IsChecked == true);
        });
        if (player == null)
            return;
        Show(player.State);
        player.StateChanged += state => Dispatcher.UIThread.Post(() => Show(state));
    }

    /// <summary>
    /// Shows recorded info for the selected video. <paramref name="save"/> stores an edit (key, value; null = back to
    /// the probed value), after which the rows are loaded again. Null for both goes back to following the player.
    /// </summary>
    public void ShowRecorded(Func<IReadOnlyList<MetadataEntry>>? load, Action<string, string?>? save = null)
    {
        _load = load;
        _save = save;
        _recorded = load != null;
        Entries.ItemsSource = load?.Invoke() ?? [];
    }

    private void Show(PlaybackState state)
    {
        if (_recorded)
            return;
        var entries = state.IsLoaded ? state.Metadata : [];
        if (!ReferenceEquals(Entries.ItemsSource, entries))
            Entries.ItemsSource = entries;
    }

    private void OnEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not TextBox { DataContext: MetadataEntry entry } box)
            return;
        if (entry.IsAddRow)
        {
            if (e.Key == Key.Enter)
            {
                AddField(box);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Enter)
        {
            Commit(box);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            box.Text = entry.Value;
            e.Handled = true;
        }
    }

    private void Commit(TextBox box)
    {
        if (box.DataContext is not MetadataEntry { IsTextEdit: true } entry || _save == null)
            return;
        var text = (box.Text ?? "").Trim();
        if (text == entry.Value)
            return;
        var probed = entry.Original ?? entry.Value;
        _save(entry.EditKey!, text == probed ? null : text);
        Reload();
    }

    /// <summary>Adds the field typed in the add row (both boxes filled) as a file tag.</summary>
    private void AddField(TextBox box)
    {
        if (Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Grid>(box) is not { } row || _save == null)
            return;
        var key = row.Children.OfType<TextBox>().First(t => t.Name == "AddKey");
        var value = row.Children.OfType<TextBox>().First(t => t.Name == "AddValue");
        var name = (key.Text ?? "").Trim();
        var text = (value.Text ?? "").Trim();
        if (name.Length == 0)
        {
            key.Focus();
            return;
        }
        if (text.Length == 0)
        {
            value.Focus();
            return;
        }
        _save($"file:0:{Data.MediaInfoStore.TagKey(name)}", text);
        Reload();
    }

    private void CommitFlag(MetadataEntry entry, bool on)
    {
        if (_save == null)
            return;
        Set(entry, on);
        // One default per kind: turning one on turns the others of the same kind off.
        var kind = entry.EditKey!.Split(':')[0];
        if (on)
        {
            foreach (var other in Entries.ItemsSource!.OfType<MetadataEntry>()
                         .Where(o => o.IsFlagEdit && o != entry && o.EditKey!.StartsWith(kind + ":") && o.IsChecked))
                Set(other, false);
        }
        Reload();
    }

    private void Set(MetadataEntry entry, bool on)
    {
        var probed = (entry.Original ?? entry.Value) == "是";
        _save!(entry.EditKey!, on == probed ? null : on ? "1" : "0");
    }

    private void Reload()
    {
        if (_load != null)
            Dispatcher.UIThread.Post(() => Entries.ItemsSource = _load());
    }
}
