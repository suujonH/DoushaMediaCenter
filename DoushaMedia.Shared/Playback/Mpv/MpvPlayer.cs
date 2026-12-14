using DoushaMedia.Shared;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DoushaMediaCenter.Playback.Mpv;

public sealed unsafe class MpvPlayer : IMediaPlayer
{
    private readonly nint _mpv;
    private readonly Thread _eventThread;
    private MpvRenderContext? _renderContext;
    private string? _pendingOpen;
    // A seek asked for before the file had loaded; done once it has.
    private TimeSpan? _seekOnLoad;
    private volatile PlaybackState _state = PlaybackState.Empty;
    private bool _disposed;

    public MpvPlayer()
    {
        _mpv = LibMpv.mpv_create();
        if (_mpv == 0)
            throw new InvalidOperationException("mpv_create failed.");

        // Rendering goes through the render API; never let mpv open its own window.
        SetOption("vo", "libmpv");
        SetOption("hwdec", "auto-safe");
        SetOption("keep-open", "yes");
        SetOption("idle", "yes");
        SetOption("hr-seek", "yes");
        SetOption("sub-auto", "fuzzy");
        SetOption("input-default-bindings", "no");
        SetOption("terminal", "no");

        var err = LibMpv.mpv_initialize(_mpv);
        if (err < 0)
            throw new InvalidOperationException($"mpv_initialize failed: {LibMpv.ErrorString(err)}");

        LibMpv.mpv_observe_property(_mpv, 0, "pause", MpvFormat.Flag);
        LibMpv.mpv_observe_property(_mpv, 0, "time-pos", MpvFormat.Double);
        LibMpv.mpv_observe_property(_mpv, 0, "duration", MpvFormat.Double);
        LibMpv.mpv_observe_property(_mpv, 0, "path", MpvFormat.String);
        LibMpv.mpv_observe_property(_mpv, 0, "metadata", MpvFormat.Node);
        LibMpv.mpv_observe_property(_mpv, 0, "chapter-list", MpvFormat.Node);

        _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv events" };
        _eventThread.Start();
    }

    public PlaybackState State => _state;

    public event Action<PlaybackState>? StateChanged;

    public void Open(string path)
    {
        SharedLog.Info("Player", $"Open {path}");
        _seekOnLoad = null;
        // vo=libmpv fails if a file starts before the render context exists, which disables video for that file.
        if (_renderContext == null)
        {
            _pendingOpen = path;
            return;
        }
        Command("loadfile", path, "replace");
    }

    public void Stop()
    {
        _pendingOpen = null;
        _seekOnLoad = null;
        Command("stop");
    }

    public void Play() => LibMpv.mpv_set_property_string(_mpv, "pause", "no");

    public void Pause() => LibMpv.mpv_set_property_string(_mpv, "pause", "yes");

    public void TogglePause() => Command("cycle", "pause");

    // Sent without waiting: the UI never blocks on a busy core. A newer seek replaces one mpv has not finished,
    // so a frame for a position the timeline already left is never shown.
    public void Seek(TimeSpan position, bool exact = true)
    {
        if (!_state.IsLoaded)
        {
            _seekOnLoad = position;
            return;
        }
        Command(async: true, "seek", Seconds(position), exact ? "absolute+exact" : "absolute+keyframes");
    }

    // Set as properties: on a loaded file they switch at once, and they stay as options for the next file.
    public void SelectTracks(TrackChoice? choice)
    {
        static string Id(int? index) => index is { } i ? (i + 1).ToString(CultureInfo.InvariantCulture) : "no";
        var (aid, sid, secondary) = choice switch
        {
            null => ("auto", "auto", "no"),
            { Subtitle: null, ForcedSubtitle: { } forced } => (Id(choice.Audio), Id(forced), "no"),
            _ => (Id(choice.Audio), Id(choice.Subtitle), Id(choice.ForcedSubtitle)),
        };
        LibMpv.mpv_set_property_string(_mpv, "aid", aid);
        LibMpv.mpv_set_property_string(_mpv, "sid", sid);
        LibMpv.mpv_set_property_string(_mpv, "secondary-sid", secondary);
    }

    public void SeekRelative(TimeSpan offset) => Command("seek", Seconds(offset), "relative");

    public void StepFrame(bool forward = true) => Command(forward ? "frame-step" : "frame-back-step");

    /// <summary>One frame by seeking: the pause state never flips and no audio plays (mpv 0.38+).</summary>
    public void SeekFrame(bool forward) => Command("frame-step", forward ? "1" : "-1", "seek");

    public void SetMuted(bool muted) => LibMpv.mpv_set_property_string(_mpv, "mute", muted ? "yes" : "no");

    private string[] _view = ["0", "0", "0"];

    /// <summary>Zoom (log2 of the scale) and pan (fractions of the zoomed video size); kept for the next file.
    /// Sent async and only when changed: each change makes mpv redraw, and the UI must not wait for it.</summary>
    public void SetView(double zoomLog2, double panX, double panY)
    {
        string[] names = ["video-zoom", "video-pan-x", "video-pan-y"];
        string[] values = new[] { zoomLog2, panX, panY }.Select(v => v.ToString("0.######", CultureInfo.InvariantCulture)).ToArray();
        for (var i = 0; i < 3; i++)
            if (values[i] != _view[i])
                Command(async: true, "set", names[i], values[i]);
        _view = values;
    }

    /// <summary>Creates the GL render target. Call on the GL thread with the context current.</summary>
    public MpvRenderContext CreateRenderContext(Func<string, nint> getProcAddress, Action onUpdate)
    {
        if (_renderContext != null)
            throw new InvalidOperationException("Only one render context per player is supported.");

        var ctx = new MpvRenderContext(_mpv, getProcAddress, onUpdate);
        ctx.Disposed += () => _renderContext = null;
        _renderContext = ctx;

        if (_pendingOpen is { } pending)
        {
            _pendingOpen = null;
            Open(pending);
        }
        else if (_state.IsLoaded)
        {
            // The view was re-hosted (e.g. a dock panel moved); freeing the old context disabled video.
            Command("set", "vid", "no");
            Command("set", "vid", "auto");
        }
        return ctx;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // The render context must be gone before the core is destroyed, otherwise mpv blocks.
        _renderContext?.Dispose();
        LibMpv.mpv_terminate_destroy(_mpv);
        _eventThread.Join(TimeSpan.FromSeconds(2));
    }

    private void EventLoop()
    {
        while (true)
        {
            var ev = LibMpv.mpv_wait_event(_mpv, -1);
            switch (ev->EventId)
            {
                case MpvEventId.Shutdown:
                    return;
                case MpvEventId.FileLoaded:
                    Update(_state with { IsLoaded = true });
                    if (_seekOnLoad is { } start)
                    {
                        _seekOnLoad = null;
                        Command(async: true, "seek", Seconds(start), "absolute+exact");
                    }
                    break;
                case MpvEventId.EndFile:
                    var end = (MpvEventEndFile*)ev->Data;
                    SharedLog.Write(end->Reason == 4 ? SharedLogLevel.Warning : SharedLogLevel.Info, "Player",
                        end->Reason == 4 ? $"Playback ended: {LibMpv.ErrorString(end->Error)}" : $"Playback ended (reason {end->Reason})");
                    Update(_state with { IsLoaded = false, Position = TimeSpan.Zero, Duration = TimeSpan.Zero, Metadata = [], Chapters = [] });
                    break;
                case MpvEventId.PropertyChange:
                    OnPropertyChange((MpvEventProperty*)ev->Data);
                    break;
            }
        }
    }

    private void OnPropertyChange(MpvEventProperty* prop)
    {
        var name = Marshal.PtrToStringUTF8((nint)prop->Name);
        var hasValue = prop->Format != MpvFormat.None && prop->Data != null;
        var state = _state;
        state = name switch
        {
            "pause" => state with { IsPaused = !hasValue || *(int*)prop->Data != 0 },
            "time-pos" => state with { Position = hasValue ? FromSeconds(*(double*)prop->Data) : TimeSpan.Zero },
            "duration" => state with { Duration = hasValue ? FromSeconds(*(double*)prop->Data) : TimeSpan.Zero },
            "path" => state with { Path = hasValue ? Marshal.PtrToStringUTF8(*(nint*)prop->Data) : null },
            "metadata" => state with { Metadata = hasValue ? ReadMetadata((MpvNode*)prop->Data) : [] },
            "chapter-list" => state with { Chapters = hasValue ? ReadChapters((MpvNode*)prop->Data) : [] },
            _ => state,
        };
        Update(state);
    }

    private void Update(PlaybackState state)
    {
        if (state == _state)
            return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    private void SetOption(string name, string value)
    {
        var err = LibMpv.mpv_set_option_string(_mpv, name, value);
        if (err < 0)
            throw new InvalidOperationException($"mpv option {name}={value} failed: {LibMpv.ErrorString(err)}");
    }

    private void Command(params string[] args) => Command(async: false, args);

    private void Command(bool async, params string[] args)
    {
        if (_disposed)
            return;

        var native = stackalloc nint[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
                native[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            native[args.Length] = 0;
            // mpv copies the arguments of an async command, so they can be freed right away.
            if (async)
                LibMpv.mpv_command_async(_mpv, 0, native);
            else
                LibMpv.mpv_command(_mpv, native);
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
                Marshal.FreeCoTaskMem(native[i]);
        }
    }

    /// <summary>Reads mpv's "metadata" node: a map of tag name to string value.</summary>
    private static IReadOnlyList<MetadataEntry> ReadMetadata(MpvNode* node)
    {
        if (node->Format != MpvFormat.NodeMap || node->List == null)
            return [];
        var list = node->List;
        var entries = new List<MetadataEntry>(list->Count);
        for (var i = 0; i < list->Count; i++)
        {
            var value = list->Values[i];
            if (value.Format != MpvFormat.String)
                continue;
            entries.Add(new MetadataEntry(
                Marshal.PtrToStringUTF8((nint)list->Keys[i]) ?? "",
                Marshal.PtrToStringUTF8((nint)value.String) ?? ""));
        }
        return entries;
    }

    /// <summary>Reads mpv's "chapter-list": an array of maps with "title" and "time" (seconds).</summary>
    private static IReadOnlyList<ChapterMark> ReadChapters(MpvNode* node)
    {
        if (node->Format != MpvFormat.NodeArray || node->List == null)
            return [];
        var list = node->List;
        var chapters = new List<ChapterMark>(list->Count);
        for (var i = 0; i < list->Count; i++)
        {
            var item = list->Values[i];
            if (item.Format != MpvFormat.NodeMap || item.List == null)
                continue;
            string? title = null;
            double? time = null;
            for (var k = 0; k < item.List->Count; k++)
            {
                var key = Marshal.PtrToStringUTF8((nint)item.List->Keys[k]);
                var value = item.List->Values[k];
                if (key == "title" && value.Format == MpvFormat.String)
                    title = Marshal.PtrToStringUTF8((nint)value.String);
                else if (key == "time" && value.Format == MpvFormat.Double)
                    time = value.Double;
                else if (key == "time" && value.Format == MpvFormat.Int64)
                    time = value.Int64;
            }
            if (time is { } t)
                chapters.Add(new ChapterMark(FromSeconds(t), string.IsNullOrWhiteSpace(title) ? null : title));
        }
        return chapters.OrderBy(c => c.Start).ToList();
    }

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture);

    private static TimeSpan FromSeconds(double s) => double.IsFinite(s) ? TimeSpan.FromSeconds(Math.Max(0, s)) : TimeSpan.Zero;
}
