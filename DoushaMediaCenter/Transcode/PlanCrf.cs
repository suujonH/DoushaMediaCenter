using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DoushaMediaCenter.Transcode;

/// <summary>Reads and edits the CRF, bit rate cap and frame rate of each video rung inside a plan JSON without touching anything else.</summary>
public static class PlanCrf
{
    private static readonly JsonSerializerOptions Write = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static double Clamp(double crf) => Math.Clamp(Math.Round(crf * 2, MidpointRounding.AwayFromZero) / 2, 0, 51);

    public static TranscodePlan? Read(string planJson)
    {
        try
        {
            // A plan without a video list (e.g. "{}") counts as unreadable.
            return JsonSerializer.Deserialize<TranscodePlan>(planJson, ProtocolJson.Options) is { Video: not null } plan ? plan : null;
        }
        catch (Exception e) when (e is JsonException or ArgumentNullException)
        {
            return null;
        }
    }

    /// <summary>Sets crf of the rungs named in <paramref name="crfs"/>; every other field is kept as is.</summary>
    public static string Apply(string planJson, IReadOnlyDictionary<string, double> crfs)
    {
        var root = JsonNode.Parse(planJson)?.AsObject() ?? throw new JsonException("计划不是对象");
        if (root["video"] is JsonArray video)
        {
            foreach (var item in video)
            {
                if (item is JsonObject o && (string?)o["id"] is { } id && crfs.TryGetValue(id, out var crf))
                    o["crf"] = Clamp(crf);
            }
        }
        return root.ToJsonString(Write);
    }

    /// <summary>Sets the bit rate cap of the rungs named in <paramref name="caps"/>; 0 is none.</summary>
    public static string ApplyCaps(string planJson, IReadOnlyDictionary<string, int> caps)
    {
        var root = JsonNode.Parse(planJson)?.AsObject() ?? throw new JsonException("计划不是对象");
        foreach (var rung in (root["video"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)rung["id"] is { } id && caps.TryGetValue(id, out var cap))
                rung["maxKbps"] = cap;
        }
        return root.ToJsonString(Write);
    }

    /// <summary>Sets the frame rate of all rungs; null removes it.</summary>
    public static string ApplyFps(string planJson, double? fps)
    {
        var root = JsonNode.Parse(planJson)?.AsObject() ?? throw new JsonException("计划不是对象");
        foreach (var rung in (root["video"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (fps is { } f)
                rung["fps"] = f;
            else
                rung.Remove("fps");
        }
        return root.ToJsonString(Write);
    }

    /// <summary>
    /// Copies crf and cap by rung Id and the frame rate from the old plan into the new one; rungs missing from the old plan keep theirs.
    /// </summary>
    public static string CarryOver(string? oldPlanJson, string newPlanJson)
    {
        if (string.IsNullOrEmpty(oldPlanJson) || Read(oldPlanJson) is not { } old)
            return newPlanJson;
        if (old.Video.FirstOrDefault(v => v.Fps != null) is { } converted)
            newPlanJson = ApplyFps(newPlanJson, converted.Fps);
        var crfs = old.Video.ToDictionary(v => v.Id, v => v.Crf);
        return crfs.Count == 0 ? newPlanJson : ApplyCaps(Apply(newPlanJson, crfs), old.Video.ToDictionary(v => v.Id, v => v.MaxKbps));
    }

    /// <summary>The CRFs after setting one rung, optionally moving the same-codec rungs by the same difference.</summary>
    public static Dictionary<string, double> Shift(IReadOnlyList<VideoRung> rungs, IReadOnlyDictionary<string, double> current,
        string rungId, double crf, bool sameCodec)
    {
        var r = new Dictionary<string, double>(current);
        var target = rungs.FirstOrDefault(x => x.Id == rungId);
        if (target == null)
            return r;
        crf = Clamp(crf);
        var delta = crf - r.GetValueOrDefault(rungId, target.Crf);
        r[rungId] = crf;
        if (sameCodec)
        {
            foreach (var rung in rungs.Where(x => x.Codec == target.Codec && x.Id != rungId))
                r[rung.Id] = Clamp(r.GetValueOrDefault(rung.Id, rung.Crf) + delta);
        }
        return r;
    }

    /// <summary>Index of the rung with the most pixels (first on ties); -1 if none.</summary>
    public static int DefaultRung(IReadOnlyList<VideoRung> rungs)
    {
        var best = -1;
        for (var i = 0; i < rungs.Count; i++)
        {
            if (best < 0 || (long)rungs[i].Width * rungs[i].Height > (long)rungs[best].Width * rungs[best].Height)
                best = i;
        }
        return best;
    }
}
