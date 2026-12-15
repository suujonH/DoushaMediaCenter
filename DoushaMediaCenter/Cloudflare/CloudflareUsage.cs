using System.Text.Json;
using DoushaMediaCenter.Logging;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Cloudflare;

/// <summary>One free-plan limit and how much of it is used. Used is null when that product could not be read.</summary>
public sealed record UsageItem(string Product, string Name, double? Used, double Limit, bool Bytes = false);

public sealed record UsageSnapshot(string AccountId, DateTimeOffset FetchedAt, IReadOnlyList<UsageItem> Items);

/// <summary>The last fetched usage, stored in app.db (Setting "cloudflare-usage").</summary>
public sealed class CloudflareUsageData
{
    public UsageSnapshot? Snapshot { get; set; }
}

/// <summary>Free-plan usage of the connected account: fetched at start and every 30 minutes through the GraphQL Analytics API.</summary>
public sealed class CloudflareUsageService(CloudflareClient client, Func<CloudflareSettings> settings, JsonSettings<CloudflareUsageData> store,
    Func<DateTimeOffset>? clock = null) : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    // R2 pricing: operations that are in neither class (DeleteObject, ...) are free.
    private static readonly HashSet<string> ClassA = new(StringComparer.OrdinalIgnoreCase)
    {
        "ListBuckets", "PutBucket", "ListObjects", "PutObject", "CopyObject", "CompleteMultipartUpload", "CreateMultipartUpload",
        "LifecycleStorageTierTransition", "ListMultipartUploads", "UploadPart", "UploadPartCopy", "ListParts", "PutBucketEncryption",
        "PutBucketCors", "PutBucketLifecycleConfiguration",
    };
    private static readonly HashSet<string> ClassB = new(StringComparer.OrdinalIgnoreCase)
    {
        "HeadBucket", "HeadObject", "GetObject", "UsageSummary", "GetBucketEncryption", "GetBucketLocation", "GetBucketCors",
        "GetBucketLifecycleConfiguration",
    };

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Timer? _timer;

    /// <summary>Raised (on any thread) when the numbers, the error or the busy state changed.</summary>
    public event Action? Changed;

    public bool Busy { get; private set; }

    public string? Error { get; private set; }

    /// <summary>The stored numbers; null when there are none for the connected account.</summary>
    public UsageSnapshot? Current => store.Value.Snapshot is { } s && s.AccountId == settings().AccountId ? s : null;

    public void Start() => _timer ??= new Timer(_ => _ = RefreshAsync(), null, TimeSpan.Zero, Interval);

    public void Dispose() => _timer?.Dispose();

    /// <summary>Never throws. Does nothing while a refresh runs or no account is connected.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var account = settings().AccountId;
        if (account == null || string.IsNullOrEmpty(settings().ApiToken) || !_gate.Wait(0, CancellationToken.None))
            return;
        try
        {
            Busy = true;
            Changed?.Invoke();
            var now = _clock().ToUniversalTime();
            var items = new List<UsageItem>();
            var errors = new List<string>();
            foreach (var (limits, read) in Products(account, now))
            {
                try
                {
                    var used = await read(ct);
                    items.AddRange(limits.Select((l, i) => l with { Used = used[i] }));
                }
                catch (Exception e)
                {
                    items.AddRange(limits);
                    errors.Add(e.Message);
                }
            }
            if (settings().AccountId != account)
                return;
            Error = errors.Count > 0 ? string.Join("\n", errors.Distinct()) : null;
            if (Error != null)
                Log.Warning("Cloudflare", $"免费额度未能获取：{Error}");
            // A complete failure keeps the previous numbers and their time.
            if (items.Any(i => i.Used != null))
            {
                store.Value.Snapshot = new UsageSnapshot(account, now, items);
                store.Save();
            }
        }
        catch (Exception e)
        {
            Error = e.Message;
            Log.Warning("Cloudflare", $"免费额度未能保存：{e.Message}");
        }
        finally
        {
            Busy = false;
            _gate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>Limits of the free plan (developers.cloudflare.com/workers/platform/pricing, /r2/pricing) with their readers, in the same order.</summary>
    private IEnumerable<(UsageItem[] Limits, Func<CancellationToken, Task<double[]>> Read)> Products(string account, DateTimeOffset now)
    {
        // Daily limits reset at 00:00 UTC; storage is sampled, so the newest sample may be from yesterday.
        var today = now.ToString("yyyy-MM-dd");
        var yesterday = now.AddDays(-1).ToString("yyyy-MM-dd");
        var dayStart = today + "T00:00:00Z";
        var monthStart = now.ToString("yyyy-MM") + "-01T00:00:00Z";
        var end = now.ToString("yyyy-MM-ddTHH:mm:ssZ");

        yield return ([new("Workers", "请求（每天）", null, 100_000)], async ct =>
        {
            var a = await client.QueryAccountAsync(account,
                $$"""workersInvocationsAdaptive(limit: 10000, filter: {datetime_geq: "{{dayStart}}", datetime_leq: "{{end}}"}) { sum { requests } }""", ct);
            return [Rows(a, "workersInvocationsAdaptive").Sum(r => Number(r, "sum", "requests"))];
        });

        yield return (
            [
                new("KV", "读取（每天）", null, 100_000), new("KV", "写入（每天）", null, 1_000), new("KV", "删除（每天）", null, 1_000),
                new("KV", "列出（每天）", null, 1_000), new("KV", "存储", null, 1e9, true),
            ], async ct =>
            {
                var a = await client.QueryAccountAsync(account,
                    $$"""
                    kvOperationsAdaptiveGroups(limit: 10000, filter: {date_geq: "{{today}}", date_leq: "{{today}}"}) { sum { requests } dimensions { actionType } }
                    kvStorageAdaptiveGroups(limit: 10000, filter: {date_geq: "{{yesterday}}", date_leq: "{{today}}"}, orderBy: [date_DESC]) { max { byteCount } dimensions { date namespaceId } }
                    """, ct);
                var ops = Rows(a, "kvOperationsAdaptiveGroups").ToList();
                double Op(string type) => ops.Where(r => Dimension(r, "actionType") == type).Sum(r => Number(r, "sum", "requests"));
                return [Op("read"), Op("write"), Op("delete"), Op("list"), Newest(a, "kvStorageAdaptiveGroups", "namespaceId", "byteCount")];
            });

        yield return (
            [
                new("D1", "读取行数（每天）", null, 5_000_000), new("D1", "写入行数（每天）", null, 100_000), new("D1", "存储", null, 5e9, true),
            ], async ct =>
            {
                var a = await client.QueryAccountAsync(account,
                    $$"""
                    d1AnalyticsAdaptiveGroups(limit: 10000, filter: {date_geq: "{{today}}", date_leq: "{{today}}"}) { sum { rowsRead rowsWritten } }
                    d1StorageAdaptiveGroups(limit: 10000, filter: {date_geq: "{{yesterday}}", date_leq: "{{today}}"}, orderBy: [date_DESC]) { max { databaseSizeBytes } dimensions { date databaseId } }
                    """, ct);
                var rows = Rows(a, "d1AnalyticsAdaptiveGroups").ToList();
                return [rows.Sum(r => Number(r, "sum", "rowsRead")), rows.Sum(r => Number(r, "sum", "rowsWritten")),
                    Newest(a, "d1StorageAdaptiveGroups", "databaseId", "databaseSizeBytes")];
            });

        yield return (
            [
                new("R2", "A 类操作（每月）", null, 1_000_000), new("R2", "B 类操作（每月）", null, 10_000_000), new("R2", "存储", null, 10e9, true),
            ], async ct =>
            {
                var a = await client.QueryAccountAsync(account,
                    $$"""
                    r2OperationsAdaptiveGroups(limit: 10000, filter: {datetime_geq: "{{monthStart}}", datetime_leq: "{{end}}"}) { sum { requests } dimensions { actionType } }
                    r2StorageAdaptiveGroups(limit: 10000, filter: {datetime_geq: "{{yesterday}}T00:00:00Z", datetime_leq: "{{end}}"}, orderBy: [datetime_DESC]) { max { payloadSize metadataSize } dimensions { datetime bucketName } }
                    """, ct);
                var ops = Rows(a, "r2OperationsAdaptiveGroups").ToList();
                double Op(HashSet<string> set) => ops.Where(r => set.Contains(Dimension(r, "actionType") ?? "")).Sum(r => Number(r, "sum", "requests"));
                return [Op(ClassA), Op(ClassB), Newest(a, "r2StorageAdaptiveGroups", "bucketName", "payloadSize", "metadataSize")];
            });
    }

    private static IEnumerable<JsonElement> Rows(JsonElement account, string dataset) =>
        account.TryGetProperty(dataset, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray() : throw new InvalidOperationException($"Cloudflare 没有返回 {dataset}");

    /// <summary>Rows are newest first: the first sample of each id, added up.</summary>
    private static double Newest(JsonElement account, string dataset, string id, params string[] fields) =>
        Rows(account, dataset).DistinctBy(r => Dimension(r, id)).Sum(r => fields.Sum(f => Number(r, "max", f)));

    private static string? Dimension(JsonElement row, string name) =>
        row.TryGetProperty("dimensions", out var d) && d.TryGetProperty(name, out var v) ? v.GetString() : null;

    private static double Number(JsonElement row, string group, string name) =>
        row.TryGetProperty(group, out var g) && g.ValueKind == JsonValueKind.Object && g.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
