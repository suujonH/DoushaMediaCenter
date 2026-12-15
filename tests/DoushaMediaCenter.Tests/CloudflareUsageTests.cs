using System.Net;
using System.Text;
using DoushaMediaCenter.Cloudflare;
using DoushaMediaCenter.Settings;
using DoushaMediaCenter.Views.Settings;

namespace DoushaMediaCenter.Tests;

/// <summary>Free-plan usage against a stub GraphQL endpoint (never the real API).</summary>
public sealed class CloudflareUsageTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly CloudflareSettings _settings = new() { ApiToken = "token", AccountId = "acc1" };
    private readonly List<string> _requests = [];
    private Func<string, string> _answer = Answer;
    private DateTimeOffset _now = new(2026, 12, 15, 18, 30, 0, TimeSpan.FromHours(8));

    public void Dispose() => _db.Dispose();

    private sealed class Handler(CloudflareUsageTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://api.cloudflare.com/client/v4/graphql", request.RequestUri!.AbsoluteUri);
            var body = await request.Content!.ReadAsStringAsync(ct);
            test._requests.Add(body);
            return new(HttpStatusCode.OK) { Content = new StringContent(test._answer(body), Encoding.UTF8, "application/json") };
        }
    }

    private static string Account(string datasets) => $$$"""{"data":{"viewer":{"accounts":[{{{{datasets}}}}]}},"errors":null}""";

    private const string Denied =
        """{"data":null,"errors":[{"message":"not authorized for that account","extensions":{"code":"authz"}}]}""";

    private static string Answer(string body) => Account(
        body.Contains("workersInvocationsAdaptive") ? """
            "workersInvocationsAdaptive":[{"sum":{"requests":70}},{"sum":{"requests":30}}]
            """ :
        body.Contains("kvOperations") ? """
            "kvOperationsAdaptiveGroups":[{"sum":{"requests":5},"dimensions":{"actionType":"read"}},{"sum":{"requests":2},"dimensions":{"actionType":"write"}}],
            "kvStorageAdaptiveGroups":[
              {"max":{"byteCount":300},"dimensions":{"date":"2026-12-15","namespaceId":"n1"}},
              {"max":{"byteCount":50},"dimensions":{"date":"2026-12-15","namespaceId":"n2"}},
              {"max":{"byteCount":900},"dimensions":{"date":"2026-12-14","namespaceId":"n1"}}]
            """ :
        body.Contains("d1Analytics") ? """
            "d1AnalyticsAdaptiveGroups":[{"sum":{"rowsRead":1000,"rowsWritten":10}}],
            "d1StorageAdaptiveGroups":[]
            """ : """
            "r2OperationsAdaptiveGroups":[
              {"sum":{"requests":4},"dimensions":{"actionType":"PutObject"}},{"sum":{"requests":3},"dimensions":{"actionType":"UploadPart"}},
              {"sum":{"requests":9},"dimensions":{"actionType":"GetObject"}},{"sum":{"requests":99},"dimensions":{"actionType":"DeleteObject"}}],
            "r2StorageAdaptiveGroups":[{"max":{"payloadSize":2000000000,"metadataSize":5},"dimensions":{"datetime":"2026-12-15T10:00:00Z","bucketName":"b"}}]
            """);

    private JsonSettings<CloudflareUsageData> Store() => new(_db.App, "cloudflare-usage");

    private CloudflareUsageService Service() =>
        new(new CloudflareClient(new HttpClient(new Handler(this)), () => _settings.ApiToken), () => _settings, Store(), () => _now);

    private static double? Used(UsageSnapshot s, string product, string name) =>
        s.Items.Single(i => i.Product == product && i.Name.StartsWith(name, StringComparison.Ordinal)).Used;

    [Fact]
    public async Task Refresh_reads_every_product_and_stores_it()
    {
        await Service().RefreshAsync();

        var reloaded = new CloudflareUsageService(new CloudflareClient(new HttpClient(new Handler(this)), () => null), () => _settings, Store());
        var s = reloaded.Current!;
        Assert.Equal(_now, s.FetchedAt);
        Assert.Equal(12, s.Items.Count);
        Assert.Equal(100, Used(s, "Workers", "请求"));
        Assert.Equal(5, Used(s, "KV", "读取"));
        Assert.Equal(2, Used(s, "KV", "写入"));
        Assert.Equal(0, Used(s, "KV", "删除"));
        Assert.Equal(350, Used(s, "KV", "存储")); // newest sample of each namespace
        Assert.Equal(1000, Used(s, "D1", "读取"));
        Assert.Equal(0, Used(s, "D1", "存储"));
        Assert.Equal(7, Used(s, "R2", "A 类"));
        Assert.Equal(9, Used(s, "R2", "B 类")); // DeleteObject is free
        Assert.Equal(2_000_000_005, Used(s, "R2", "存储"));
        // Days and months are UTC.
        Assert.Contains("2026-12-15T00:00:00Z", _requests[0]);
        Assert.Contains("2026-12-01T00:00:00Z", _requests[3]);
    }

    [Fact]
    public async Task Missing_permission_keeps_the_stored_numbers()
    {
        var service = Service();
        await service.RefreshAsync();
        var before = service.Current!;
        _answer = _ => Denied;
        _now = _now.AddHours(1);

        await service.RefreshAsync();

        Assert.Contains("Account Analytics", service.Error);
        Assert.DoesNotContain("\n", service.Error);
        Assert.Equal(before, service.Current);
        Assert.False(service.Busy);
    }

    [Fact]
    public async Task One_failed_product_leaves_the_others()
    {
        _answer = body => body.Contains("d1Analytics") ? """{"data":null,"errors":[{"message":"boom"}]}""" : Answer(body);
        var service = Service();

        await service.RefreshAsync();

        Assert.Contains("boom", service.Error);
        Assert.Null(Used(service.Current!, "D1", "读取"));
        Assert.Equal(100, Used(service.Current!, "Workers", "请求"));
    }

    [Fact]
    public async Task Without_an_account_nothing_is_asked_and_another_account_hides_the_numbers()
    {
        var service = Service();
        await service.RefreshAsync();
        _settings.AccountId = "acc2";
        Assert.Null(service.Current);

        _settings.AccountId = null;
        _requests.Clear();
        await service.RefreshAsync();
        Assert.Empty(_requests);
    }

    [Fact]
    public void Numbers_are_formatted_with_their_limit()
    {
        Assert.Equal("1,234 / 100,000", CloudflareUsageView.Format(new("W", "n", 1234, 100_000)));
        Assert.Equal("1.5 GB / 10 GB", CloudflareUsageView.Format(new("R2", "n", 1.5e9, 10e9, true)));
        Assert.Equal("— / 1 GB", CloudflareUsageView.Format(new("KV", "n", null, 1e9, true)));
    }
}
