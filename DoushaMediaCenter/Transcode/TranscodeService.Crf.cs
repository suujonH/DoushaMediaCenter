using System.Globalization;
using System.Text.Json;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Transcode;

public sealed partial class TranscodeService
{
    /// <summary>The plan may be edited while the job has not been confirmed (确认编码) and no worker has it.</summary>
    public static bool CanEditPlan(TranscodeJobRecord job) =>
        job.State is JobState.Pending or JobState.Failed or JobState.Canceled && job.Stage(JobStage.Confirm).State != StageState.Done;

    /// <summary>Sets the CRF of video rungs (by rung Id) in an unconfirmed job's plan; true when the plan has those values afterwards.</summary>
    /// <param name="fps">Frame rate of all rungs; null keeps the source's.</param>
    /// <param name="caps">Bit rate caps to change (by rung Id).</param>
    public bool SetVideoCrfs(string jobId, IReadOnlyDictionary<string, double> crfs, double? fps, IReadOnlyDictionary<string, int> caps)
    {
        if (crfs.Count == 0)
            return false;
        return EditPlan(jobId, plan => PlanCrf.ApplyCaps(PlanCrf.ApplyFps(PlanCrf.Apply(plan, crfs), fps), caps), crfs);
    }

    /// <summary>Like the other one; the frame rate and the caps stay.</summary>
    public bool SetVideoCrfs(string jobId, IReadOnlyDictionary<string, double> crfs)
    {
        if (crfs.Count == 0)
            return false;
        return EditPlan(jobId, plan => PlanCrf.Apply(plan, crfs), crfs);
    }

    private bool EditPlan(string jobId, Func<string, string> edit, IReadOnlyDictionary<string, double> crfs)
    {
        if (Store.Get(jobId) is not { } job || !CanEditPlan(job))
            return false;
        string plan;
        try
        {
            plan = edit(job.Plan);
        }
        catch (JsonException e)
        {
            Log.Warning("Transcode", $"任务 {job.FileName} 的编码方案无法读取：{e.Message}");
            return false;
        }
        if (plan == job.Plan)
            return true;
        var ok = Store.SetUnconfirmedPlan(jobId, plan);
        if (ok)
            Log.Info("Transcode", $"已修改 {job.FileName} 的 CRF：{string.Join("，", crfs.Select(kv => $"{kv.Key} {kv.Value.ToString("0.#", CultureInfo.InvariantCulture)}"))}");
        return ok;
    }

    /// <summary>The new plan with the manual CRFs of the old one; the new plan as is when the old one cannot be read.</summary>
    private static string KeepCrfs(string? oldPlan, string newPlan) => PlanCrf.CarryOver(oldPlan, newPlan);
}
