using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using DoushaMediaCenter.Storages;
using S3Location = DoushaMediaCenter.Settings.S3Location;

namespace DoushaMediaCenter.Transcode;

/// <summary>Legacy surface used by the transcode list while it still works with the old settings; replaced by <see cref="IStorageClient"/>.</summary>
public interface ISourceBucket : IDisposable
{
    /// <summary>The object's size, or null if it does not exist.</summary>
    Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken);

    Task UploadAsync(string path, string key, Action<long, long> progress, CancellationToken cancellationToken);

    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>One S3-compatible bucket. Credentials come from the storage record and are never logged.</summary>
public sealed class S3Storage : IStorageClient, ISourceBucket
{
    private const long PartSize = 64L << 20;
    private const long CopyLimit = 5L << 30;
    private const long CopyPartSize = 512L << 20;

    private readonly AmazonS3Client _client;
    private readonly StorageRecord _record;
    // R2 implements neither streaming SigV4 nor the SDK's default upload checksums (501 NotImplemented);
    // uploads then go unsigned, which the SDK only allows over HTTPS.
    private readonly bool _plainUploads;

    public S3Storage(StorageRecord record) : this(record, null)
    {
    }

    internal S3Storage(StorageRecord record, HttpClientFactory? httpClients)
    {
        if (string.IsNullOrWhiteSpace(record.Bucket) || string.IsNullOrWhiteSpace(record.AccessKeyId) || string.IsNullOrEmpty(record.SecretAccessKey))
            throw new InvalidOperationException("S3 存储桶未设置（桶名、Access Key）");
        _record = record;
        var config = new AmazonS3Config { ForcePathStyle = record.ForcePathStyle };
        if (!string.IsNullOrWhiteSpace(record.Endpoint))
        {
            config.ServiceURL = record.ServiceUrl;
            config.AuthenticationRegion = record.EffectiveRegion;
            config.UseHttp = record.UseHttp;
        }
        else
        {
            // No endpoint = AWS itself.
            config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(record.EffectiveRegion);
        }
        if (record.SkipTlsVerify)
            config.HttpClientFactory = new InsecureTlsHttpClientFactory();
        if (httpClients != null)
            config.HttpClientFactory = httpClients;
        _plainUploads = !record.UseHttp
            && record.Endpoint?.Split('/', ':')[0].EndsWith(".r2.cloudflarestorage.com", StringComparison.OrdinalIgnoreCase) == true;
        if (_plainUploads)
        {
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }
        AWSCredentials credentials = string.IsNullOrEmpty(record.SessionToken)
            ? new BasicAWSCredentials(record.AccessKeyId, record.SecretAccessKey)
            : new SessionAWSCredentials(record.AccessKeyId, record.SecretAccessKey, record.SessionToken);
        _client = new AmazonS3Client(credentials, config);
    }

    /// <summary>Compatibility constructor for callers that still hold the old settings object.</summary>
    [Obsolete("Use S3Storage(StorageRecord); callers move to the storage table in items 17/18.")]
    public S3Storage(S3Location location) : this(FromLocation(location))
    {
    }

    private string Bucket => _record.Bucket!;

    [Obsolete("Use StorageKeys.Source")]
    public static string SourceKey(string sha256) => StorageKeys.Source(sha256);

    [Obsolete("Use StorageKeys.LegacyMediaPrefix or StorageKeys.OutputPrefix")]
    public static string MediaPrefix(string sha256) => StorageKeys.LegacyMediaPrefix(sha256);

    private static StorageRecord FromLocation(S3Location location)
    {
        var endpoint = location.Endpoint?.Trim();
        var http = endpoint?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true;
        if (!string.IsNullOrEmpty(endpoint))
            endpoint = endpoint.Replace("https://", "", StringComparison.OrdinalIgnoreCase).Replace("http://", "", StringComparison.OrdinalIgnoreCase).TrimEnd('/');
        return StorageRecord.New(StorageKind.S3) with
        {
            Bucket = location.Bucket,
            Endpoint = string.IsNullOrEmpty(endpoint) ? null : endpoint,
            Region = location.Region,
            UseHttp = http,
            ForcePathStyle = location.ForcePathStyle,
            AccessKeyId = location.AccessKeyId,
            SecretAccessKey = location.SecretAccessKey,
        };
    }

    public async Task<long?> GetSizeAsync(string key, CancellationToken ct)
    {
        try
        {
            var metadata = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = Bucket, Key = key }, ct);
            return Convert.ToInt64(metadata.ContentLength);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Uploads a file (multipart for large files), reporting bytes sent; the sha256 is not used.</summary>
    public Task PutFileAsync(string path, string key, string sha256, Action<long, long, string> progress, CancellationToken ct) =>
        PutFileWithTypeAsync(path, key, "application/octet-stream", progress, ct);

    /// <summary>Like <see cref="PutFileAsync"/> but with the given Content-Type.</summary>
    public async Task PutFileWithTypeAsync(string path, string key, string contentType, Action<long, long, string> progress, CancellationToken ct)
    {
        using var transfer = new TransferUtility(_client);
        var request = new TransferUtilityUploadRequest
        {
            BucketName = Bucket,
            Key = key,
            FilePath = path,
            PartSize = PartSize,
            ContentType = contentType,
            DisablePayloadSigning = _plainUploads,
            DisableDefaultChecksumValidation = _plainUploads,
        };
        // The SDK raises this as it reads each chunk to send; blocking here paces all parts together.
        long counted = 0;
        var started = DateTime.UtcNow;
        request.UploadProgressEvent += (_, e) =>
        {
            Throttle.Upload.Wait(e.TransferredBytes - Interlocked.Exchange(ref counted, e.TransferredBytes), ct);
            var seconds = Math.Max(0.001, (DateTime.UtcNow - started).TotalSeconds);
            var speed = (long)(e.TransferredBytes / seconds);
            progress(e.TransferredBytes, e.TotalBytes, $"{Size(e.TransferredBytes)} / {Size(e.TotalBytes)} · {Size(speed)}/s");
        };
        await transfer.UploadAsync(request, ct);
    }

    public async Task GetFileAsync(string key, string path, Action<long, long> progress, CancellationToken ct)
    {
        var part = path + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using (var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = key }, ct))
            {
                var total = response.ContentLength;
                await using var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
                var buffer = new byte[1 << 20];
                long done = 0;
                int read;
                while ((read = await response.ResponseStream.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    progress(done, total);
                }
            }
            File.Move(part, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(part); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Copies the object (multipart copy above 5 GiB), then deletes the source.</summary>
    public async Task MoveAsync(string fromKey, string toKey, CancellationToken ct)
    {
        var size = await GetSizeAsync(fromKey, ct) ?? throw new FileNotFoundException("存储中没有这个对象", fromKey);
        if (size <= CopyLimit)
        {
            await _client.CopyObjectAsync(new CopyObjectRequest
            {
                SourceBucket = Bucket,
                SourceKey = fromKey,
                DestinationBucket = Bucket,
                DestinationKey = toKey,
            }, ct);
        }
        else
        {
            var upload = await _client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = Bucket, Key = toKey }, ct);
            try
            {
                var parts = new List<PartETag>();
                var number = 1;
                for (long offset = 0; offset < size; offset += CopyPartSize, number++)
                {
                    var last = Math.Min(offset + CopyPartSize, size) - 1;
                    var copied = await _client.CopyPartAsync(new CopyPartRequest
                    {
                        SourceBucket = Bucket,
                        SourceKey = fromKey,
                        DestinationBucket = Bucket,
                        DestinationKey = toKey,
                        UploadId = upload.UploadId,
                        PartNumber = number,
                        FirstByte = offset,
                        LastByte = last,
                    }, ct);
                    parts.Add(new PartETag(number, copied.ETag));
                }
                await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = toKey,
                    UploadId = upload.UploadId,
                    PartETags = parts,
                }, ct);
            }
            catch
            {
                try { await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = Bucket, Key = toKey, UploadId = upload.UploadId }, CancellationToken.None); }
                catch (AmazonServiceException) { }
                throw;
            }
        }
        // Only after the copy succeeded.
        await DeleteAsync(fromKey, ct);
    }

    private PutObjectRequest Plain(PutObjectRequest request)
    {
        request.DisablePayloadSigning = _plainUploads;
        request.DisableDefaultChecksumValidation = _plainUploads;
        return request;
    }

    public async Task PutBytesAsync(string key, byte[] data, string contentType, string? cacheControl, CancellationToken ct)
    {
        var request = Plain(new PutObjectRequest { BucketName = Bucket, Key = key, InputStream = new MemoryStream(data), ContentType = contentType });
        if (!string.IsNullOrEmpty(cacheControl))
            request.Headers.CacheControl = cacheControl;
        await _client.PutObjectAsync(request, ct);
    }

    public async Task DeleteAsync(string key, CancellationToken ct) =>
        await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = key }, ct);

    public async Task DeletePrefixAsync(string prefix, CancellationToken ct)
    {
        string? token = null;
        do
        {
            var page = await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, Prefix = prefix, ContinuationToken = token }, ct);
            var objects = page.S3Objects ?? [];
            // A page holds at most 1000 keys, which is also the DeleteObjects limit.
            if (objects.Count > 0)
            {
                await _client.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = Bucket,
                    Objects = objects.Select(o => new KeyVersion { Key = o.Key }).ToList(),
                    Quiet = true,
                }, ct);
            }
            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        } while (token != null);
    }

    public async Task<bool> IsEmptyAsync(CancellationToken ct)
    {
        var page = await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, MaxKeys = 1 }, ct);
        return (page.S3Objects?.Count ?? 0) == 0;
    }

    public string? LocalPathOf(string key) => null;

    public string PresignGet(string key, TimeSpan lifetime) => _client.GetPreSignedURL(new GetPreSignedUrlRequest
    {
        BucketName = Bucket,
        Key = key,
        Verb = HttpVerb.GET,
        Expires = DateTime.UtcNow + lifetime,
        Protocol = _record.UseHttp ? Protocol.HTTP : Protocol.HTTPS,
    });

    /// <summary>Checks that the bucket can be listed and written with these credentials; returns an error text or null.</summary>
    public async Task<string?> TestAsync(CancellationToken ct)
    {
        try
        {
            await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, MaxKeys = 1 }, ct);
            var key = ".dmc-write-test-" + Guid.NewGuid().ToString("N");
            await _client.PutObjectAsync(Plain(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = "test" }), ct);
            await DeleteAsync(key, ct);
            return null;
        }
        catch (AmazonServiceException e)
        {
            return $"{(int)e.StatusCode} {e.ErrorCode}: {e.Message}";
        }
        catch (Exception e) when (e is HttpRequestException or AmazonClientException or TaskCanceledException)
        {
            return e.Message;
        }
    }

    // ISourceBucket forwarders.
    Task ISourceBucket.UploadAsync(string path, string key, Action<long, long> progress, CancellationToken cancellationToken) =>
        PutFileAsync(path, key, "", (done, total, _) => progress(done, total), cancellationToken);

    public void Dispose() => _client.Dispose();

    private static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }

    /// <summary>For self-hosted endpoints with self-signed certificates (the storage's "skip TLS verify" option).</summary>
    private sealed class InsecureTlsHttpClientFactory : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) =>
            new(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });

        // Without this the SDK would share a cached client with verified storages.
        public override string GetConfigUniqueString(IClientConfig clientConfig) => "skip-tls-verify";
    }
}
