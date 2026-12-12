using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace DoushaMediaCenter.Views;

/// <summary>Guards "add media" entry points: without an archive storage nothing can be added.</summary>
public static class StorageRequiredDialog
{
    /// <summary>True when media can be added; otherwise asks to open the storage settings and returns false.</summary>
    public static async Task<bool> CheckAsync(Visual from)
    {
        if (App.Current.Transcode.AddBlockedReason is not { } reason)
            return true;
        var owner = TopLevel.GetTopLevel(from) as Window;
        var dialog = new ConfirmDialog("无法添加", reason, "前往设置");
        var go = owner != null ? await dialog.ShowDialog<bool>(owner) : false;
        if (go && (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is MainWindow main)
            main.ShowSettings("存储");
        return false;
    }
}
