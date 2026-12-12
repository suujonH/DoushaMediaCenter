using System.Text.Json.Serialization;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Cloudflare;

/// <summary>Cloudflare account access, stored in pipeline.json. The API token is DPAPI-protected.</summary>
public sealed class CloudflareSettings
{
    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? ApiToken { get; set; }

    /// <summary>Token id from the last test; doubles as the R2 S3 access key id.</summary>
    public string? TokenId { get; set; }

    public string? AccountId { get; set; }

    public string? AccountName { get; set; }

    /// <summary>The last test found every permission.</summary>
    public bool Verified { get; set; }

    /// <summary>Permissions the last test found missing.</summary>
    public List<string> Missing { get; set; } = [];

    [JsonIgnore]
    public bool R2Ready => Verified && AccountId != null && TokenId != null && !string.IsNullOrEmpty(ApiToken);
}
