using Avalonia.Controls;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Logging;

namespace DoushaMediaCenter.Views;

/// <summary>Deleting videos from the transcode list or a library: the job, the library item and the files always go together.</summary>
internal static class DeleteVideos
{
    /// <summary>Asks for and deletes these files (hash).</summary>
    public static async Task<bool> FilesAsync(Window owner, string what, IReadOnlyList<string> files)
    {
        if (!await AskAsync(owner, what, files))
            return false;
        await RunAsync(files.Select(f => (Func<Task>)(() => App.Current.Adoptions.DeleteFileAsync(f))), what);
        return true;
    }

    /// <summary>Asks for and deletes these items with everything under them; <paramref name="then"/> runs when all of it is gone.</summary>
    public static async Task<bool> ItemsAsync(Window owner, string what, IReadOnlyList<string> items, Action? then = null)
    {
        var files = App.Current.Libraries.Store.FilesOnlyIn(items);
        return await AskAsync(owner, what, files) && await RunAsync([async () =>
        {
            await App.Current.Adoptions.DeleteItemsAsync(items);
            then?.Invoke();
        }], what);
    }

    private static async Task<bool> AskAsync(Window owner, string what, IReadOnlyList<string> files)
    {
        var message = $"删除{what}？";
        if (files.Count > 0)
        {
            var alone = await Task.Run(() =>
            {
                var sources = App.Current.Transcode.Store.List().ToLookup(j => j.Sha256, j => j.SourcePath);
                return files.Count(f => !File.Exists(Library.LocalPaths.Find(f)) && !sources[f].Any(File.Exists));
            });
            message += $"\n{(files.Count == 1 ? "" : $"{files.Count} 个视频的")}媒体库条目、转码记录、归档和 HLS 会一起删除，不能恢复。"
                       + "\n本地原文件、VMAF 和码率信息会保留。"
                       + (alone == 0 ? "" : files.Count == 1 ? "\n\n本地没有原文件，归档是唯一的副本。" : $"\n\n其中 {alone} 个本地没有原文件，归档是唯一的副本。");
        }
        return await new ConfirmDialog("删除", message).ShowDialog<bool>(owner);
    }

    private static Task<bool> RunAsync(IEnumerable<Func<Task>> deletions, string what) => Task.Run(async () =>
    {
        var ok = true;
        foreach (var delete in deletions)
        {
            try
            {
                await delete();
            }
            catch (Exception e)
            {
                ok = false;
                Log.Error("Library", $"删除{what}失败：{e.Message}");
            }
        }
        if (ok)
            Log.Info("Library", $"已删除{what}");
        await App.Current.PurgeService.RunOnceAsync(CancellationToken.None);
        return ok;
    });
}
