using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Dispatch;

/// <summary>Hands sources out from the archive or staging storage and outputs into the default streaming storage.</summary>
public sealed class StorageDispatchStorage(StorageStore storages, TranscodeService transcode, LibraryStore library) : IDispatchStorage
{
    public string? Unavailable => storages.DefaultStreaming == null ? "未设置默认流媒体存储" : null;

    public string PresignSource(TranscodeJobRecord job, TimeSpan lifetime)
    {
        // Staged copy if there is one, otherwise the archived object itself (object-store archives need no staging).
        string storageId, key;
        if (job.SourceStorageId != null)
            (storageId, key) = (job.SourceStorageId, StorageKeys.Source(job.Sha256));
        else
        {
            var archive = transcode.Archives.Find(job.Sha256) ?? throw new InvalidOperationException("文件没有归档");
            (storageId, key) = (archive.StorageId, archive.Key);
        }
        var record = storages.Get(storageId) ?? throw new InvalidOperationException("源文件所在的存储已删除");
        using var client = transcode.StorageFactory(record);
        return client.PresignGet(key, lifetime);
    }

    public (JobOutput Output, string StorageId) OutputFor(TranscodeJobRecord job)
    {
        // A media already streaming from some storage keeps its outputs there; otherwise the default.
        var preferred = library.StreamingStorageFor(job.Sha256) is { } id ? storages.Get(id) : null;
        var s = (preferred is { CanStream: true } ? preferred : storages.DefaultStreaming)
                ?? throw new InvalidOperationException("未设置默认流媒体存储");
        var output = new JobOutput(s.ServiceUrl, s.EffectiveRegion, s.Bucket!, s.AccessKeyId!, s.SecretAccessKey!, s.SessionToken,
            StorageKeys.OutputPrefix(job.Id, job.Attempts), s.ForcePathStyle);
        return (output, s.Id);
    }

    public Task DeleteSourceAsync(TranscodeJobRecord job) => transcode.DeleteSourceAsync(job.Sha256, job.SourceStorageId);
}

/// <summary>
/// The embedded Kestrel server workers poll (default http://0.0.0.0:8780). Restarts when its port or on/off setting
/// changes; reclaims stale jobs every minute.
/// </summary>
public sealed class DispatchServer(DispatchService service, Func<DispatchSettings> settings, Action<string> reportStatus) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplication? _app;
    private Timer? _reclaim;
    private (bool Enabled, int Port)? _running;
    private DateTimeOffset _listeningSince;

    /// <summary>Starts, stops or restarts to match the settings.</summary>
    public async Task ApplyAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var wanted = (settings().Enabled, settings().Port);
            if (_running == wanted && (_app != null || !wanted.Enabled))
                return;
            await StopCoreAsync();
            _running = wanted;
            if (!wanted.Enabled)
            {
                reportStatus("已关闭");
                return;
            }
            try
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls($"http://0.0.0.0:{wanted.Port}");
                DispatchApi.ConfigureServices(builder.Services);
                var app = builder.Build();
                DispatchApi.Map(app, service);
                await app.StartAsync();
                _app = app;
                _listeningSince = DateTimeOffset.UtcNow;
                _reclaim = new Timer(_ => Reclaim(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
                Reclaim();
                reportStatus($"运行中：http://{LanAddress() ?? "localhost"}:{wanted.Port}（所有网卡）");
                Log.Info("Dispatch", $"Dispatch server listening on port {wanted.Port}");
            }
            catch (Exception e)
            {
                reportStatus($"启动失败：{e.Message}");
                Log.Error("Dispatch", $"Dispatch server could not start on port {wanted.Port}: {e.Message}");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Reclaim()
    {
        try
        {
            service.ReclaimStale(_listeningSince);
        }
        catch (Exception e)
        {
            Log.Warning("Dispatch", $"Reclaim failed: {e.Message}");
        }
    }

    private async Task StopCoreAsync()
    {
        if (_reclaim != null)
            await _reclaim.DisposeAsync();
        _reclaim = null;
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The IPv4 address of the first active interface with a gateway (the LAN address), else any non-loopback one.</summary>
    public static string? LanAddress()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => (Properties: n.GetIPProperties(), Interface: n))
                .OrderByDescending(n => n.Properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .SelectMany(n => n.Properties.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            return candidates.FirstOrDefault()?.Address.ToString();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }
}
