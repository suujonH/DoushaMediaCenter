using DoushaMediaCenter.Data;

namespace DoushaMediaCenter.MediaLibrary;

/// <summary>What goes with the chosen pictures of an item; keys are those of <see cref="LibraryService.SetImagesAsync"/>.</summary>
/// <param name="Sides">The longest side a chosen picture is scaled to; left out: the highest.</param>
/// <param name="Uploads">The user's own pictures, used or not, the newest last.</param>
public sealed record ImageExtras(IReadOnlyDictionary<(ImageType Type, string Key), int> Sides, IReadOnlyDictionary<ImageType, IReadOnlyList<string>> Uploads)
{
    public static readonly ImageExtras None = new(new Dictionary<(ImageType, string), int>(), new Dictionary<ImageType, IReadOnlyList<string>>());

    public bool Same(ImageExtras other) =>
        Sides.Count == other.Sides.Count && Sides.All(s => other.Sides.TryGetValue(s.Key, out var side) && side == s.Value)
        && Enum.GetValues<ImageType>().All(t => (Uploads.GetValueOrDefault(t) ?? []).SequenceEqual(other.Uploads.GetValueOrDefault(t) ?? []));

    /// <summary>With every key replaced.</summary>
    public ImageExtras Map(Func<string, string> key) => new(
        Sides.DistinctBy(s => (s.Key.Type, key(s.Key.Key))).ToDictionary(s => (s.Key.Type, key(s.Key.Key)), s => s.Value),
        Uploads.ToDictionary(u => u.Key, u => (IReadOnlyList<string>)u.Value.Select(key).Distinct().ToList()));
}
