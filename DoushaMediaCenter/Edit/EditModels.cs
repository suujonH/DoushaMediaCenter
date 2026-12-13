using System.Text.Json.Serialization;

namespace DoushaMediaCenter.Edit;

public enum SelectionMode { Detector, Area, Mosaic }

public sealed record BoxAt(double At, int X, int Y, int W, int H);

public sealed record Detection(int X, int Y, int W, int H, double Score, IReadOnlyList<(int X, int Y)>? Polygon);

public sealed record ScanSample(double At, IReadOnlyList<Detection> Detections);

public sealed record DetectedRange(double Start, double End, int X, int Y, int W, int H);

public sealed record MediaGeometry(int Width, int Height, double Fps, double Duration, bool Interlaced);

public sealed record EngineProgress(string Stage, double? Done, string Text);

/// <summary>One selection as saved in session.json.</summary>
public sealed class SelectionDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public bool Renamed { get; set; }
    public SelectionMode Mode { get; set; }
    /// <summary>The user switched the type on the card: no more suggestions.</summary>
    public bool ModeChosen { get; set; }
    /// <summary>The user's boxes, each at its own moment, in drawing order.</summary>
    public List<BoxAt> Boxes { get; set; } = [];

    /// <summary>Sessions before multi-box saved one box here; read once into Boxes, never written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BoxAt? Box
    {
        get => null;
        set
        {
            if (value != null && !Boxes.Contains(value))
                Boxes.Insert(0, value);
        }
    }
    public double Interval { get; set; }
    public double Threshold { get; set; }
    public string? Weights { get; set; }
    public string? ScanFile { get; set; }
    /// <summary>What the last finished 训练 / 扫描 ran on (see <see cref="CurrentRunKey"/>); differs = needs a new run.</summary>
    public string? RunKey { get; set; }

    /// <summary>Everything a run depends on: the type, the interval and the boxes (none for a mosaic).</summary>
    public string CurrentRunKey() => FormattableString.Invariant(
        $"{Mode}|{Interval}|{(Mode == SelectionMode.Mosaic ? "" : string.Join(";", Boxes.Select(b => $"{b.At},{b.X},{b.Y},{b.W},{b.H}")))}");
    /// <summary>[start, end] spans the user deleted (sessions from before <see cref="Accepted"/>).</summary>
    public List<double[]> Excluded { get; set; } = [];
    /// <summary>[start, end] spans the user added from the matches; a detected range overlapping one is used.
    /// Null = every detected range is used (sessions from before matches had to be added).</summary>
    public List<double[]>? Accepted { get; set; }
}

/// <summary>session.json of one file.</summary>
public sealed class EditSessionFile
{
    public int Version { get; set; } = 1;
    /// <summary>Counter for default names: 新选区, 新选区2, ...</summary>
    public int NextNumber { get; set; } = 1;
    public List<SelectionDefinition> Selections { get; set; } = [];
}
