using Avalonia;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;
using DoushaMediaCenter.Playback.Mpv;

namespace DoushaMediaCenter.Controls;

/// <summary>
/// Draws mpv video into an Avalonia GL surface, so other controls (subtitles, masks, boxes) can be layered on top.
/// </summary>
public sealed class VideoView : OpenGlControlBase
{
    private MpvRenderContext? _renderContext;

    public MpvPlayer? Player { get; set; }

    protected override void OnOpenGlInit(GlInterface gl) => EnsureRenderContext(gl);

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        EnsureRenderContext(gl);

        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var width = (int)Math.Max(1, Bounds.Width * scaling);
        var height = (int)Math.Max(1, Bounds.Height * scaling);

        gl.Viewport(0, 0, width, height);
        gl.ClearColor(0, 0, 0, 1);
        gl.Clear(GlConsts.GL_COLOR_BUFFER_BIT);
        _renderContext?.Render(fb, width, height);
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        _renderContext?.Dispose();
        _renderContext = null;
    }

    private void EnsureRenderContext(GlInterface gl)
    {
        if (_renderContext == null && Player != null)
            _renderContext = Player.CreateRenderContext(gl.GetProcAddress, OnMpvUpdate);
    }

    private void OnMpvUpdate() => Dispatcher.UIThread.Post(RequestNextFrameRendering, DispatcherPriority.Render);
}
