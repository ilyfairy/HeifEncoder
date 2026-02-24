using System;
using System.Runtime.InteropServices;

namespace HeifEncoder.NativeLib;

internal static unsafe class TurboJpegNative
{
    internal enum TjSubsample : int
    {
        TJSAMP_444 = 0,
        TJSAMP_422 = 1,
        TJSAMP_420 = 2,
        TJSAMP_GRAY = 3,
        TJSAMP_440 = 4,
        TJSAMP_411 = 5,
        TJSAMP_441 = 6,
    }

    internal const int TJFLAG_FASTUPSAMPLE = 256;
    internal const int TJFLAG_FASTDCT = 2048;

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl, EntryPoint = "tjInitDecompress")]
    internal static extern nint tjInitDecompress();

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl, EntryPoint = "tjDestroy")]
    internal static extern int tjDestroy(nint handle);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl, EntryPoint = "tjGetErrorStr2")]
    internal static extern sbyte* tjGetErrorStr2(nint handle);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl, EntryPoint = "tjDecompressHeader3")]
    internal static extern int tjDecompressHeader3(
        nint handle,
        byte* jpegBuf,
        nuint jpegSize,
        int* width,
        int* height,
        int* jpegSubsamp,
        int* jpegColorspace);

    [DllImport("__Internal", CallingConvention = CallingConvention.Cdecl, EntryPoint = "tjDecompressToYUVPlanes")]
    internal static extern int tjDecompressToYUVPlanes(
        nint handle,
        byte* jpegBuf,
        nuint jpegSize,
        byte** dstPlanes,
        int width,
        int* strides,
        int height,
        int flags);

    internal static string GetError(nint handle)
    {
        sbyte* p = tjGetErrorStr2(handle);
        return p == null ? "TurboJPEG error" : Marshal.PtrToStringAnsi((nint)p) ?? "TurboJPEG error";
    }
}
