using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
    private bool _adding;
    // Tracks the user opened and group titles the user folded for the video shown now; a newly selected video starts
    // with tracks folded and titles open.
    private readonly HashSet<string> _expanded = [];
    private readonly HashSet<string> _folded = [];
    // Metadata mode: changes not saved yet (MediaField key -> value; null never stored).
    private readonly Dictionary<string, string?> _pending = [];
    private Func<IReadOnlyDictionary<string, string?>, Task<bool>>? _commit;

    /// <summary>True when metadata mode holds changes that are not saved yet.</summary>
    public bool IsDirty => _pending.Count > 0;

    public event Action? DirtyChanged;

    public MetadataPanel() : this(null)
    {
    }

    public MetadataPanel(IMediaPlayer? player)
    {
        InitializeComponent();
        Entries.AddHandler(KeyDownEvent, OnEditKeyDown, RoutingStrategies.Tunnel);
        Entries.AddHandler(LostFocusEvent, (_, e) =>
        {
            if (e.Source is TextBox { DataContext: MetadataEntry { IsAddRow: true } } added)
                Dispatcher.UIThread.Post(() => FinishAdding(added));  // after focus has moved on
            else if (e.Source is TextBox box)
                Commit(box);
        });
        // A track's triangle or name folds and unfolds it; a group title folds when clicked (except its buttons).
        Entries.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || e.Source is not Control { DataContext: MetadataEntry entry } source)
                return;
            var chain = source.GetSelfAndVisualAncestors().OfType<Control>().TakeWhile(c => c != Entries).ToList();
            if (entry is { IsGroupHead: true, Group: { } group } && chain.Any(c => c.Classes.Contains("fold")))
                ToggleGroup(group);
            else if (entry is { IsFoldHeader: true, Section: { } section } && !chain.Any(c => c is Button))
                ToggleGroup(section);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        // Right-click on any row of a track: leave it out of the output, or every other track of its kind.
        Entries.AddHandler(ContextRequestedEvent, (_, e) =>
        {
            if (_save == null || e.Source is not Control { DataContext: MetadataEntry { Group: { } group } } source
                || (Entries.ItemsSource as IEnumerable<MetadataEntry>)?.FirstOrDefault(r => r.Group == group && r.CanDrop) is not { } track)
                return;
            var disable = new MenuItem { Header = track.IsDropped ? "启用" : "禁用" };
            disable.Click += (_, _) => SetKept([(track, track.IsDropped)]);
            var others = new MenuItem { Header = "禁用其他" };
            others.Click += (_, _) => SetKept(TracksOfKind(track).Select(t => (t, t == track)));
            new ContextMenu { ItemsSource = new[] { disable, others } }.Open(source);
            e.Handled = true;
        });
        Entries.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { Name: "AddButton" })
                StartAdding();
            else if (e.Source is Button { Name: "ClearButton" })
                ClearTags();
            else if (e.Source is Button { Name: "RemoveButton", DataContext: MetadataEntry { Removable: true } entry } && _save != null)
            {
                // A field only the user added goes away; one from the source is hidden by an empty value.
                _save(entry.EditKey!, entry.Original == "" ? null : "");
                Reload();
            }
        });
        Entries.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, e) =>
        {
            if (e.Source is CheckBox { DataContext: MetadataEntry { IsFlagEdit: true } entry } box && box.IsChecked != entry.IsChecked)
                CommitFlag(entry, box.IsChecked == true);
            // Pressed (the default) keeps the track in the output; released leaves it out.
            else if (e.Source is ToggleButton { Name: "KeepButton", DataContext: MetadataEntry { CanDrop: true } track } keep
                     && keep.IsChecked != track.IsKept && _save != null)
            {
                _save(track.KeepKey!, keep.IsChecked == true ? null : "0");
                Reload();
            }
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
        _commit = null;
        ClearPending();
        _load = load;
        _save = save;
        _recorded = load != null;
        _adding = false;
        _expanded.Clear();
        _folded.Clear();
        Entries.ItemsSource = load == null ? [] : LoadEntries();
    }

    /// <summary>
    /// Metadata mode: only what needs no re-encoding is editable, and edits are held as pending changes (not stored)
    /// until <see cref="SaveAsync"/>. <paramref name="load"/> gets the pending changes to lay over the file's values.
    /// </summary>
    public void ShowMetadata(Func<IReadOnlyDictionary<string, string?>, IReadOnlyList<MetadataEntry>> load,
        Func<IReadOnlyDictionary<string, string?>, Task<bool>> commit)
    {
        ClearPending();
        _commit = commit;
        _load = () => load(_pending);
        _save = SetPending;
        _recorded = true;
        _adding = false;
        _expanded.Clear();
        _folded.Clear();
        Entries.ItemsSource = LoadEntries();
    }

    private void ClearPending()
    {
        var was = IsDirty;
        _pending.Clear();
        if (was)
            DirtyChanged?.Invoke();
    }

    private void SetPending(string key, string? value)
    {
        var was = IsDirty;
        if (value == null)
            _pending.Remove(key);
        else
            _pending[key] = value;
        if (was != IsDirty)
            DirtyChanged?.Invoke();
    }

    /// <summary>Saves the pending changes; true if there were none or they were stored (they are then cleared).</summary>
    public async Task<bool> SaveAsync()
    {
        FlushFocusedEdit();
        if (!IsDirty || _commit == null)
            return true;
        if (!await _commit(new Dictionary<string, string?>(_pending)))
            return false;
        ClearPending();
        return true;
    }

    /// <summary>Drops the pending changes and shows the file's values again.</summary>
    public void DiscardChanges()
    {
        ClearPending();
        _adding = false;
        if (_load != null)
            Entries.ItemsSource = LoadEntries();
    }

    /// <summary>Takes a text the user typed but has not confirmed yet (e.g. when Ctrl+S is pressed) into the pending changes.</summary>
    private void FlushFocusedEdit()
    {
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox { DataContext: MetadataEntry entry } box
            || !Entries.IsVisualAncestorOf(box))
            return;
        if (entry.IsAddRow)
            FinishAdding(box, force: true);
        else
            Commit(box);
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
                FinishAdding(box, force: true);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _adding = false;
                Reload();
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

    /// <summary>
    /// Empties every 额外数据 field: one only the user set goes away, one from the source is blanked (title, publisher
    /// and comment stay as empty rows, the others are hidden).
    /// </summary>
    private void ClearTags()
    {
        if (_save == null || Entries.ItemsSource is not IEnumerable<MetadataEntry> rows)
            return;
        foreach (var row in rows.Where(r => r.EditKey?.StartsWith("file:", StringComparison.Ordinal) == true && r.Value.Length > 0).ToList())
            _save(row.EditKey!, (row.Original ?? row.Value).Length > 0 ? "" : null);
        _adding = false;
        Reload();
    }

    /// <summary>The head rows of the tracks of the same kind (audio or subtitle) as <paramref name="track"/>.</summary>
    private IEnumerable<MetadataEntry> TracksOfKind(MetadataEntry track)
    {
        var kind = track.KeepKey!.Split(':')[0] + ":";
        return (Entries.ItemsSource as IEnumerable<MetadataEntry>)?.Where(r => r.CanDrop && r.KeepKey!.StartsWith(kind)) ?? [];
    }

    private void SetKept(IEnumerable<(MetadataEntry Track, bool Keep)> tracks)
    {
        foreach (var (track, keep) in tracks.ToList())
            _save!(track.KeepKey!, keep ? null : "0");
        Reload();
    }

    /// <summary>Opens or closes a group; it stays so while this video is shown.</summary>
    internal void ToggleGroup(MetadataGroup group)
    {
        group.IsExpanded = !group.IsExpanded;
        if (group.IsSection)
        {
            if (group.IsExpanded)
                _folded.Remove(group.Key);
            else
                _folded.Add(group.Key);
        }
        else if (group.IsExpanded)
            _expanded.Add(group.Key);
        else
            _expanded.Remove(group.Key);
        if (!group.IsExpanded)
            return;
        // While the rows grow (0.3 s), follow the group's last row so the scroll eases along with them;
        // nothing moves when it is already in view.
        var last = (Entries.ItemsSource as IEnumerable<MetadataEntry>)?.LastOrDefault(r => r.Group == group || r.Section == group);
        var started = DateTime.UtcNow;
        var follow = new DispatcherTimer(TimeSpan.FromMilliseconds(15), DispatcherPriority.Render, (_, _) => { });
        follow.Tick += (_, _) =>
        {
            if (group.IsExpanded && last != null && Entries.ContainerFromItem(last) is { } row)
                row.BringIntoView();
            if (!group.IsExpanded || DateTime.UtcNow - started > TimeSpan.FromMilliseconds(340))
                follow.Stop();
        };
        follow.Start();
    }

    /// <summary>Shows an empty row at the end with the cursor in its name box.</summary>
    private void StartAdding()
    {
        if (_load == null || _adding)
            return;
        _adding = true;
        _folded.Remove("section:额外数据");  // the new row must be visible
        Entries.ItemsSource = LoadEntries().Append(new MetadataEntry("", "", IsAddRow: true)).ToList();
        Dispatcher.UIThread.Post(() => Boxes(null)?.Key.Focus(), DispatcherPriority.Background);
    }

    /// <summary>The new row's name and value boxes (of the row holding <paramref name="inRow"/>, else the visible one).</summary>
    private (TextBox Key, TextBox Value)? Boxes(TextBox? inRow)
    {
        var boxes = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(Entries).OfType<TextBox>()
            .Where(t => t.DataContext is MetadataEntry { IsAddRow: true } && t.IsEffectivelyVisible).ToList();
        var key = boxes.FirstOrDefault(t => t.Name == "AddKey");
        var value = boxes.FirstOrDefault(t => t.Name == "AddValue");
        return key != null && value != null ? (key, value) : null;
    }

    /// <summary>
    /// Saves the new field once the user is done with the row: on Enter, or when focus leaves it. A row left empty is
    /// dropped; a half-filled one stays open on Enter (the cursor goes to the missing part).
    /// </summary>
    private void FinishAdding(TextBox box, bool force = false)
    {
        if (!_adding || Boxes(box) is not var (key, value) || _save == null)
            return;
        if (!force && (key.IsFocused || value.IsFocused))
            return;
        var name = (key.Text ?? "").Trim();
        var text = (value.Text ?? "").Trim();
        if (name.Length > 0 && text.Length > 0)
            _save($"file:0:{Data.MediaInfoStore.TagKey(name)}", text);
        else if (force && (name.Length > 0 || text.Length > 0))
        {
            (name.Length == 0 ? key : value).Focus();
            return;
        }
        _adding = false;
        Reload();
    }

    private void CommitFlag(MetadataEntry entry, bool on)
    {
        if (_save == null)
            return;
        Set(entry, on);
        // One default per kind: turning one on turns the others of the same kind off. Forced is free.
        var kind = entry.EditKey!.Split(':')[0];
        if (on && entry.EditKey.EndsWith(":default"))
        {
            foreach (var other in Entries.ItemsSource!.OfType<MetadataEntry>()
                         .Where(o => o.IsFlagEdit && o != entry && o.EditKey!.StartsWith(kind + ":") && o.EditKey.EndsWith(":default")
                                     && o.IsChecked))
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
            Dispatcher.UIThread.Post(() => Entries.ItemsSource = _adding
                ? LoadEntries().Append(new MetadataEntry("", "", IsAddRow: true)).ToList()
                : LoadEntries());
    }

    /// <summary>The rows, with groups the user opened still open (an edit reloads everything).</summary>
    private IReadOnlyList<MetadataEntry> LoadEntries()
    {
        var rows = _load!();
        foreach (var group in rows.SelectMany(r => new[] { r.Group, r.Section }).OfType<MetadataGroup>().Distinct())
            group.IsExpanded = group.IsSection ? !_folded.Contains(group.Key) : _expanded.Contains(group.Key);
        return rows;
    }
}
