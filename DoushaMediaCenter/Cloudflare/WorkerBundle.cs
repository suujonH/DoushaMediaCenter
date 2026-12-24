using System.Security.Cryptography;

namespace DoushaMediaCenter.Cloudflare;

/// <summary>The Worker script embedded in the exe (Cloudflare/Worker/worker.js). Its version is the hash of the script.</summary>
public static class WorkerBundle
{
    public const string CompatibilityDate = "2025-06-01";

    private static readonly Lazy<byte[]> Script = new(() =>
    {
        using var stream = typeof(WorkerBundle).Assembly.GetManifestResourceStream("worker.js")
            ?? throw new InvalidOperationException("程序缺少 Worker 脚本");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    });

    public static byte[] Module => Script.Value;

    public static string Version { get; } = Convert.ToHexStringLower(SHA256.HashData(Module))[..12];

    /// <summary>The version an update would bring to the deployed Worker; null when it has this script.</summary>
    public static string? UpdateFor(WorkerDeployment worker) => worker.ScriptVersion == Version ? null : Version;
}
