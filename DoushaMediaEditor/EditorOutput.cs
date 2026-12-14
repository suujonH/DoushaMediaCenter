using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace DoushaMediaEditor;

/// <summary>Where edited files go: a new file next to the original (never overwriting anything), or a picked path; never the original.</summary>
public static class EditorOutput
{
    public static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return ".mkv";
        return extension.StartsWith('.') ? extension : "." + extension;
    }

    /// <summary>First free <c>name.tag.ext</c>, then <c>name.tag (2).ext</c>... next to the source.</summary>
    public static string NextFree(string source, string tag, string extension)
    {
        var full = Path.GetFullPath(source);
        var dir = Path.GetDirectoryName(full)!;
        var name = Path.GetFileNameWithoutExtension(full);
        var ext = NormalizeExtension(extension);
        var candidate = Path.Combine(dir, $"{name}.{tag}{ext}");
        for (var n = 2; Taken(candidate, full); n++)
            candidate = Path.Combine(dir, $"{name}.{tag} ({n}){ext}");
        return candidate;
    }

    private static bool Taken(string c, string original) =>
        File.Exists(c) || Directory.Exists(c) || File.Exists(c + ".part") || SamePath(c, original);

    /// <summary>Copies to <c>to.part</c> (cancellable, with progress), then moves it into place; a failure removes the .part.</summary>
    public static async Task SaveCopyAsync(string from, string to, string original, bool overwrite,
        IProgress<double>? progress, CancellationToken ct)
    {
        if (SamePath(to, original))
            throw new InvalidOperationException("不能覆盖原文件");
        if (SamePath(from, to))
            throw new InvalidOperationException("目标与临时文件相同");
        if (!overwrite && File.Exists(to))
            throw new IOException($"文件已存在：{to}");

        var part = to + ".part";
        try
        {
            await using var src = new FileStream(from, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 20, useAsync: true);
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                var buffer = new byte[1 << 20];
                var length = src.Length;
                long done = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    progress?.Report(length > 0 ? done / (double)length : 1);
                }
            }
            File.Move(part, to, overwrite);
            progress?.Report(1);
        }
        catch
        {
            try
            {
                File.Delete(part);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    /// <summary>System save dialog starting at the suggested name next to the source; null = cancelled.</summary>
    public static async Task<string?> PickSaveAsAsync(TopLevel top, string source, string tag, string extension)
    {
        var ext = NormalizeExtension(extension);
        var suggested = NextFree(source, tag, ext);
        var folder = await top.StorageProvider.TryGetFolderFromPathAsync(new Uri(Path.GetDirectoryName(suggested)!));
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "另存为",
            SuggestedFileName = Path.GetFileName(suggested),
            SuggestedStartLocation = folder,
            DefaultExtension = ext.TrimStart('.'),
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("视频") { Patterns = [$"*{ext}"] }],
        });
        return file?.TryGetLocalPath();
    }

    public static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe")
            {
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = false,
            });
        }
        catch (Win32Exception e)
        {
            Log.Warning("Edit", $"无法打开文件夹：{e.Message}");
        }
    }

    public static bool SamePath(string? a, string? b) =>
        a != null && b != null
        && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
