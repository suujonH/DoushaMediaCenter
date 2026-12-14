using System.Runtime.InteropServices;

namespace DoushaMediaCenter.Playback.Mpv;

// Minimal libmpv bindings (client API 2.x). See mpv/client.h and mpv/render.h.
internal static unsafe partial class LibMpv
{
    private const string Lib = "libmpv-2";

    [LibraryImport(Lib)]
    public static partial nint mpv_create();

    [LibraryImport(Lib)]
    public static partial int mpv_initialize(nint ctx);

    [LibraryImport(Lib)]
    public static partial void mpv_terminate_destroy(nint ctx);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_set_option_string(nint ctx, string name, string data);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_set_property_string(nint ctx, string name, string data);

    [LibraryImport(Lib)]
    public static partial int mpv_command(nint ctx, nint* args);

    [LibraryImport(Lib)]
    public static partial int mpv_command_async(nint ctx, ulong replyUserdata, nint* args);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_observe_property(nint ctx, ulong replyUserdata, string name, MpvFormat format);

    [LibraryImport(Lib)]
    public static partial MpvEvent* mpv_wait_event(nint ctx, double timeout);

    [LibraryImport(Lib)]
    public static partial void mpv_wakeup(nint ctx);

    [LibraryImport(Lib)]
    public static partial nint mpv_error_string(int error);

    [LibraryImport(Lib)]
    public static partial int mpv_render_context_create(out nint res, nint mpv, MpvRenderParam* parameters);

    [LibraryImport(Lib)]
    public static partial void mpv_render_context_set_update_callback(
        nint ctx, delegate* unmanaged[Cdecl]<nint, void> callback, nint callbackCtx);

    [LibraryImport(Lib)]
    public static partial int mpv_render_context_render(nint ctx, MpvRenderParam* parameters);

    [LibraryImport(Lib)]
    public static partial void mpv_render_context_free(nint ctx);

    public static string ErrorString(int error) => Marshal.PtrToStringUTF8(mpv_error_string(error)) ?? error.ToString();
}

internal enum MpvFormat
{
    None = 0,
    String = 1,
    OsdString = 2,
    Flag = 3,
    Int64 = 4,
    Double = 5,
    Node = 6,
    NodeArray = 7,
    NodeMap = 8,
    ByteArray = 9,
}

internal enum MpvEventId
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    PropertyChange = 22,
}

internal enum MpvRenderParamType
{
    Invalid = 0,
    ApiType = 1,
    OpenGlInitParams = 2,
    OpenGlFbo = 3,
    FlipY = 4,
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpvEvent
{
    public MpvEventId EventId;
    public int Error;
    public ulong ReplyUserdata;
    public void* Data;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpvEventProperty
{
    public byte* Name;
    public MpvFormat Format;
    public void* Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventEndFile
{
    public int Reason; // 0 eof, 2 stop, 3 quit, 4 error, 5 redirect
    public int Error;
}

[StructLayout(LayoutKind.Explicit)]
internal unsafe struct MpvNode
{
    [FieldOffset(0)] public byte* String;
    [FieldOffset(0)] public int Flag;
    [FieldOffset(0)] public long Int64;
    [FieldOffset(0)] public double Double;
    [FieldOffset(0)] public MpvNodeList* List;
    [FieldOffset(8)] public MpvFormat Format;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpvNodeList
{
    public int Count;
    public MpvNode* Values;
    public byte** Keys;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpvRenderParam
{
    public MpvRenderParamType Type;
    public void* Data;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MpvOpenGlInitParams
{
    public delegate* unmanaged[Cdecl]<nint, byte*, nint> GetProcAddress;
    public nint GetProcAddressCtx;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvOpenGlFbo
{
    public int Fbo;
    public int W;
    public int H;
    public int InternalFormat;
}
