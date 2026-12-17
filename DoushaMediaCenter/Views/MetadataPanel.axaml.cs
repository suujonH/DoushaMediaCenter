using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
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
    // Rows per group title built in one go while a page fills in the background.
    private const int Chunk = 6;
    // Files whose pages are kept: the shown one and the ones shown (or prepared) just before.
    private const int KeptPages = 3;

    /// <summary>
    /// The rows of one file, kept with their controls while the file is in the list (switching back costs nothing),
    /// plus what the user set there: open and folded groups, the tracks chosen to play.
    /// </summary>
    private sealed class Page(string key, bool preview)
    {
        public string Key { get; } = key;
        public bool Preview { get; } = preview;
        public ScrollViewer View { get; } = new();
        public ItemsControl Items { get; } = new() { Name = "Entries", Margin = new Avalonia.Thickness(0, 0, 0, 4) };
        public ObservableCollection<MetadataEntry> Rows { get; } = [];
        // One instance per key, so unchanged rows stay equal across reloads and keep their controls.
        public Dictionary<string, MetadataGroup> Groups { get; } = [];
        public Func<IReadOnlyList<MetadataEntry>>? Load;
        // Preview: what 额外数据's "×" does instead of clearing stored edits.
        public Func<Task>? ClearFile;
        // Tracks the user opened and group titles the user folded.
        public HashSet<string> Expanded { get; } = [];
        public HashSet<string> Folded { get; } = [];
        public int? Audio, Subtitle, ForcedSubtitle;
        // Sound and (non-forced) subtitles switched on by the speaker and eye buttons.
        public bool AudioOn = true, SubtitlesOn = true;
        // Bumped whenever the rows are replaced; a background build that sees a newer one stops.
        public int Version;
        public bool Built;
        // Rows built in the background: they take no room and cannot be seen until all appear together.
        public HashSet<MetadataEntry> Hidden { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private readonly Dictionary<string, Page> _pages = [];
    // File pages by when they were last shown, latest first.
    private readonly List<string> _recent = [];
    // Files to prepare in the background once the shown one is complete.
    private List<(string Key, Func<IReadOnlyList<MetadataEntry>> Load, Func<Task> ClearFile)> _pending = [];
    private bool _preparing;
    private Page _page;
    private IReadOnlyList<MetadataEntry>? _liveRows;
    private Action<string, string?>? _save;
    private bool _recorded;
    private bool _adding;
    // Preview mode: where a chapter click goes and who hears about the tracks chosen to play.
    private Action<TimeSpan>? _seek;
    private Action<Playback.TrackChoice>? _tracksChanged;

    private ItemsControl Entries => _page.Items;

    public MetadataPanel() : this(null)
    {
    }

    public MetadataPanel(IMediaPlayer? player)
    {
        InitializeComponent();
        _page = NewPage("", preview: false);
        ShowPage(_page);
        Pages.AddHandler(KeyDownEvent, OnEditKeyDown, RoutingStrategies.Tunnel);
        Pages.AddHandler(LostFocusEvent, (_, e) =>
        {
            if (e.Source is TextBox { DataContext: MetadataEntry { IsAddRow: true } } added)
                Dispatcher.UIThread.Post(() => FinishAdding(added));  // after focus has moved on
            else if (e.Source is TextBox box)
                Commit(box);
        });
        // A track's triangle or name folds and unfolds it; a group title folds when clicked (except its buttons).
        Pages.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || e.Source is not Control { DataContext: MetadataEntry entry } source)
                return;
            var chain = source.GetSelfAndVisualAncestors().OfType<Control>().TakeWhile(c => c != Entries).ToList();
            if (entry is { SeekTo: { } at } && _seek != null && chain.Any(c => c.Classes.Contains("seek")))
                _seek(at);
            else if (entry is { IsGroupHead: true, Group: { } group } && chain.Any(c => c.Classes.Contains("fold")))
                ToggleGroup(group);
            else if (entry is { IsFoldHeader: true, Section: { } section } && !chain.Any(c => c is Button))
                ToggleGroup(section);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        // Right-click on any row of a track: leave it out of the output, or every other track of its kind.
        Pages.AddHandler(ContextRequestedEvent, (_, e) =>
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
        Pages.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { Name: "AddButton" })
                StartAdding();
            else if (e.Source is Button { Name: "KindButton", DataContext: MetadataEntry { IsTrackChoice: true } kind })
                ToggleKind(kind);
            else if (e.Source is Button { Name: "PinButton", DataContext: MetadataEntry { CanPin: true } pinned })
                TogglePin(pinned);
            else if (e.Source is Button { Name: "RevealButton", DataContext: MetadataEntry { FilePath: { } shown } })
                _ = Library.ShellOpen.RevealAsync(shown);
            else if (e.Source is Button { Name: "OpenButton", DataContext: MetadataEntry { FilePath: { } opened } })
                _ = Library.ShellOpen.OpenAsync(opened);
            else if (e.Source is Button { Name: "ActiveButton" or "AllButton", DataContext: MetadataEntry { ShowTrackFilter: true } title } filter)
                SetActiveOnly(title.Name == "字幕", filter.Name == "ActiveButton");
            else if (e.Source is Button { Name: "ClearButton" })
                ClearTags();
            else if (e.Source is Button { Name: "RemoveButton", DataContext: MetadataEntry { Removable: true } entry } && _save != null)
            {
                // A field only the user added goes away; one from the source is hidden by an empty value.
                _save(entry.EditKey!, entry.Original == "" ? null : "");
                Reload();
            }
        });
        Pages.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, e) =>
        {
            if (e.Source is RadioButton { DataContext: MetadataEntry { IsTrackChoice: true, IsLockedOn: false } choice } radio
                && radio.IsChecked == true && !choice.IsPlaying)
                ChooseTrack(choice);
            else if (e.Source is CheckBox { DataContext: MetadataEntry { IsFlagEdit: true } entry } box && box.IsChecked != entry.IsChecked)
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
        _seek = null;
        _tracksChanged = null;
        _save = save;
        _recorded = load != null;
        _adding = false;
        var page = _pages[""];
        page.Load = load;
        page.Expanded.Clear();
        page.Folded.Clear();
        page.Groups.Clear();
        ShowPage(page);
        _liveRows = null;
        SetRows(page, load == null ? [] : LoadEntries(page));
    }

    /// <summary>
    /// Preview of the selected video, view only. 额外数据's "×" calls <paramref name="clearFile"/> (删除属性和个人信息,
    /// done in the file); a chapter's time calls <paramref name="seek"/>; the radio buttons choose the audio and subtitle
    /// that play (reported now, with the defaults, and on every change). 文件 and 视频 start folded.
    /// A file shown before keeps its page as the user left it; a new one shows 文件 and 视频 at once and fills in the
    /// other groups in the background (a spinner stands in for their rows).
    /// </summary>
    public void ShowFile(string key, Func<IReadOnlyList<MetadataEntry>> load, Func<Task> clearFile, Action<TimeSpan> seek,
        Action<Playback.TrackChoice> tracksChanged)
    {
        _seek = seek;
        _tracksChanged = tracksChanged;
        _save = null;
        _recorded = true;
        _adding = false;
        var fresh = !_pages.TryGetValue(key, out var page);
        page ??= NewFilePage(key, load, clearFile);
        page.Load = load;
        page.ClearFile = clearFile;
        ShowPage(page);
        if (fresh)
            _ = BuildAsync(page);
        else if (page.Built)
            SetRows(page, LoadEntries(page));  // only rows that changed (e.g. after 删除属性和个人信息) are rebuilt
        tracksChanged(Choice());
    }

    /// <summary>
    /// The files to get ready in the background (the other ones in the list, likeliest next first), one at a time once
    /// the shown one is complete and only while fewer than <see cref="KeptPages"/> are kept. Pages of files no longer
    /// listed are dropped.
    /// </summary>
    public void Prepare(IEnumerable<(string Key, Func<IReadOnlyList<MetadataEntry>> Load, Func<Task> ClearFile)> files)
    {
        _pending = files.ToList();
        var keep = _pending.Select(f => f.Key).Append(_page.Key).Append("").ToHashSet();
        foreach (var gone in _pages.Values.Where(p => !keep.Contains(p.Key)).ToList())
            Drop(gone);
        _ = PrepareNextAsync();
    }

    private void Drop(Page page)
    {
        page.Version++;
        _pages.Remove(page.Key);
        _recent.Remove(page.Key);
        Pages.Children.Remove(page.View);
    }

    private int FilePages => _pages.Count - 1;  // all but the page of ShowRecorded / the player

    private async Task PrepareNextAsync()
    {
        while (!_preparing && _page.Built && FilePages < KeptPages
               && _pending.FirstOrDefault(f => !_pages.ContainsKey(f.Key)) is { Key: not null } next)
        {
            _preparing = true;
            try
            {
                await BuildAsync(NewFilePage(next.Key, next.Load, next.ClearFile));
            }
            finally
            {
                _preparing = false;
            }
        }
    }

    private Page NewPage(string key, bool preview)
    {
        var page = new Page(key, preview);
        page.Items.ItemTemplate = new RowTemplate(this);
        page.Items.ItemsSource = page.Rows;
        Grid.SetIsSharedSizeScope(page.Items, true);
        page.View.Content = page.Items;
        page.Items.ContainerPrepared += (_, e) =>
        {
            if (!page.Hidden.Contains(page.Rows[e.Index]))
                return;
            e.Container.MaxHeight = 0;
            e.Container.Opacity = 0;
            e.Container.IsHitTestVisible = false;
        };
        page.View.Opacity = 0;
        page.View.IsHitTestVisible = false;
        _pages[key] = page;
        Pages.Children.Add(page.View);
        return page;
    }

    private Page NewFilePage(string key, Func<IReadOnlyList<MetadataEntry>> load, Func<Task> clearFile)
    {
        var page = NewPage(key, preview: true);
        page.Load = load;
        page.ClearFile = clearFile;
        page.Folded.UnionWith(["section:文件", "section:视频"]);
        // Defaults: the first default track of each kind (audio: else the first track); a forced subtitle is always on.
        var rows = load();
        var audio = rows.Where(r => r.TrackKind == "audio").ToList();
        var subtitles = rows.Where(r => r.TrackKind == "subtitle").ToList();
        page.Audio = (audio.FirstOrDefault(r => !r.IsNotDefault) ?? audio.FirstOrDefault())?.TrackNumber;
        page.ForcedSubtitle = subtitles.FirstOrDefault(r => r.IsForced)?.TrackNumber;
        page.Subtitle = subtitles.FirstOrDefault(r => !r.IsForced && !r.IsNotDefault)?.TrackNumber;
        return page;
    }

    /// <summary>Pages that are not shown stay in place (so they can be built) but cannot be seen or clicked.</summary>
    private void ShowPage(Page page)
    {
        _page.View.Opacity = 0;
        _page.View.IsHitTestVisible = false;
        _page.View.ZIndex = 0;
        _page = page;
        page.View.Opacity = 1;
        page.View.IsHitTestVisible = true;
        page.View.ZIndex = 1;
        if (page.Key.Length == 0)
            return;
        _recent.Remove(page.Key);
        _recent.Insert(0, page.Key);
        // Over the limit: pages prepared but never shown go first, then the one shown longest ago.
        while (FilePages > KeptPages)
            Drop(_pages.Values.Where(p => p.Key.Length > 0 && !_recent.Contains(p.Key)).FirstOrDefault()
                 ?? _pages[_recent[^1]]);
    }

    /// <summary>Shows the rows built while hiding, all at once.</summary>
    private static void Reveal(Page page)
    {
        if (page.Hidden.Count == 0)
            return;
        page.Hidden.Clear();
        for (var i = 0; i < page.Rows.Count; i++)
            if (page.Items.ContainerFromIndex(i) is { } row)
            {
                row.ClearValue(MaxHeightProperty);
                row.ClearValue(OpacityProperty);
                row.ClearValue(IsHitTestVisibleProperty);
            }
    }

    /// <summary>
    /// Fills a new page: 文件 and 视频 at once, then the other groups a few rows at a time in the background, kept out
    /// of sight (each group shows a spinner) until all of them are built, then shown together.
    /// </summary>
    private async Task BuildAsync(Page page)
    {
        var version = ++page.Version;
        page.Built = false;
        page.Hidden.Clear();
        page.Rows.Clear();
        var later = new List<(MetadataEntry Spinner, List<MetadataEntry> Rows)>();
        foreach (var block in Blocks(LoadEntries(page)))
        {
            if (!block[0].IsHeader || block[0].Name is "文件" or "视频" || block.Count == 1)
            {
                foreach (var row in block)
                    page.Rows.Add(row);
                continue;
            }
            var spinner = new MetadataEntry(block[0].Name, "", IsLoading: true);
            page.Rows.Add(block[0]);
            page.Rows.Add(spinner);
            later.Add((spinner, block.Skip(1).ToList()));
        }
        foreach (var (spinner, rows) in later)
        {
            for (var n = 0; n < rows.Count; n += Chunk)
            {
                // Background priority: after the last rows were laid out and drawn, and after any input.
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (page.Version != version)
                    return;
                var at = page.Rows.IndexOf(spinner);
                foreach (var row in rows.Skip(n).Take(Chunk))
                {
                    page.Hidden.Add(row);
                    page.Rows.Insert(at++, row);
                }
            }
        }
        // Let the last rows be laid out before everything appears.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (page.Version != version)
            return;
        foreach (var (spinner, _) in later)
            page.Rows.Remove(spinner);
        Reveal(page);
        page.Built = true;
        if (page == _page)
            _ = PrepareNextAsync();
    }

    /// <summary>The rows cut at each group title.</summary>
    private static IEnumerable<List<MetadataEntry>> Blocks(IReadOnlyList<MetadataEntry> rows)
    {
        var block = new List<MetadataEntry>();
        foreach (var row in rows)
        {
            if (row.IsHeader && block.Count > 0)
            {
                yield return block;
                block = [];
            }
            block.Add(row);
        }
        if (block.Count > 0)
            yield return block;
    }

    /// <summary>
    /// Brings the page's rows to <paramref name="rows"/>, keeping every row (and its controls) that did not change;
    /// stops a background build, whose remaining rows are added here.
    /// </summary>
    private static void SetRows(Page page, IReadOnlyList<MetadataEntry> rows)
    {
        page.Version++;
        page.Built = true;
        Reveal(page);
        var list = page.Rows;
        var wanted = rows.ToHashSet();
        var i = 0;
        foreach (var row in rows)
        {
            while (i < list.Count && !wanted.Contains(list[i]))
                list.RemoveAt(i);
            if (i < list.Count && list[i] == row)
            {
                i++;
                continue;
            }
            list.Insert(i++, row);
        }
        while (list.Count > i)
            list.RemoveAt(i);
    }

    /// <summary>Each kind of row gets its own small template, so a row builds only the controls it shows.</summary>
    private sealed class RowTemplate(MetadataPanel panel) : IDataTemplate
    {
        public Control? Build(object? param) => param is not MetadataEntry entry ? null : (entry switch
        {
            { IsLoading: true } => Template("LoadingRow"),
            { IsHeader: true } => Template("HeaderRow"),
            { IsAddRow: true } => Template("AddRow"),
            { IsEditable: true } or { CanDrop: true } or { Removable: true } => Template("FieldRow"),
            { IsTrackChoice: true } => Template("TrackRow"),
            { FilePath: not null } => Template("PathRow"),
            { CanPin: true } => Template("PinRow"),
            _ => Template("ViewRow"),
        }).Build(entry);

        private IDataTemplate Template(string key) => (IDataTemplate)panel.Resources[key]!;

        public bool Match(object? data) => data is MetadataEntry;
    }

    /// <summary>What plays: the chosen tracks, minus sound or subtitles switched off (a forced subtitle always shows).</summary>
    private Playback.TrackChoice Choice() =>
        new(_page.AudioOn ? _page.Audio : null, _page.SubtitlesOn ? _page.Subtitle : null, _page.ForcedSubtitle);

    private void ToggleKind(MetadataEntry track)
    {
        if (track.IsAudioTrack)
            _page.AudioOn = !_page.AudioOn;
        else
            _page.SubtitlesOn = !_page.SubtitlesOn;
        _tracksChanged?.Invoke(Choice());
        Reload();
    }

    /// <summary>Pins a field (or lifts the pin); kept for every video and across restarts.</summary>
    private void TogglePin(MetadataEntry field)
    {
        var settings = App.Current.AppSettings;
        if (!settings.Value.PinnedMetadata.Remove(field.PinKey))
            settings.Value.PinnedMetadata.Add(field.PinKey);
        settings.Save();
        Reload();
    }

    /// <summary>Active: only the audio track (or subtitles) that play are listed; ALL: every one. Part of the layout.</summary>
    private void SetActiveOnly(bool subtitles, bool on)
    {
        var layout = App.Current.Layout;
        if ((subtitles ? layout.Value.MetadataActiveSubtitles : layout.Value.MetadataActiveTracks) == on)
            return;
        if (subtitles)
            layout.Value.MetadataActiveSubtitles = on;
        else
            layout.Value.MetadataActiveTracks = on;
        layout.Save();
        Reload();
    }

    private void ChooseTrack(MetadataEntry track)
    {
        if (track.TrackKind == "audio")
            _page.Audio = track.TrackNumber;
        else
            _page.Subtitle = track.TrackNumber;
        _tracksChanged?.Invoke(Choice());
        Reload();
    }

    private void Show(PlaybackState state)
    {
        if (_recorded)
            return;
        var entries = state.IsLoaded ? state.Metadata : [];
        if (ReferenceEquals(_liveRows, entries))
            return;
        _liveRows = entries;
        SetRows(_page, entries);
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
        if (_page.ClearFile != null)
        {
            _ = _page.ClearFile();
            return;
        }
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
                _page.Folded.Remove(group.Key);
            else
                _page.Folded.Add(group.Key);
        }
        else if (group.IsExpanded)
            _page.Expanded.Add(group.Key);
        else
            _page.Expanded.Remove(group.Key);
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
        if (_page.Load == null || _adding)
            return;
        _adding = true;
        _page.Folded.Remove("section:额外数据");  // the new row must be visible
        SetRows(_page, LoadEntries(_page).Append(new MetadataEntry("", "", IsAddRow: true)).ToList());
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
        var page = _page;
        if (page.Load != null)
            Dispatcher.UIThread.Post(() => SetRows(page, _adding && page == _page
                ? LoadEntries(page).Append(new MetadataEntry("", "", IsAddRow: true)).ToList()
                : LoadEntries(page)));
    }

    /// <summary>The rows, with groups the user opened still open (an edit reloads everything).</summary>
    private static IReadOnlyList<MetadataEntry> LoadEntries(Page page)
    {
        var rows = page.Load!();
        MetadataGroup? Kept(MetadataGroup? group)
        {
            if (group == null)
                return null;
            if (!page.Groups.TryGetValue(group.Key, out var kept))
                page.Groups[group.Key] = kept = group;
            return kept;
        }
        rows = rows.Select(r => r.Group == null && r.Section == null ? r : r with { Group = Kept(r.Group), Section = Kept(r.Section) })
            .ToList();
        if (page.Preview)
            rows = rows.Select(r => r.TrackKind switch
            {
                "audio" => r with { IsPlaying = r.TrackNumber == page.Audio, IsKindOn = page.AudioOn },
                "subtitle" => r with { IsPlaying = r.IsForced || r.TrackNumber == page.Subtitle, IsKindOn = r.IsForced || page.SubtitlesOn },
                _ => r,
            }).ToList();
        foreach (var group in rows.SelectMany(r => new[] { r.Group, r.Section }).OfType<MetadataGroup>().Distinct())
            group.IsExpanded = group.IsSection ? !page.Folded.Contains(group.Key) : page.Expanded.Contains(group.Key);
        if (page.Preview)
            rows = PreviewExtras(rows);
        return rows;
    }

    /// <summary>Preview: pins on the fields of 文件 and 视频, the Active / ALL states, and with Active only the tracks that play.</summary>
    private static IReadOnlyList<MetadataEntry> PreviewExtras(IReadOnlyList<MetadataEntry> rows)
    {
        var pinned = App.Current.AppSettings.Value.PinnedMetadata;
        var layout = App.Current.Layout.Value;
        var playing = rows.Where(r => r is { IsTrackChoice: true, IsPlaying: true }).Select(r => r.Group!.Key).ToHashSet();
        bool Hidden(string? key) => key != null && !playing.Contains(key)
            && (layout.MetadataActiveTracks && key.StartsWith("audio:") || layout.MetadataActiveSubtitles && key.StartsWith("subtitle:"));
        return rows
            .Where(r => !Hidden(r.Group?.Key))
            .Select(r => r switch
            {
                { IsHeader: true, ShowTrackFilter: true } =>
                    r with { ActiveOnly = r.Name == "字幕" ? layout.MetadataActiveSubtitles : layout.MetadataActiveTracks },
                { IsHeader: false, Section.Key: "section:文件" or "section:视频" } => r with { CanPin = true, IsPinned = pinned.Contains(r.PinKey) },
                _ => r,
            }).ToList();
    }
}
