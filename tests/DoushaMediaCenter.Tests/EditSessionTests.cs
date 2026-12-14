using System.Diagnostics;
using DoushaMediaCenter.Edit;

namespace DoushaMediaCenter.Tests;

public sealed class EditSessionTests
{
    private const string Sha = "abc123";

    [Fact]
    public void Session_survives_a_save_and_load()
    {
        using var db = new TestDatabase();
        var store = new EditSessionStore(() => db.Directory);
        var session = new EditSessionFile
        {
            NextNumber = 3,
            Selections =
            [
                new SelectionDefinition
                {
                    Id = "s1", Name = "新选区", Mode = SelectionMode.Area, ModeChosen = true, Renamed = true,
                    Boxes = [new BoxAt(12.5, 1, 2, 30, 40), new BoxAt(20, 5, 6, 7, 8)], Interval = 0.5, Threshold = 0.6, Weights = "w.onnx", ScanFile = "x.jsonl",
                    Excluded = [[1, 2], [5.5, 6.5]],
                },
                new SelectionDefinition { Id = "s2", Name = "目标", Mode = SelectionMode.Detector },
            ],
        };
        store.Save(Sha, session);
        Assert.Contains("\"area\"", File.ReadAllText(Path.Combine(store.DirectoryOf(Sha), "session.json")).ToLowerInvariant());
        Assert.False(File.Exists(Path.Combine(store.DirectoryOf(Sha), "session.json.tmp")));

        var loaded = store.Load(Sha);
        Assert.Equal(3, loaded.NextNumber);
        Assert.Equal(2, loaded.Selections.Count);
        var a = loaded.Selections[0];
        Assert.Equal(("s1", "新选区", SelectionMode.Area, true, true), (a.Id, a.Name, a.Mode, a.ModeChosen, a.Renamed));
        Assert.Equal([new BoxAt(12.5, 1, 2, 30, 40), new BoxAt(20, 5, 6, 7, 8)], a.Boxes);
        Assert.Equal((0.5, 0.6, "w.onnx", "x.jsonl"), (a.Interval, a.Threshold, a.Weights, a.ScanFile));
        Assert.Equal([[1.0, 2.0], [5.5, 6.5]], a.Excluded);
        Assert.Equal(SelectionMode.Detector, loaded.Selections[1].Mode);
        Assert.Empty(loaded.Selections[1].Boxes);
        Assert.DoesNotContain("\"box\"", File.ReadAllText(Path.Combine(store.DirectoryOf(Sha), "session.json")));
    }

    [Fact]
    public void A_single_box_session_loads_as_one_box()
    {
        using var db = new TestDatabase();
        var store = new EditSessionStore(() => db.Directory);
        Directory.CreateDirectory(store.DirectoryOf(Sha));
        File.WriteAllText(Path.Combine(store.DirectoryOf(Sha), "session.json"),
            """{"version":1,"selections":[{"id":"s1","mode":"Area","box":{"at":3.5,"x":1,"y":2,"w":30,"h":40}}]}""");
        Assert.Equal([new BoxAt(3.5, 1, 2, 30, 40)], store.Load(Sha).Selections[0].Boxes);
    }

    [Fact]
    public void Pending_edits_are_selections_with_boxes_until_the_session_is_deleted()
    {
        using var db = new TestDatabase();
        var store = new EditSessionStore(() => db.Directory);
        var changed = new List<string>();
        store.Changed += changed.Add;
        Assert.False(store.HasPendingEdits(Sha));
        store.Save(Sha, new EditSessionFile { Selections = [new SelectionDefinition { Mode = SelectionMode.Area }] });
        Assert.False(store.HasPendingEdits(Sha));
        File.SetLastWriteTimeUtc(Path.Combine(store.DirectoryOf(Sha), "session.json"), DateTime.UtcNow.AddMinutes(-1));
        store.Save(Sha, new EditSessionFile { Selections = [new SelectionDefinition { Mode = SelectionMode.Area, Boxes = [new BoxAt(1, 0, 0, 10, 10)] }] });
        Assert.True(store.HasPendingEdits(Sha));
        store.Delete(Sha);
        Assert.False(store.HasPendingEdits(Sha));
        Assert.Equal([Sha, Sha, Sha], changed);
    }

    [Fact]
    public void Mosaic_selections_of_old_sessions_are_dropped()
    {
        using var db = new TestDatabase();
        var store = new EditSessionStore(() => db.Directory);
        Directory.CreateDirectory(store.DirectoryOf(Sha));
        File.WriteAllText(Path.Combine(store.DirectoryOf(Sha), "session.json"),
            """{"selections":[{"id":"m","mode":"Mosaic"},{"id":"s1","mode":"Area"}]}""");
        Assert.Equal(["s1"], store.Load(Sha).Selections.Select(s => s.Id));
    }

    [Fact]
    public void Missing_or_corrupt_session_gives_an_empty_one()
    {
        using var db = new TestDatabase();
        var store = new EditSessionStore(() => db.Directory);
        Assert.Empty(store.Load(Sha).Selections);

        Directory.CreateDirectory(store.DirectoryOf(Sha));
        File.WriteAllText(Path.Combine(store.DirectoryOf(Sha), "session.json"), "{ not json");
        var loaded = store.Load(Sha);
        Assert.Empty(loaded.Selections);
        Assert.Equal(1, loaded.NextNumber);
    }

    [Fact]
    public void Delete_removes_the_whole_directory()
    {
        using var db = new TestDatabase();
        var store = new EditSessionStore(() => db.Directory);
        store.Save(Sha, new EditSessionFile());
        Directory.CreateDirectory(Path.Combine(store.DirectoryOf(Sha), "trial"));
        File.WriteAllText(Path.Combine(store.DirectoryOf(Sha), "trial", "trial-1.mkv"), "x");
        store.Delete(Sha);
        Assert.False(Directory.Exists(store.DirectoryOf(Sha)));
        store.Delete(Sha);  // already gone: no error
    }

    private static bool HasPython(out string python)
    {
        python = "python";
        try
        {
            var start = new ProcessStartInfo(python, "-c \"print(1)\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var process = Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string Script(TestDatabase db, string name, string code)
    {
        var path = Path.Combine(db.Directory, name);
        File.WriteAllText(path, code);
        return path;
    }

    [Fact]
    public async Task Engine_reads_events_and_the_result()
    {
        if (!HasPython(out var python))
            return;
        using var db = new TestDatabase();
        var script = Script(db, "ok.py", """
            import json, sys
            print("not json noise", flush=True)
            print(json.dumps({"event": "progress", "stage": "scan", "done": 0.5, "text": "扫描"}), flush=True)
            print(json.dumps({"event": "sample", "t": 1.0, "dets": []}), flush=True)
            print(json.dumps({"event": "result", "samples": 1}), flush=True)
            """);
        var events = new List<(string Event, string Raw)>();
        var result = await EditEngine.RunAsync(python, script, ["--x", "1"],
            e => events.Add((e.GetProperty("event").GetString()!, e.GetRawText())), CancellationToken.None);
        Assert.Equal(["progress", "sample"], events.Select(e => e.Event));
        Assert.Contains(@"\u626b\u63cf", events[0].Raw);  // the script writes ASCII-escaped JSON
        Assert.Equal(1, result.GetProperty("samples").GetInt32());
    }

    [Fact]
    public async Task Engine_error_event_becomes_an_exception_with_its_message()
    {
        if (!HasPython(out var python))
            return;
        using var db = new TestDatabase();
        var script = Script(db, "fail.py", """
            import json, sys
            print(json.dumps({"event": "progress", "stage": "load", "done": None, "text": "t"}), flush=True)
            print(json.dumps({"event": "error", "message": "坏了"}), flush=True)
            sys.exit(1)
            """);
        var seen = 0;
        var e = await Assert.ThrowsAsync<EditEngineException>(() =>
            EditEngine.RunAsync(python, script, [], _ => seen++, CancellationToken.None));
        Assert.Equal("坏了", e.Message);
        Assert.Equal(1, seen);
    }

    [Fact]
    public async Task Engine_without_a_result_or_with_a_bad_exit_code_fails()
    {
        if (!HasPython(out var python))
            return;
        using var db = new TestDatabase();
        var empty = Script(db, "empty.py", "print('{\"event\": \"progress\"}', flush=True)\n");
        var e1 = await Assert.ThrowsAsync<EditEngineException>(() => EditEngine.RunAsync(python, empty, [], _ => { }, CancellationToken.None));
        Assert.Equal("没有得到结果", e1.Message);

        var crash = Script(db, "crash.py", "import sys\nsys.exit(3)\n");
        var e2 = await Assert.ThrowsAsync<EditEngineException>(() => EditEngine.RunAsync(python, crash, [], _ => { }, CancellationToken.None));
        Assert.Contains("3", e2.Message);
    }

    [Fact]
    public async Task Missing_python_is_reported()
    {
        using var db = new TestDatabase();
        var e = await Assert.ThrowsAsync<EditEngineException>(() =>
            EditEngine.RunAsync(Path.Combine(db.Directory, "no-such-python.exe"), "x.py", [], _ => { }, CancellationToken.None));
        Assert.Contains("Python", e.Message);
    }

    [Fact]
    public async Task Cancelling_kills_the_process()
    {
        if (!HasPython(out var python))
            return;
        using var db = new TestDatabase();
        var pidFile = Path.Combine(db.Directory, "pid.txt");
        var script = Script(db, "slow.py", """
            import json, os, sys, time
            open(sys.argv[1], "w").write(str(os.getpid()))
            print(json.dumps({"event": "progress", "stage": "scan", "done": 0, "text": "go"}), flush=True)
            time.sleep(60)
            print(json.dumps({"event": "result"}), flush=True)
            """);
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var run = EditEngine.RunAsync(python, script, [pidFile], _ => started.TrySetResult(), cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));

        var pid = int.Parse(File.ReadAllText(pidFile));
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert.True(process.WaitForExit(5000), "the script is still running");
        }
        catch (ArgumentException)
        {
            // already gone
        }
    }
}
