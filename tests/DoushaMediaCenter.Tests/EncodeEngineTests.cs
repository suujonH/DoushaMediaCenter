using System.Diagnostics;
using System.Text.Json;
using DoushaMediaCenter.Edit;

namespace DoushaMediaCenter.Tests;

/// <summary>Integration tests for Tools/delogo/encode.py; skipped when python, cv2/numpy/av or ffmpeg are missing.</summary>
public sealed class EncodeEngineTests
{
    private static bool CanRun(out string python)
    {
        python = "python";
        return Succeeds(python, "-c \"import cv2, numpy, av\"") && Succeeds("ffmpeg", "-version") && Succeeds("ffprobe", "-version");
    }

    private static bool Succeeds(string file, string args)
    {
        try
        {
            var start = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string MakeClip(TestDatabase db)
    {
        var path = Path.Combine(db.Directory, "clip.mp4");
        var start = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
                 {
                     "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24", "-t", "12",
                     "-c:v", "libx264", "-pix_fmt", "yuv420p", path,
                 })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return path;
    }

    private static string Script(TestDatabase db, string name, string code)
    {
        var path = Path.Combine(db.Directory, name);
        File.WriteAllText(path, code);
        return path;
    }

    private static string ToolsDirectory => Path.GetDirectoryName(EditEngine.Script)!;

    private static List<string> EncodeArgs(string input, string output, string clips, string rung, string crfs, string spans,
        int frames, int dark) =>
    [
        "encodetest", "--input", input, "--out", output, "--clips", clips, "--rung", rung, "--crfs", crfs, "--spans", spans,
        "--frames", frames.ToString(), "--dark", dark.ToString(),
    ];

    private const string H264Rung =
        """{"codec":"h264","width":320,"height":180,"maxKbps":800,"preset":"ultrafast","segmentSeconds":6,"deinterlace":false,"tonemap":false}""";

    [Fact]
    public async Task Encoder_arguments_and_filter_chain_match_the_worker()
    {
        if (!CanRun(out var python))
            return;
        using var db = new TestDatabase();
        var script = Script(db, "args.py", """
            import json, sys
            sys.path.insert(0, sys.argv[1])
            import encode
            h265 = {"codec": "h265", "width": 1920, "height": 1080, "maxKbps": 6000, "preset": "slow", "segmentSeconds": 6}
            h264a = {"codec": "h264", "width": 1280, "height": 720, "maxKbps": 0, "preset": "slow", "segmentSeconds": 6}
            h264b = {"codec": "h264", "width": 1920, "height": 1080, "maxKbps": 8000, "preset": "slow", "segmentSeconds": 6}
            chain = {"codec": "h265", "width": 1920, "height": 1080, "deinterlace": True, "tonemap": False}
            print(json.dumps({"event": "result",
                "h265": encode.encoder_args(h265, 22, 23.976),
                "h264a": encode.encoder_args(h264a, 23, 23.976),
                "h264b": encode.encoder_args(h264b, 21.5, 23.976),
                "chain": encode.filter_chain(chain)}), flush=True)
            """);
        var r = await EditEngine.RunAsync(python, script, [ToolsDirectory], _ => { }, CancellationToken.None);

        string[] Strings(string name) => r.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(
        [
            "-force_key_frames", "expr:gte(t,n_forced*6)", "-g", "99999", "-forced-idr", "1",
            "-c:v", "libx265", "-preset", "slow", "-crf", "22", "-flags", "+cgop",
            "-x265-params", "open-gop=0:log-level=error:vbv-maxrate=6000:vbv-bufsize=12000",
            "-profile:v", "main10", "-pix_fmt", "yuv420p10le", "-tag:v", "hvc1",
        ], Strings("h265"));

        var a = Strings("h264a");
        Assert.Equal("level=3.1:ref=5:vbv-maxrate=17500:vbv-bufsize=17500", a[a.ToList().IndexOf("-x264-params") + 1]);
        var b = Strings("h264b");
        Assert.Equal("21.5", b[b.ToList().IndexOf("-crf") + 1]);
        Assert.Equal("level=4.1:ref=4:vbv-maxrate=8000:vbv-bufsize=16000", b[b.ToList().IndexOf("-x264-params") + 1]);
        Assert.Equal("bwdif=mode=send_frame:deint=interlaced,scale=w=1920:h=1080:flags=lanczos,setsar=1,format=yuv420p10le",
            r.GetProperty("chain").GetString());
    }

    [Fact]
    public async Task Frame_picking_prefers_b_frames_and_is_repeatable()
    {
        if (!CanRun(out var python))
            return;
        using var db = new TestDatabase();
        var script = Script(db, "pick.py", """
            import json, sys
            sys.path.insert(0, sys.argv[1])
            import encode
            def span(dark_at):
                types = ["I"] + ["B" if i % 3 == 1 else "P" for i in range(1, 48)]
                luma = [0.5] * 48
                luma[dark_at] = 0.01
                return {"n": 48, "types": [types], "luma": luma}
            spans = [span(10), span(30)]
            first = encode.pick_frames(spans, 6, 2, 7, 24)
            second = encode.pick_frames(spans, 6, 2, 7, 24)
            print(json.dumps({"event": "result", "first": first, "second": second}), flush=True)
            """);
        var r = await EditEngine.RunAsync(python, script, [ToolsDirectory], _ => { }, CancellationToken.None);

        var first = r.GetProperty("first").EnumerateArray()
            .Select(e => (Span: e[0].GetInt32(), Index: e[1].GetInt32(), Dark: e[2].GetBoolean())).ToList();
        var second = r.GetProperty("second").EnumerateArray()
            .Select(e => (Span: e[0].GetInt32(), Index: e[1].GetInt32(), Dark: e[2].GetBoolean())).ToList();
        Assert.Equal(6, first.Count);
        Assert.Equal(2, first.Count(f => f.Dark));
        Assert.Equal(first, second);
        Assert.Equal(first.OrderBy(f => f.Span).ThenBy(f => f.Index).ToList(), first);
        foreach (var f in first.Where(f => !f.Dark))
        {
            Assert.True(f.Index > 0);
            Assert.Equal(1, f.Index % 3);  // only these positions are B frames
        }
    }

    [Fact]
    public async Task Test_encode_h264_measures_samples_and_reuses_cached_clips()
    {
        if (!CanRun(out var python))
            return;
        using var db = new TestDatabase();
        var input = MakeClip(db);
        var clips = Path.Combine(db.Directory, "clips");
        var out1 = Path.Combine(db.Directory, "out1");
        var events = new List<JsonElement>();
        var r = await EditEngine.RunAsync(python, EditEngine.Script,
            EncodeArgs(input, out1, clips, H264Rung, "[26,20]", "[[2,4],[7,9]]", 6, 1),
            e => events.Add(e.Clone()), CancellationToken.None);

        Assert.Contains(events, e => e.GetProperty("event").GetString() == "progress");
        var file = Path.Combine(out1, "result.json");
        Assert.True(File.Exists(file));
        Assert.Equal(file, Path.GetFullPath(r.GetProperty("path").GetString()!));

        var result = EncodeTestResult.Parse(await File.ReadAllTextAsync(file), out1);
        Assert.Equal(2, result.Spans.Count);
        Assert.Equal([20d, 26d], result.Encodes.Select(e => e.Crf));
        Assert.True(result.Encodes[0].Kbps > result.Encodes[1].Kbps);
        Assert.Equal(6, result.Samples.Count);
        Assert.Equal(1, result.Samples.Count(s => s.Dark));
        foreach (var sample in result.Samples)
        {
            Assert.True(File.Exists(sample.Source));
            Assert.Equal(2, sample.Encodes.Count);
            foreach (var encode in sample.Encodes)
                Assert.True(File.Exists(encode.Path));
        }

        var files = Directory.GetFiles(clips, "*.mp4");
        Assert.Equal(4, files.Length);
        var stamps = files.ToDictionary(f => f, File.GetLastWriteTimeUtc);

        var out2 = Path.Combine(db.Directory, "out2");
        await EditEngine.RunAsync(python, EditEngine.Script,
            EncodeArgs(input, out2, clips, H264Rung, "[26,20]", "[[2,4],[7,9]]", 6, 1), _ => { }, CancellationToken.None);
        var again = Directory.GetFiles(clips, "*.mp4");
        Assert.Equal(4, again.Length);
        foreach (var f in again)
            Assert.Equal(stamps[f], File.GetLastWriteTimeUtc(f));
    }

    [Fact]
    public async Task Test_encode_h265_runs()
    {
        if (!CanRun(out var python))
            return;
        using var db = new TestDatabase();
        var input = MakeClip(db);
        var rung = H264Rung.Replace("\"h264\"", "\"h265\"");
        var output = Path.Combine(db.Directory, "out");
        await EditEngine.RunAsync(python, EditEngine.Script,
            EncodeArgs(input, output, Path.Combine(db.Directory, "clips"), rung, "[28]", "[[2,3]]", 2, 0),
            _ => { }, CancellationToken.None);
        var result = EncodeTestResult.Parse(await File.ReadAllTextAsync(Path.Combine(output, "result.json")), output);
        Assert.Single(result.Encodes);
    }

    [Fact]
    public async Task Test_encode_rejects_bad_arguments()
    {
        if (!CanRun(out var python))
            return;
        using var db = new TestDatabase();
        var input = MakeClip(db);
        var clips = Path.Combine(db.Directory, "clips");

        var noCrf = await Assert.ThrowsAsync<EditEngineException>(() => EditEngine.RunAsync(python, EditEngine.Script,
            EncodeArgs(input, Path.Combine(db.Directory, "o1"), clips, H264Rung, "[]", "[[2,4]]", 4, 1),
            _ => { }, CancellationToken.None));
        Assert.Contains("CRF", noCrf.Message);

        var outOfRange = await Assert.ThrowsAsync<EditEngineException>(() => EditEngine.RunAsync(python, EditEngine.Script,
            EncodeArgs(input, Path.Combine(db.Directory, "o2"), clips, H264Rung, "[22]", "[[10,20]]", 4, 1),
            _ => { }, CancellationToken.None));
        Assert.Contains("超出范围", outOfRange.Message);
    }
}
