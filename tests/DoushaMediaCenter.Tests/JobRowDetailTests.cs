using DoushaMediaCenter.Data;
using DoushaMediaCenter.Views;

namespace DoushaMediaCenter.Tests;

public sealed class JobRowDetailTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void A_finished_row_shows_the_frame_rate_and_not_when_it_ended()
    {
        var store = new TranscodeStore(_db.Database);
        var sha = _db.AddVideo();
        store.Add("job", sha, "a.mkv", null, "p", "{}", JobState.Pending);
        var record = store.Get("job")! with { State = JobState.Completed, FinishedAt = DateTimeOffset.UtcNow };
        string Detail(TranscodeJobRecord r) => new JobRow(r, new Dictionary<string, string>(), default, [], []).Detail;
        Assert.EndsWith(" · 23.98fps", Detail(record));
        Assert.DoesNotContain("结束", Detail(record));
        Assert.DoesNotContain("fps", Detail(record with { FrameRate = null }));
    }
}
