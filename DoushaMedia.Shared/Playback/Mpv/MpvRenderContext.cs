using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DoushaMediaCenter.Playback.Mpv;

/// <summary>
/// OpenGL render target for an <see cref="MpvPlayer"/>. Must be created, rendered and disposed on the GL thread
/// with the GL context current.
/// </summary>
public sealed unsafe class MpvRenderContext : IDisposable
{
    private readonly Func<string, nint> _getProcAddress;
    private readonly Action _onUpdate;
    private GCHandle _self;
    private nint _ctx;

    internal MpvRenderContext(nint mpv, Func<string, nint> getProcAddress, Action onUpdate)
    {
        _getProcAddress = getProcAddress;
        _onUpdate = onUpdate;
        _self = GCHandle.Alloc(this);

        var apiType = Marshal.StringToCoTaskMemUTF8("opengl");
        try
        {
            var init = new MpvOpenGlInitParams
            {
                GetProcAddress = &GetProcAddress,
                GetProcAddressCtx = GCHandle.ToIntPtr(_self),
            };
            var parameters = stackalloc MpvRenderParam[]
            {
                new() { Type = MpvRenderParamType.ApiType, Data = (void*)apiType },
                new() { Type = MpvRenderParamType.OpenGlInitParams, Data = &init },
                new() { Type = MpvRenderParamType.Invalid },
            };
            var err = LibMpv.mpv_render_context_create(out _ctx, mpv, parameters);
            if (err < 0)
            {
                _self.Free();
                throw new InvalidOperationException($"mpv_render_context_create failed: {LibMpv.ErrorString(err)}");
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(apiType);
        }

        LibMpv.mpv_render_context_set_update_callback(_ctx, &OnUpdate, GCHandle.ToIntPtr(_self));
    }

    internal event Action? Disposed;

    public void Render(int framebuffer, int width, int height)
    {
        if (_ctx == 0 || width <= 0 || height <= 0)
            return;

        var fbo = new MpvOpenGlFbo { Fbo = framebuffer, W = width, H = height };
        var flipY = 1;
        var parameters = stackalloc MpvRenderParam[]
        {
            new() { Type = MpvRenderParamType.OpenGlFbo, Data = &fbo },
            new() { Type = MpvRenderParamType.FlipY, Data = &flipY },
            new() { Type = MpvRenderParamType.Invalid },
        };
        LibMpv.mpv_render_context_render(_ctx, parameters);
    }

    public void Dispose()
    {
        if (_ctx == 0)
            return;

        LibMpv.mpv_render_context_set_update_callback(_ctx, null, 0);
        LibMpv.mpv_render_context_free(_ctx);
        _ctx = 0;
        _self.Free();
        Disposed?.Invoke();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint GetProcAddress(nint ctx, byte* name)
    {
        var self = (MpvRenderContext)GCHandle.FromIntPtr(ctx).Target!;
        return self._getProcAddress(Marshal.PtrToStringUTF8((nint)name)!);
    }

    // Called from an mpv thread; must not call back into mpv.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnUpdate(nint ctx)
    {
        var self = (MpvRenderContext)GCHandle.FromIntPtr(ctx).Target!;
        self._onUpdate();
    }
}
