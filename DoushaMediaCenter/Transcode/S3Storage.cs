using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using S3Location = DoushaMediaCenter.Settings.S3Location;

namespace DoushaMediaCenter.Transcode;

/// <summary>What the transcode list needs from the distribution bucket; replaceable in tests.</summary>
public interface ISourceBucket : IDisposable
{
    /// <summary>The object's size, or null if it does not exist.</summary>
    Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken);

    Task UploadAsync(string path, string key, Action<long, long> progress, CancellationToken cancellationToken);

    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>One configured S3 bucket (distribution or media). Credentials come from settings and are never logged.</summary>
public sealed class S3Storage : ISourceBucket
{
    private const long PartSize = 64L << 20;

    private readonly AmazonS3Client _client;

    public S3Storage(S3Location location)
    {
        if (!location.IsConfigured)
            throw new InvalidOperationException("S3 存储桶未设置（桶名、Access Key）");
        Location = location;
        var config = new AmazonS3Config { ForcePathStyle = location.ForcePathStyle };
        if (!string.IsNullOrWhiteSpace(location.Endpoint))
        {
            config.ServiceURL = location.Endpoint.Trim();
            config.AuthenticationRegion = location.Region;
            config.UseHttp = location.Endpoint.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(location.Region);
        }
        _client = new AmazonS3Client(new BasicAWSCredentials(location.AccessKeyId, location.SecretAccessKey), config);
    }

    public S3Location Location { get; }

    private string Bucket => Location.Bucket!;

    public static string SourceKey(string sha256) => "source/" + sha256;

    public static string MediaPrefix(string sha256) => $"media/{sha256}/";

    /// <summary>The object's size, or null if it does not exist.</summary>
    public async Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = Bucket, Key = key }, cancellationToken);
            return Convert.ToInt64(metadata.ContentLength);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Uploads a file (multipart for large files), reporting bytes sent.</summary>
    public async Task UploadAsync(string path, string key, Action<long, long> progress, CancellationToken cancellationToken)
    {
        using var transfer = new TransferUtility(_client);
        var request = new TransferUtilityUploadRequest
        {
            BucketName = Bucket,
            Key = key,
            FilePath = path,
            PartSize = PartSize,
            ContentType = "application/octet-stream",
        };
        // The SDK raises this as it reads each chunk to send; blocking here paces all parts together.
        long counted = 0;
        request.UploadProgressEvent += (_, e) =>
        {
            Throttle.Upload.Wait(e.TransferredBytes - Interlocked.Exchange(ref counted, e.TransferredBytes), cancellationToken);
            progress(e.TransferredBytes, e.TotalBytes);
        };
        await transfer.UploadAsync(request, cancellationToken);
    }

    public string PresignGet(string key, TimeSpan lifetime) => _client.GetPreSignedURL(new GetPreSignedUrlRequest
    {
        BucketName = Bucket,
        Key = key,
        Verb = HttpVerb.GET,
        Expires = DateTime.UtcNow + lifetime,
        Protocol = Location.Endpoint?.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true ? Protocol.HTTP : Protocol.HTTPS,
    });

    public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
        _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = key }, cancellationToken);

    /// <summary>Checks that the bucket can be reached with these credentials; returns an error text or null.</summary>
    public async Task<string?> TestAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, MaxKeys = 1 }, cancellationToken);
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

    public void Dispose() => _client.Dispose();
}
