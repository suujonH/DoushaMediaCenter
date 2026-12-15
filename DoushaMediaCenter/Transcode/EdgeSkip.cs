namespace DoushaMediaCenter.Transcode;

/// <summary>
/// Roughly how long the intro and the credits are (seconds). A filter for showing VMAF without them: measuring and the stored
/// records always cover the whole file. Both 0 = no filter.
/// </summary>
public readonly record struct EdgeSkip(double Intro, double Outro)
{
    /// <summary>The part of a file that counts; all of it when the two leave less than a second.</summary>
    public (double Start, double End) Window(double duration)
    {
        var (start, end) = (Math.Max(0, Intro), duration - Math.Max(0, Outro));
        return end - start < 1 ? (0, duration) : (start, end);
    }

    /// <summary>The parts of a file that do not count.</summary>
    public IReadOnlyList<(double Start, double End)> Skipped(double duration)
    {
        var (start, end) = Window(duration);
        return new[] { (Start: 0.0, End: start), (Start: end, End: duration) }.Where(r => r.End > r.Start).ToList();
    }

    /// <summary>Whether a frame counts. An edge that is not skipped has no limit: the last frames may lie past the duration.</summary>
    public bool Counts(double time, double duration)
    {
        var (start, end) = Window(duration);
        return (start <= 0 || time >= start) && (end >= duration || time < end);
    }

    /// <summary>A copy to show, without the VMAF of the skipped frames; sizes and bit rate stay.</summary>
    public QualityRecord Apply(QualityRecord record)
    {
        if (Intro <= 0 && Outro <= 0)
            return record;
        var skip = this;
        return new QualityRecord
        {
            Key = record.Key, Scope = record.Scope, SourceDuration = record.SourceDuration, MaxKbps = record.MaxKbps, Spans = record.Spans,
            Created = record.Created,
            Frames = record.Frames.Select(f => skip.Counts(f.Time, record.SourceDuration) ? f : f with { Vmaf = float.NaN }).ToArray(),
        };
    }
}
