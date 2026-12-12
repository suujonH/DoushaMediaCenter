using System.ComponentModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DoushaMediaCenter.Edit;

// Namespace is Views (not Views.Edit) so it does not shadow DoushaMediaCenter.Edit inside the other views.
namespace DoushaMediaCenter.Views;

public enum SlotState { Empty, Fresh, Drawn }

/// <summary>One card of the selection list. Every property change raises PropertyChanged (the card is rebuilt from it).</summary>
public sealed class SelectionSlot : INotifyPropertyChanged
{
    public static readonly Color[] Palette =
        new[] { "#E8505B", "#3FA7F5", "#F5B83F", "#5BD17A", "#B07CF5", "#F57CC8", "#4FD1C5", "#F5833F" }
            .Select(Color.Parse).ToArray();

    private static int _created;

    /// <summary>The next palette colour, in creation order, cycling.</summary>
    public static Color NextColor() => Palette[_created++ % Palette.Length];

    private SelectionDefinition? _definition;
    private SlotState _state;
    private bool _isSelected;
    private Color _color = Palette[0];
    private Bitmap? _thumbnail;
    private Size _sourceSize;
    private IReadOnlyList<ScanSample> _samples = [];
    private IReadOnlyList<DetectedRange> _ranges = [];
    private double? _busy;
    private string? _busyText;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Null when Empty.</summary>
    public SelectionDefinition? Definition
    {
        get => _definition;
        set { _definition = value; Raise(nameof(Definition)); Refresh(); }
    }

    public SlotState State { get => _state; set => Set(ref _state, value, nameof(State)); }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value, nameof(IsSelected)); }
    public Color Color { get => _color; set => Set(ref _color, value, nameof(Color)); }
    public Bitmap? Thumbnail { get => _thumbnail; set => Set(ref _thumbnail, value, nameof(Thumbnail)); }

    /// <summary>Pixel size of the source video, so the card can draw detections over the thumbnail (0 = unknown, nothing drawn).</summary>
    public Size SourceSize { get => _sourceSize; set => Set(ref _sourceSize, value, nameof(SourceSize)); }

    public IReadOnlyList<ScanSample> Samples
    {
        get => _samples;
        set { _samples = value; Raise(nameof(Samples)); }
    }

    public IReadOnlyList<DetectedRange> Ranges
    {
        get => _ranges;
        set { _ranges = value; Raise(nameof(Ranges)); Raise(nameof(Summary)); }
    }

    /// <summary>0..1; NaN = indeterminate; null = idle.</summary>
    public double? Busy { get => _busy; set => Set(ref _busy, value, nameof(Busy)); }

    public string? BusyText
    {
        get => _busyText;
        set { _busyText = value; Raise(nameof(BusyText)); Raise(nameof(Summary)); }
    }

    public string Name => Definition?.Name ?? "";
    public SelectionMode Mode => Definition?.Mode ?? SelectionMode.Detector;

    public string Summary
    {
        get
        {
            if (Busy != null && !string.IsNullOrEmpty(BusyText))
                return BusyText;
            if (BusyText is { Length: > 0 } failed)
                return failed;
            var where = Definition?.Box is { } b ? $"{b.X},{b.Y} · {b.W}×{b.H}"
                : Mode == SelectionMode.Mosaic ? "全画面" : "";
            var total = Ranges.Sum(r => Math.Max(0, r.End - r.Start));
            var seconds = (int)Math.Round(total);
            var ranges = $"{Ranges.Count} 段 · 共 {seconds / 60}:{seconds % 60:00}";
            return where.Length > 0 ? $"{where} · {ranges}" : ranges;
        }
    }

    /// <summary>Kept when the selection is deselected: it has a box, was renamed, or is a mosaic one.</summary>
    public bool IsKept => Definition is { } d && (d.Box != null || d.Renamed || d.Mode == SelectionMode.Mosaic);

    /// <summary>Raises the derived properties; call after changing the definition in place.</summary>
    public void Refresh()
    {
        Raise(nameof(Name));
        Raise(nameof(Mode));
        Raise(nameof(Summary));
        Raise(nameof(IsKept));
    }

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        Raise(name);
        if (name == nameof(Busy))
            Raise(nameof(Summary));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
