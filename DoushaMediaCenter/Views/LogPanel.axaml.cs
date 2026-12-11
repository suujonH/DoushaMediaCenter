using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Threading;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Views;

/// <summary>
/// Shows <see cref="Log.Entries"/>. Follows new lines while scrolled to the bottom; otherwise the view stays where
/// the user left it, even as old lines are trimmed.
/// </summary>
public partial class LogPanel : UserControl
{
    public const double RowHeight = 20;

    public static readonly IValueConverter LevelText = new FuncValueConverter<LogLevel, string>(level => level switch
    {
        LogLevel.Debug => "DEBUG",
        LogLevel.Info => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        _ => level.ToString(),
    });

    // Info returns UnsetValue so the row keeps the theme's text color.
    public static readonly IValueConverter LevelBrush = new FuncValueConverter<LogLevel, object?>(level => level switch
    {
        LogLevel.Debug => Brushes.Gray,
        LogLevel.Warning => new SolidColorBrush(Color.Parse("#D29922")),
        LogLevel.Error => new SolidColorBrush(Color.Parse("#E5484D")),
        _ => AvaloniaProperty.UnsetValue,
    });

    private readonly HashSet<LogLevel> _shown = [.. Enum.GetValues<LogLevel>()];
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private string _search = "";
    private ObservableCollection<LogEntry> _view = [];
    private bool _followTail = true;
    // Only the newest _range lines of this run are filtered and shown; 0 = all of them.
    private int _range = 2000;
    private static readonly (string Name, int Count)[] Ranges = [("最新 100 条", 100), ("最新 500 条", 500), ("最新 2000 条", 2000), ("无限制", 0)];

    public LogPanel()
    {
        InitializeComponent();
        ClearButton.Click += (_, _) => Log.Clear();
        RangePicker.ItemsSource = Ranges.Select(r => r.Name).ToList();
        RangePicker.SelectedIndex = Array.FindIndex(Ranges, r => r.Count == _range);
        RangePicker.SelectionChanged += (_, _) =>
        {
            if (RangePicker.SelectedIndex >= 0)
            {
                _range = Ranges[RangePicker.SelectedIndex].Count;
                Rebuild();
            }
        };
        Bind(DebugToggle, LogLevel.Debug);
        Bind(InfoToggle, LogLevel.Info);
        Bind(WarningToggle, LogLevel.Warning);
        Bind(ErrorToggle, LogLevel.Error);
        // Search re-filters shortly after typing stops.
        _searchDelay.Tick += (_, _) =>
        {
            _searchDelay.Stop();
            _search = SearchBox.Text?.Trim() ?? "";
            Rebuild();
        };
        SearchBox.TextChanged += (_, _) =>
        {
            ClearSearchButton.IsVisible = !string.IsNullOrEmpty(SearchBox.Text);
            _searchDelay.Stop();
            _searchDelay.Start();
        };
        ClearSearchButton.Click += (_, _) => SearchBox.Text = "";
        Scroller.ScrollChanged += OnScrollChanged;
        Log.Entries.CollectionChanged += OnEntriesChanged;
        Rebuild();
    }

    private void Bind(ToggleButton toggle, LogLevel level) => toggle.IsCheckedChanged += (_, _) =>
    {
        if (toggle.IsChecked == true)
            _shown.Add(level);
        else
            _shown.Remove(level);
        Rebuild();
    };

    /// <summary>The single filter: level toggles and search text together.</summary>
    private bool Matches(LogEntry entry) =>
        _shown.Contains(entry.Level) &&
        (_search.Length == 0 ||
         entry.Message.Contains(_search, StringComparison.OrdinalIgnoreCase) ||
         entry.Source.Contains(_search, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Re-applies the filter after it changed. If the visible lines differ, jump to the newest line wherever the
    /// view was; if they are the same, leave the view untouched.
    /// </summary>
    private void Rebuild()
    {
        var filtered = InRange().Where(Matches).ToList();
        if (Lines.ItemsSource != null && filtered.SequenceEqual(_view))
            return;
        _view = new ObservableCollection<LogEntry>(filtered);
        Lines.ItemsSource = _view;
        _followTail = true;
        Dispatcher.UIThread.Post(Scroller.ScrollToEnd, DispatcherPriority.Background);
    }

    /// <summary>The newest <see cref="_range"/> lines of the log (all when unlimited).</summary>
    private IEnumerable<LogEntry> InRange() =>
        _range <= 0 || Log.Entries.Count <= _range ? Log.Entries : Log.Entries.Skip(Log.Entries.Count - _range);

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // Only the user's scrolling or a resize decides whether to follow; growth of the content does not.
        if (e.OffsetDelta.Y != 0 || e.ViewportDelta.Y != 0)
            _followTail = Scroller.Offset.Y >= Scroller.Extent.Height - Scroller.Viewport.Height - 2;
    }

    // Mirrors changes of the full log into the filtered view.
    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                // New lines only follow the tail if the view is already at the bottom.
                var added = e.NewItems!.Cast<LogEntry>().Where(Matches).ToList();
                if (added.Count == 0)
                    return;
                foreach (var entry in added)
                    _view.Add(entry);
                DropOutOfRange();
                if (_followTail)
                {
                    // Re-check when it runs: the user may have scrolled up after this line arrived.
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_followTail)
                            Scroller.ScrollToEnd();
                    }, DispatcherPriority.Background);
                }
                break;
            case NotifyCollectionChangedAction.Remove:
                // The log only trims its oldest lines, which are also the oldest in the view.
                var removed = 0;
                foreach (LogEntry entry in e.OldItems!)
                {
                    if (_view.Count > 0 && ReferenceEquals(_view[0], entry))
                    {
                        _view.RemoveAt(0);
                        removed++;
                    }
                }
                KeepViewStill(removed);
                break;
            default:
                Rebuild();
                break;
        }
    }

    /// <summary>Lines that left the newest-N range leave the view too (they are always its oldest).</summary>
    private void DropOutOfRange()
    {
        if (_range <= 0 || Log.Entries.Count <= _range || _view.Count == 0)
            return;
        var oldest = Log.Entries[Log.Entries.Count - _range];
        var removed = 0;
        while (_view.Count > 0 && _view[0].Time < oldest.Time)
        {
            _view.RemoveAt(0);
            removed++;
        }
        KeepViewStill(removed);
    }

    /// <summary>Lines removed above the view: shift up by as much so the visible lines stay put.</summary>
    private void KeepViewStill(int removed)
    {
        if (removed > 0 && !_followTail)
        {
            var offset = Scroller.Offset;
            Scroller.Offset = offset.WithY(Math.Max(0, offset.Y - RowHeight * removed));
        }
    }
}
