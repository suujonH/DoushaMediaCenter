using System.Text.Json.Serialization;

namespace DoushaMediaCenter.Edit;

/// <summary>编辑: Tools/delogo engine paths and defaults. The editor stores all of it; MediaCenter's 选择 CRF only sets Python.</summary>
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
