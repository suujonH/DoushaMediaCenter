using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Storages;

namespace DoushaMediaCenter.Cloudflare;

/// <summary>
/// Creates, updates and removes the media Worker in the user's Cloudflare account. Every created resource is recorded in
/// <see cref="CloudflareSettings.Worker"/> as soon as it exists, so a failed deployment can be resumed or cleaned up.
/// Secrets (API token, admin secret, storage keys) never appear in progress text, log lines or exception messages.
/// </summary>
public sealed partial class WorkerDeployer(CloudflareClient cf, JsonSettings<PipelineSettings> settings, StorageStore storages,
    Func<StorageRecord, StorageRecord> effective, HttpClient http)
{
    private const string NameError = "名称只能包含小写字母、数字和 -";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _debounce;

    /// <summary>How long RequestSecretSync waits for further requests before running.</summary>
    public TimeSpan SecretSyncDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Pause between health checks after deployment.</summary>
    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Total time the health check keeps trying.</summary>
    public TimeSpan HealthCheckTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Raised after the deployment record changed.</summary>
    public event Action? Changed;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,52}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex SubdomainPattern();

    public static string? ValidateName(string name) =>
        name != null && NamePattern().IsMatch(name) && !name.EndsWith('-') ? null : NameError;

    public Task<string?> CheckNameAsync(string name, CancellationToken ct) =>
        LockedAsync(() => CheckNameCoreAsync(name, ct), ct);

    public Task CreateAsync(string name, IProgress<string> progress, CancellationToken ct) =>
        LockedAsync(async () =>
        {
            var cfg = Require();
            if (await CheckNameCoreAsync(name, ct) is { } error)
                throw new InvalidOperationException(error);
            if (cfg.Worker != null)
                throw new InvalidOperationException("已经有 Worker，请先删除");
            cfg.Worker = new WorkerDeployment { Name = name, AdminSecret = RandomSecret() };
            Persist();
            await UpdateCoreAsync(progress, ct);
        }, ct);

    /// <summary>Fills in missing resources and uploads the script and secrets again.</summary>
    public Task UpdateAsync(IProgress<string> progress, CancellationToken ct) =>
        LockedAsync(() => UpdateCoreAsync(progress, ct), ct);

    public Task SetDomainAsync(CloudflareZone? zone, string? subdomain, IProgress<string> progress, CancellationToken ct) =>
        LockedAsync(async () =>
        {
            var cfg = Require();
            var worker = cfg.Worker ?? throw new InvalidOperationException("还没有 Worker");
            var sub = (subdomain ?? "").Trim().ToLowerInvariant();
            if (zone != null && sub.Length > 0 && !SubdomainPattern().IsMatch(sub))
                throw new InvalidOperationException("子域名格式不正确");

            if (!string.IsNullOrEmpty(worker.DomainId))
            {
                progress.Report("解除旧域名…");
                await cf.DetachDomainAsync(cfg.AccountId!, worker.DomainId, ct);
                worker.ZoneId = null;
                worker.ZoneName = null;
                worker.Hostname = null;
                worker.DomainId = null;
                Persist();
            }

            if (zone != null)
            {
                var hostname = sub.Length == 0 ? zone.Name : $"{sub}.{zone.Name}";
                progress.Report("绑定域名…");
                worker.DomainId = await cf.AttachDomainAsync(cfg.AccountId!, worker.Name, zone.Id, hostname, ct);
                worker.ZoneId = zone.Id;
                worker.ZoneName = zone.Name;
                worker.Hostname = hostname;
                progress.Report("证书签发可能需要几分钟");
            }

            Persist();
        }, ct);

    public Task DeleteAsync(IProgress<string> progress, CancellationToken ct) =>
        LockedAsync(async () =>
        {
            var cfg = Require();
            if (cfg.Worker is not { } worker)
                return;
            var account = cfg.AccountId!;
            var errors = new List<string>();

            async Task Step(string text, Func<Task> action, Action onSuccess)
            {
                progress.Report(text);
                try
                {
                    await action();
                    onSuccess();
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    errors.Add(e.Message);
                }
            }

            if (!string.IsNullOrEmpty(worker.DomainId))
                await Step("解除域名…", () => cf.DetachDomainAsync(account, worker.DomainId, ct), () =>
                {
                    worker.ZoneId = null;
                    worker.ZoneName = null;
                    worker.Hostname = null;
                    worker.DomainId = null;
                });
            await Step("删除脚本…", () => cf.DeleteScriptAsync(account, worker.Name, ct), () =>
            {
                worker.ScriptUploaded = false;
                worker.ScriptVersion = null;
                worker.VarsHash = null;
                worker.Complete = false;
                worker.SecretNames = [];
            });
            if (worker.D1Id != null)
                await Step("删除数据库…", () => cf.DeleteD1Async(account, worker.D1Id, ct), () => worker.D1Id = null);
            if (worker.KvId != null)
                await Step("删除网页存储…", () => cf.DeleteKvAsync(account, worker.KvId, ct), () => worker.KvId = null);

            if (errors.Count == 0)
            {
                cfg.Worker = null;
                Persist();
                return;
            }

            Persist();
            throw new InvalidOperationException("部分资源未能删除：" + string.Join("；", errors));
        }, ct);

    public async Task SyncSecretsAsync(CancellationToken ct)
    {
        // Nothing to do (and nothing to complain about) before a script exists.
        if (settings.Value.Cloudflare.Worker is not { ScriptUploaded: true })
            return;
        await LockedAsync(async () =>
        {
            await SyncVarsCoreAsync(ct);
            await SyncSecretsCoreAsync(ct);
        }, ct);
    }

    /// <summary>Schedules <see cref="SyncSecretsAsync"/> (secrets and variables) in the background after a short quiet period.</summary>
    public void RequestSecretSync()
    {
        CancellationToken token;
        lock (_debounceLock)
        {
            _debounce?.Cancel();
            _debounce?.Dispose();
            _debounce = new CancellationTokenSource();
            token = _debounce.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SecretSyncDelay, token);
                await SyncSecretsAsync(CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Log.Warning("Cloudflare", "Could not update Worker secrets: " + e.Message);
            }
        });
    }

    public Task<IReadOnlyList<CloudflareZone>> ZonesAsync(CancellationToken ct) =>
        LockedAsync(() => cf.ListZonesAsync(Require().AccountId!, ct), ct);

    private async Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task LockedAsync(Func<Task> action, CancellationToken ct) =>
        LockedAsync<bool>(async () =>
        {
            await action();
            return true;
        }, ct);

    private CloudflareSettings Require()
    {
        var cfg = settings.Value.Cloudflare;
        if (!cfg.Verified || cfg.AccountId == null)
            throw new InvalidOperationException("Cloudflare 未设置或缺少权限");
        return cfg;
    }

    private void Persist()
    {
        settings.Save();
        Changed?.Invoke();
    }

    private async Task<string?> CheckNameCoreAsync(string name, CancellationToken ct)
    {
        if (ValidateName(name) is { } error)
            return error;
        var cfg = Require();
        return await cf.ScriptExistsAsync(cfg.AccountId!, name, ct) ? "名称已被使用" : null;
    }

    private async Task UpdateCoreAsync(IProgress<string> progress, CancellationToken ct)
    {
        var cfg = Require();
        var worker = cfg.Worker ?? throw new InvalidOperationException("还没有 Worker");
        var account = cfg.AccountId!;
        if (string.IsNullOrEmpty(worker.AdminSecret))
        {
            worker.AdminSecret = RandomSecret();
            Persist();
        }

        if (worker.D1Id == null)
        {
            progress.Report("创建数据库…");
            worker.D1Id = await cf.CreateD1Async(account, $"{worker.Name}-db", ct);
            Persist();
        }

        progress.Report("上传 Worker 脚本…");
        await UploadAsync(worker, ct);

        progress.Report("写入密钥…");
        await cf.PutSecretAsync(account, worker.Name, "ADMIN_SECRET", worker.AdminSecret!, ct);
        await SyncSecretsCoreAsync(ct);

        if (string.IsNullOrEmpty(worker.WorkersDevUrl))
        {
            progress.Report("启用 workers.dev 地址…");
            var sub = await cf.GetWorkersSubdomainAsync(account, ct);
            if (sub != null)
            {
                await cf.EnableWorkersDevAsync(account, worker.Name, ct);
                worker.WorkersDevUrl = $"https://{worker.Name}.{sub}.workers.dev";
            }
        }

        worker.DeployedAt = DateTimeOffset.UtcNow;
        worker.Complete = true;
        Persist();

        progress.Report("检查 Worker 是否可访问…");
        await HealthCheckAsync(worker.Url, progress, ct);
    }

    private async Task HealthCheckAsync(string? url, IProgress<string> progress, CancellationToken ct)
    {
        if (url == null)
        {
            progress.Report("Worker 已部署，但还没有可用的访问地址");
            return;
        }

        var deadline = DateTime.UtcNow + HealthCheckTimeout;
        string lastError;
        while (true)
        {
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(10));
                using var response = await http.GetAsync($"{url}/health", attempt.Token);
                if (response.IsSuccessStatusCode)
                {
                    progress.Report("Worker 可以访问");
                    return;
                }

                lastError = $"HTTP {(int)response.StatusCode}";
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException)
            {
                lastError = e.Message;
            }

            if (DateTime.UtcNow + HealthCheckInterval > deadline)
                break;
            await Task.Delay(HealthCheckInterval, ct);
        }

        progress.Report($"Worker 已部署，但暂时无法访问：{lastError}");
    }

    /// <summary>The storages the Worker serves, with R2 values filled in.</summary>
    private List<StorageRecord> WorkerStorages()
    {
        var cfg = Require();
        var list = new List<StorageRecord>();
        foreach (var storage in storages.List())
        {
            if (!storage.IsObject || storage.AccessMode != AccessMode.Worker)
                continue;
            if (storage.Kind == StorageKind.R2 && !cfg.R2Ready)
            {
                Log.Warning("Cloudflare", $"Skipped storage {storage.Id} for the Worker: Cloudflare R2 is not set up");
                continue;
            }

            try
            {
                list.Add(effective(storage));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Warning("Cloudflare", $"Skipped storage {storage.Id} for the Worker: {e.Message}");
            }
        }

        return list;
    }

    /// <summary>The server the Worker asks about unknown tickets; empty when not set.</summary>
    private string OriginUrl(WorkerDeployment worker)
    {
        var text = settings.Value.Publish.BackendUrl?.Trim().TrimEnd('/');
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            return "";
        // The former backend was the Worker itself: its own address is not a server to ask.
        var own = new[] { worker.Url, worker.WorkersDevUrl }
            .Any(u => Uri.TryCreate(u, UriKind.Absolute, out var mine) && string.Equals(mine.Host, url.Host, StringComparison.OrdinalIgnoreCase));
        return own ? "" : text!;
    }

    private (string Origin, string Storages, string Hash) Vars(WorkerDeployment worker)
    {
        var origin = OriginUrl(worker);
        var list = JsonSerializer.Serialize(WorkerStorages().Select(s => new
        {
            id = s.Id,
            bucket = s.Bucket,
            endpoint = s.Endpoint,
            region = s.Region,
            useHttp = s.UseHttp,
            forcePathStyle = s.ForcePathStyle,
            cacheControl = s.CacheControl,
        }));
        return (origin, list, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(origin + "\n" + list))));
    }

    private async Task UploadAsync(WorkerDeployment worker, CancellationToken ct)
    {
        var vars = Vars(worker);
        await cf.UploadScriptAsync(Require().AccountId!, worker.Name, WorkerBundle.Module, WorkerBundle.CompatibilityDate,
        [
            new WorkerBinding("d1", "DB", Id: worker.D1Id),
            new WorkerBinding("plain", "ORIGIN_URL", Text: vars.Origin),
            new WorkerBinding("plain", "STORAGES", Text: vars.Storages),
        ], ct);
        worker.ScriptUploaded = true;
        worker.ScriptVersion = WorkerBundle.Version;
        worker.VarsHash = vars.Hash;
        Persist();
    }

    /// <summary>Variables travel with the script, so a change uploads it again. A former backend is only replaced by 更新.</summary>
    private async Task SyncVarsCoreAsync(CancellationToken ct)
    {
        if (settings.Value.Cloudflare.Worker is { ScriptUploaded: true, ScriptVersion: not null, D1Id: not null } worker
            && Vars(worker).Hash != worker.VarsHash)
            await UploadAsync(worker, ct);
    }

    private async Task SyncSecretsCoreAsync(CancellationToken ct)
    {
        var cfg = Require();
        if (cfg.Worker is not { ScriptUploaded: true } worker)
            return;
        var account = cfg.AccountId!;
        var names = new List<string>();
        foreach (var record in WorkerStorages())
        {
            var name = "STORAGE_" + record.Id.Replace("-", "").ToUpperInvariant();
            var value = JsonSerializer.Serialize(new
            {
                accessKeyId = record.AccessKeyId,
                secretAccessKey = record.SecretAccessKey,
                sessionToken = record.SessionToken,
            });
            await cf.PutSecretAsync(account, worker.Name, name, value, ct);
            names.Add(name);
        }

        foreach (var old in worker.SecretNames.Where(n => !names.Contains(n)))
            await cf.DeleteSecretAsync(account, worker.Name, old, ct);
        worker.SecretNames = names;
        Persist();
    }

    private static string RandomSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
