using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace DoushaMediaCenter.Settings;

/// <summary>Storage, transcoding, worker dispatch and publishing, stored in pipeline.json. Secrets are DPAPI-protected.</summary>
public sealed class PipelineSettings
{
    public const string FileName = "pipeline.json";

    public StorageSettings Storage { get; set; } = new();

    /// <summary>Transcode presets; the user picks one when adding files.</summary>
    public List<TranscodePreset> Presets { get; set; } = TranscodePreset.Defaults();

    public string DefaultPreset { get; set; } = TranscodePreset.StandardName;


    public AudioSettings Audio { get; set; } = new();

    public EditSettings Edit { get; set; } = new();

    public DispatchSettings Dispatch { get; set; } = new();

    public PublishSettings Publish { get; set; } = new();

    public ScrapeSettings Scraping { get; set; } = new();

    public TransferSettings Transfer { get; set; } = new();

    public DoushaMediaCenter.Cloudflare.CloudflareSettings Cloudflare { get; set; } = new();

    /// <summary>The default preset, or the first one; a built-in default if the list is empty.</summary>
    public TranscodePreset FindPreset(string? name) =>
        Presets.FirstOrDefault(p => p.Name == name) ?? Presets.FirstOrDefault(p => p.Name == DefaultPreset)
        ?? Presets.FirstOrDefault() ?? TranscodePreset.Defaults()[0];

    /// <summary>Fills values a fresh or older file lacks (e.g. generates the join secret). True if anything changed.</summary>
    public bool Normalize()
    {
        var changed = false;
        if (string.IsNullOrEmpty(Dispatch.JoinSecret))
        {
            Dispatch.JoinSecret = DispatchSettings.NewSecret();
            changed = true;
        }
        if (Presets.Count == 0)
        {
            Presets = TranscodePreset.Defaults();
            changed = true;
        }
        if (string.IsNullOrEmpty(Publish.CenterId))
        {
            Publish.CenterId = Guid.NewGuid().ToString();
            changed = true;
        }
        return changed;
    }
}

public sealed class StorageSettings
{
    /// <summary>NAS archive root, e.g. \\nas\MediaArchive; originals live at &lt;sha 2&gt;/&lt;sha&gt;.&lt;ext&gt;.</summary>
    public string? ArchiveRoot { get; set; }

    /// <summary>
    /// Where the app keeps its own copies of media (e.g. files downloaded back from the NAS). Only files under this
    /// folder are deleted after archiving; files the user dropped from elsewhere are never deleted. A relative path is
    /// relative to the executable; empty means <see cref="DefaultWorkingDirectory"/>.
    /// </summary>
    public string? WorkingDirectory { get; set; } = DefaultWorkingDirectory;

    public const string DefaultWorkingDirectory = "./temp";

    /// <summary>S3 distribution bucket: sources waiting for transcoding (source/&lt;sha256&gt;).</summary>
    public S3Location Distribution { get; set; } = new();

    /// <summary>
    /// Upload the source to the distribution bucket as soon as a file is added (in parallel with archiving). Off: the
    /// upload starts at confirm, or by hand.
    /// </summary>
    public bool AutoUploadBucket { get; set; }

    /// <summary>S3 media bucket: transcode output (media/&lt;sha256&gt;/).</summary>
    public S3Location Media { get; set; } = new();

    [JsonIgnore]
    public string EffectiveWorkingDirectory => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        string.IsNullOrWhiteSpace(WorkingDirectory) ? DefaultWorkingDirectory : WorkingDirectory.Trim()));

    /// <summary>How a folder is shown and stored: relative ("./x") when it is inside the executable's folder, else as given.</summary>
    public static string RelativeToApp(string path)
    {
        var full = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
        var relative = Path.GetRelativePath(AppContext.BaseDirectory, full);
        return relative == "." ? "./" : relative.StartsWith("..") || Path.IsPathRooted(relative) ? path : "./" + relative.Replace('\\', '/');
    }
}

/// <summary>上传: concurrency and speed limits for NAS archive copies and S3 uploads.</summary>
public sealed class TransferSettings
{
    public const int MaxUploadsLimit = 8;

    /// <summary>Uploads (archive copies and bucket uploads) running at once.</summary>
    public int MaxConcurrentUploads { get; set; } = 2;

    /// <summary>Total upload speed in KB/s over all uploads; 0 = unlimited.</summary>
    public int UploadLimitKBps { get; set; }

    /// <summary>Speed in KB/s of reads the app does from the NAS archive; 0 = unlimited.</summary>
    public int DownloadLimitKBps { get; set; }

    [JsonIgnore]
    public int EffectiveMaxUploads => Math.Clamp(MaxConcurrentUploads, 1, MaxUploadsLimit);
}

public sealed class S3Location
{
    /// <summary>Service URL, e.g. https://s3.example.com or http://minio:9000; empty = AWS.</summary>
    public string? Endpoint { get; set; }

    public string Region { get; set; } = "us-east-1";

    public string? Bucket { get; set; }

    public string? AccessKeyId { get; set; }

    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? SecretAccessKey { get; set; }

    /// <summary>Path-style URLs (bucket in the path); needed by most self-hosted S3 services.</summary>
    public bool ForcePathStyle { get; set; } = true;

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Bucket) && !string.IsNullOrWhiteSpace(AccessKeyId) && !string.IsNullOrEmpty(SecretAccessKey);
}

public sealed class AudioSettings
{
    /// <summary>Two-pass EBU R128 loudness normalisation.</summary>
    public bool Normalize { get; set; } = true;

    public double LoudnessTarget { get; set; } = -16;

    public double TruePeak { get; set; } = -1.5;
}

/// <summary>编辑: selection detection, per-selection fine-tuning and removal (Tools/delogo).</summary>
public sealed class EditSettings
{
    /// <summary>Scan intervals offered, in seconds; 0 = every frame.</summary>
    public static readonly double[] Intervals = [0, 0.25, 0.5, 1, 2];

    public string Python { get; set; } = "python";

    public string LtxModel { get; set; } = "E:/models/ltx/LTX-Video-0.9.8-13B-distilled";
    /// <summary>LTX prompt; empty = the engine's built-in one. Describe only the picture: naming text or logos makes it draw letters.</summary>
    public string LtxPrompt { get; set; } = "";
    /// <summary>First LTX seed; the retries against invented lettering use the next ones.</summary>
    public int LtxSeed { get; set; }

    public string MosaicModel { get; set; } = "E:/models/rfdetr/rfdetr-v6.onnx";

    public string BaseModel { get; set; } = "E:/models/rfdetr/rf-detr-seg-medium.pt";

    public double ScanInterval { get; set; } = 0.5;

    public double Threshold { get; set; } = 0.5;

    public int TrainEpochs { get; set; } = 10;

    public int MaskDilate { get; set; } = 8;

    public bool UseTensorRt { get; set; }

    /// <summary>"ltx" or "opencv" (quick stand-in for testing).</summary>
    public string Engine { get; set; } = "ltx";

    [JsonIgnore]
    public double EffectiveInterval => Intervals.Contains(ScanInterval) ? ScanInterval : 0.5;

    [JsonIgnore]
    public string Providers => UseTensorRt ? "tensorrt,cuda,cpu" : "cuda,cpu";
}

public sealed class DispatchSettings
{
    public const int DefaultPort = 8780;

    public bool Enabled { get; set; } = true;

    public int Port { get; set; } = DefaultPort;

    /// <summary>Workers present this once to register.</summary>
    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? JoinSecret { get; set; }

    /// <summary>Most jobs one worker runs at once (sent back on heartbeat).</summary>
    public int MaxSlots { get; set; } = 1;

    /// <summary>CPU share a worker may use, in percent (sent back on heartbeat).</summary>
    public int CpuLimit { get; set; } = 100;

    /// <summary>A running job with no heartbeat or progress for this long goes back to the queue.</summary>
    public int ReclaimMinutes { get; set; } = 30;

    /// <summary>Lifetime of the presigned source URL handed to a worker.</summary>
    public int SourceUrlHours { get; set; } = 24;

    /// <summary>Host or IP workers use to reach this machine, for the ready-made command; empty = detected LAN address.</summary>
    public string? PublicHost { get; set; }

    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}

/// <summary>How the library is published: the catalog.db file backend, or the sync backend.</summary>
public enum PublishMode
{
    Catalog,
    Sync,
}

public sealed class PublishSettings
{
    public PublishMode Mode { get; set; } = PublishMode.Catalog;

    /// <summary>Publish automatically after changes.</summary>
    public bool AutoPublish { get; set; } = true;

    /// <summary>Identifies this MediaCenter to the sync backend; generated on first load.</summary>
    public string? CenterId { get; set; }

    /// <summary>DoushaMediaBackend base URL, e.g. https://media.example.com.</summary>
    public string? BackendUrl { get; set; }

    /// <summary>Admin token or the backend's API key; sent as X-Emby-Token.</summary>
    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? Token { get; set; }

    /// <summary>Optional public base URL of the media bucket, written to CatalogInfo.MediaBaseUrl.</summary>
    public string? MediaBaseUrl { get; set; }

    /// <summary>Sequence number of the last published catalog.</summary>
    public long CatalogVersion { get; set; }
}

/// <summary>刮削: metadata sources for 添加媒体.</summary>
public sealed class ScrapeSettings
{
    /// <summary>Metadata language as a BCP 47 tag (zh-CN, ja-JP); empty = the system UI language.</summary>
    public string? Language { get; set; }

    /// <summary>TMDb API key (v3) or API read access token (v4, starts with "eyJ").</summary>
    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? TmdbApiKey { get; set; }

    /// <summary>Optional TMDb API base, e.g. a proxy; empty = https://api.themoviedb.org/3.</summary>
    public string? TmdbApiUrl { get; set; }

    /// <summary>Optional TMDb image base; empty = https://image.tmdb.org/t/p/original.</summary>
    public string? TmdbImageUrl { get; set; }

    /// <summary>The user's MetaTube server, e.g. http://nas:8080.</summary>
    public string? MetaTubeUrl { get; set; }

    [JsonConverter(typeof(ProtectedStringConverter))]
    public string? MetaTubeToken { get; set; }

    /// <summary>MetaTube movie providers offered in 添加媒体 (empty = all the server lists).</summary>
    public List<string> MetaTubeProviders { get; set; } = [];

    /// <summary>Provider key last used in 添加媒体, preselected next time.</summary>
    public string? LastProvider { get; set; }

    [JsonIgnore]
    public string EffectiveLanguage =>
        string.IsNullOrWhiteSpace(Language) ? SystemLanguage() : Language.Trim();

    /// <summary>The UI culture as language-REGION (zh-CN); a neutral culture gets its usual region.</summary>
    public static string SystemLanguage()
    {
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        if (culture.Name.Length == 0)
            return "en-US";
        if (!culture.IsNeutralCulture && culture.Name.Contains('-'))
        {
            // zh-Hans-CN style names: keep language and region only.
            var parts = culture.Name.Split('-');
            return $"{parts[0]}-{parts[^1]}";
        }
        try
        {
            var specific = System.Globalization.CultureInfo.CreateSpecificCulture(culture.Name);
            var parts = specific.Name.Split('-');
            return parts.Length > 1 ? $"{parts[0]}-{parts[^1]}" : specific.Name;
        }
        catch (System.Globalization.CultureNotFoundException)
        {
            return culture.Name;
        }
    }
}

/// <summary>
/// What to make from a source. Rungs are fitted to the source (never upscaled); bit-rate caps scale with the rung's
/// pixel count and never exceed the source; audio never exceeds the source track's bit rate.
/// </summary>
public sealed class TranscodePreset
{
    public const string StandardName = "标准 H.265";

    public string Name { get; set; } = StandardName;

    /// <summary>Video codecs, each making a full ladder: "h265", "h264".</summary>
    public List<string> Codecs { get; set; } = ["h265"];

    /// <summary>Candidate rung heights (16:9 boxes); rungs too close to the one above are dropped.</summary>
    public List<int> Heights { get; set; } = [2160, 1440, 1080, 720, 480, 240];

    /// <summary>Most rungs kept, largest first; 0 = all.</summary>
    public int MaxRungs { get; set; }

    public double CrfH265 { get; set; } = 22;

    public double CrfH264 { get; set; } = 21;

    /// <summary>x265/x264 speed preset.</summary>
    public string EncoderPreset { get; set; } = "slow";

    /// <summary>Bit-rate cap of a 1920×1080 H.265 rung; other sizes scale by pixel count (power 0.75).</summary>
    public int MaxKbps1080H265 { get; set; } = 6000;

    public int MaxKbps1080H264 { get; set; } = 8000;

    /// <summary>AAC bit rate of a stereo track; more channels get twice this. Capped at the source track's bit rate.</summary>
    public int AudioKbps { get; set; } = 192;

    /// <summary>Downmix tracks with more channels than this.</summary>
    public int MaxAudioChannels { get; set; } = 2;

    public bool IncludeSubtitles { get; set; } = true;

    public int SegmentSeconds { get; set; } = 6;

    public override string ToString() => Name;

    public TranscodePreset Clone()
    {
        var copy = (TranscodePreset)MemberwiseClone();
        copy.Codecs = [.. Codecs];
        copy.Heights = [.. Heights];
        return copy;
    }

    public static List<TranscodePreset> Defaults() =>
    [
        new(),
        new() { Name = "兼容 H.264", Codecs = ["h264"] },
        new() { Name = "H.265 + H.264", Codecs = ["h265", "h264"] },
        new() { Name = "高画质 H.265", CrfH265 = 19, MaxKbps1080H265 = 10000, AudioKbps = 256, MaxAudioChannels = 6 },
        new() { Name = "省空间 H.265", CrfH265 = 25, MaxKbps1080H265 = 3500, MaxRungs = 3, AudioKbps = 128 },
    ];
}
