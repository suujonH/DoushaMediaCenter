using System.Text.Json.Serialization;
using DoushaMediaCenter.Settings;

namespace DoushaMediaCenter.Cloudflare;

/// <summary>What the Worker deployment created in the account, so a failed deployment can resume and removal can clean up.</summary>
public sealed class WorkerDeployment
{
    public string Name { get; set; } = "";
    public string? D1Id { get; set; }
    public string? KvId { get; set; }
    public bool ScriptUploaded { get; set; }
    public string? WorkersDevUrl { get; set; }
    public string? ZoneId { get; set; }
    public string? ZoneName { get; set; }
    public string? Hostname { get; set; }
    public string? DomainId { get; set; }

    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? AdminSecret { get; set; }

    public string? BackendVersion { get; set; }
    public string? WebVersion { get; set; }
    public List<string> SecretNames { get; set; } = [];
    public bool Complete { get; set; }
    public DateTimeOffset? DeployedAt { get; set; }

    [JsonIgnore]
    public string? Url => Hostname != null ? "https://" + Hostname : WorkersDevUrl;
}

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

    /// <summary>The deployed Worker backend; null until the first deployment.</summary>
    public WorkerDeployment? Worker { get; set; }

    public string BackendRepo { get; set; } = "suujonH/DoushaMediaBackend";

    public string WebRepo { get; set; } = "suujonH/DoushaMediaWeb";

    /// <summary>Local bundle folder (worker/worker.js, worker/manifest.json, web/**); when set nothing is downloaded.</summary>
    public string? BundleDirectory { get; set; }

    [JsonIgnore]
    public bool R2Ready => Verified && AccountId != null && TokenId != null && !string.IsNullOrEmpty(ApiToken);
}
