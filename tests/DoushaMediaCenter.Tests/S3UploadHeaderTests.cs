using System.Net;
using System.Text;
using Amazon.Runtime;
using DoushaMediaCenter.Storages;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Tests;

/// <summary>What the SDK really sends, captured by a handler (no network): R2 answers 501 to streaming signatures and checksum trailers.</summary>
public sealed class S3UploadHeaderTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public List<(string Method, string Query, Dictionary<string, string> Headers)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content != null)
                await request.Content.CopyToAsync(Stream.Null, ct);
            var headers = request.Headers.Concat(request.Content?.Headers.AsEnumerable() ?? [])
                .ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
            var query = request.RequestUri!.Query;
            lock (Requests)
                Requests.Add((request.Method.Method, query, headers));
            var body = request.Method == HttpMethod.Post && query.Contains("uploads")
                ? "<InitiateMultipartUploadResult><Bucket>b</Bucket><Key>k</Key><UploadId>u1</UploadId></InitiateMultipartUploadResult>"
                : request.Method == HttpMethod.Post
                    ? "<CompleteMultipartUploadResult><Bucket>b</Bucket><Key>k</Key><ETag>\"e\"</ETag></CompleteMultipartUploadResult>"
                    : request.Method == HttpMethod.Get
                        ? "<ListBucketResult><Name>b</Name><KeyCount>0</KeyCount><IsTruncated>false</IsTruncated></ListBucketResult>" : "";
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/xml"), RequestMessage = request };
            response.Headers.TryAddWithoutValidation("ETag", "\"e\"");
            return response;
        }
    }

    private sealed class Factory(Capture capture) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(capture, disposeHandler: false);
        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
    }

    private static S3Storage Storage(Capture capture, string endpoint) => new(StorageRecord.New(StorageKind.S3) with
    {
        Bucket = "b", Endpoint = endpoint, Region = "auto", ForcePathStyle = true, AccessKeyId = "id", SecretAccessKey = "secret",
    }, new Factory(capture));

    [Fact]
    public async Task R2_uploads_use_no_streaming_signature_or_checksum()
    {
        var capture = new Capture();
        using var storage = Storage(capture, "acc.r2.cloudflarestorage.com");
        var file = Path.GetTempFileName();
        try
        {
            Assert.Null(await storage.TestAsync(CancellationToken.None));
            await storage.PutBytesAsync("k", [1, 2, 3], "image/png", null, CancellationToken.None);
            // Two parts of the 64 MiB part size.
            await using (var stream = File.OpenWrite(file))
                stream.SetLength(70L << 20);
            await storage.PutFileAsync(file, "k", "", (_, _, _) => { }, CancellationToken.None);
        }
        finally
        {
            File.Delete(file);
        }
        Assert.Equal(4, capture.Requests.Count(r => r.Method == "PUT"));
        Assert.Equal(2, capture.Requests.Count(r => r.Query.Contains("partNumber")));
        Assert.All(capture.Requests, r =>
        {
            Assert.DoesNotContain("STREAMING", r.Headers.GetValueOrDefault("x-amz-content-sha256", ""));
            Assert.DoesNotContain("x-amz-trailer", r.Headers.Keys);
            Assert.DoesNotContain(r.Headers.Keys, k => k.StartsWith("x-amz-checksum"));
        });
    }

    [Fact]
    public async Task Other_endpoints_keep_the_sdk_defaults()
    {
        var capture = new Capture();
        using var storage = Storage(capture, "s3.example.com");
        Assert.Null(await storage.TestAsync(CancellationToken.None));
        Assert.StartsWith("STREAMING", capture.Requests.Single(r => r.Method == "PUT").Headers["x-amz-content-sha256"]);
    }
}
