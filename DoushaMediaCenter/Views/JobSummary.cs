using DoushaMediaCenter.Data;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Views;

/// <summary>The line below the transcode list: what is being done to the jobs right now, e.g. "归档中 4 · 等待上传 33 · 已完成 17".</summary>
public static class JobSummary
{
    private static readonly string[] Order =
        ["待开始", "归档中", "上传源文件中", "转码中", "上传中", "等待转码", "等待上传", StreamingTarget.Waiting, "已暂停", "已完成", "失败", "已取消"];

    /// <param name="waits">Jobs that wait for their file to be in a library.</param>
    public static string Of(IEnumerable<TranscodeJobRecord> jobs, Func<TranscodeJobRecord, bool>? waits = null)
    {
        var counts = jobs.SelectMany(j => waits?.Invoke(j) == true ? [StreamingTarget.Waiting] : Describe(j)).CountBy(s => s).ToDictionary();
        return string.Join(" · ", Order.Where(counts.ContainsKey).Select(s => $"{s} {counts[s]}"));
    }

    /// <summary>Stages that run side by side each count; a waiting job counts once, by what it waits for.</summary>
    private static IReadOnlyList<string> Describe(TranscodeJobRecord job)
    {
        StageState Of(JobStage stage) => job.Stage(stage).State;
        var list = new List<string>();
        // The archive copy may outlast the job itself.
        if (Of(JobStage.Archive) == StageState.Running)
            list.Add("归档中");
        if (job.IsFinished || job.State == JobState.Pending)
        {
            list.Add(JobRow.StateName(job.State));
            return list;
        }
        if (Of(JobStage.Bucket) == StageState.Running)
            list.Add("上传源文件中");
        if (Of(JobStage.Transcode) == StageState.Running)
            list.Add("转码中");
        if (Of(JobStage.Process) == StageState.Running)
            list.Add("上传中");
        if (list.Count == 0)
            list.Add(job.Stages.Any(s => s.State == StageState.Paused) ? "已暂停"
                : Of(JobStage.Transcode) == StageState.Done ? "等待上传"
                : job.State == JobState.Running ? "转码中" : "等待转码");
        return list;
    }
}
