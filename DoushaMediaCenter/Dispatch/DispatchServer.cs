using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Dispatch;

/// <summary>Hands sources out through the distribution bucket and outputs into the media bucket, as set in settings.</summary>
public sealed class S3DispatchStorage(JsonSettings<PipelineSettings> settings, TranscodeService transcode) : IDispatchStorage
{
    private StorageSettings Storage => settings.Value.Storage;

    public string? Unavailable =>
        !Storage.Distribution.IsConfigured ? "S3 分发桶未设置" : !Storage.Media.IsConfigured ? "S3 媒体桶未设置" : null;

    public string PresignSource(string sha256, TimeSpan lifetime)
    {
        using var s3 = new S3Storage(Storage.Distribution);
        return s3.PresignGet(S3Storage.SourceKey(sha256), lifetime);
    }

    public JobOutput OutputFor(string sha256)
    {
        var media = Storage.Media;
        return new JobOutput(string.IsNullOrWhiteSpace(media.Endpoint) ? null : media.Endpoint.Trim(), media.Region, media.Bucket!,
            media.AccessKeyId!, media.SecretAccessKey!, null, S3Storage.MediaPrefix(sha256), media.ForcePathStyle);
    }

    public Task DeleteSourceAsync(string sha256) => transcode.DeleteSourceAsync(sha256);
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
            service.ReclaimStale();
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
