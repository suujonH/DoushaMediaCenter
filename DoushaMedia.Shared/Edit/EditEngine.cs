using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using DoushaMedia.Shared;

namespace DoushaMediaCenter.Edit;

public sealed class EditEngineException(string message) : Exception(message);

/// <summary>Runs Tools/delogo/edit.py and reads its JSON-lines events.</summary>
public static class EditEngine
{
    /// <summary>Bumped when the scripts change what they produce (part of cache keys).</summary>
    public const int Version = 1;

    public static string Script => Path.Combine(AppContext.BaseDirectory, "Tools", "delogo", "edit.py");

    /// <summary>Runs one command; onEvent gets every event except result/error; returns the result object.</summary>
    public static async Task<JsonElement> RunAsync(string python, string script, IReadOnlyList<string> args,
        Action<JsonElement> onEvent, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(python)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(script);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["PYTHONIOENCODING"] = "utf-8";

        Process process;
        try
        {
            process = ChildProcess.Start(start) ?? throw new EditEngineException("无法启动 Python，请在设置里检查 Python 路径");
        }
        catch (Win32Exception)
        {
            throw new EditEngineException("无法启动 Python，请在设置里检查 Python 路径");
        }

        using (process)
        {
            // stderr (model loading, ffmpeg) is only kept for the error message.
            var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var stderr = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    errors.Enqueue(line);
                    while (errors.Count > 20)
                        errors.TryDequeue(out _);
                }
            });
            string? error = null;
            JsonElement? result = null;
            await using (cancellationToken.Register(() =>
                         {
                             try { process.Kill(entireProcessTree: true); }
                             catch (InvalidOperationException) { }
                         }))
            {
                try
                {
                    while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } text)
                    {
                        if (!text.StartsWith('{'))
                            continue;
                        using var doc = JsonDocument.Parse(text);
                        var root = doc.RootElement;
                        var kind = root.TryGetProperty("event", out var ev) ? ev.GetString() : null;
                        switch (kind)
                        {
                            case "result":
                                result = root.Clone();
                                break;
                            case "error":
                                error = root.TryGetProperty("message", out var m) ? m.GetString() : null;
                                break;
                            default:
                                onEvent(root.Clone());
                                break;
                        }
                    }
                    await process.WaitForExitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // the kill above ends the process; fall through to ThrowIfCancellationRequested
                }
            }
            await stderr;
            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || error != null)
            {
                SharedLog.Warning("Edit", string.Join("\n", errors));
                throw new EditEngineException(error ?? $"处理失败（退出码 {process.ExitCode}）");
            }
            return result ?? throw new EditEngineException("没有得到结果");
        }
    }
}
