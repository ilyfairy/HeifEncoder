using System;
using FFmpeg.AutoGen.Abstractions;

namespace HeifEncoder.NativeLib;

internal sealed unsafe class HeifEncoderSession : IDisposable
{
    private readonly int _qp;
    private readonly ImageToHeifPipeline.HevcEncoderKind _encoderKind;
    private readonly ImageToHeifPipeline.FfmpegImageHevcCodec _codec;

    public HeifEncoderSession(int qp, int encoderKind)
    {
        _qp = qp <= 0 ? 25 : qp;

        if (encoderKind == 1)
            throw new ArgumentOutOfRangeException(nameof(encoderKind), "不支持该编码器类型(保留值)");

        _encoderKind = (ImageToHeifPipeline.HevcEncoderKind)encoderKind;
        _codec = new ImageToHeifPipeline.FfmpegImageHevcCodec(_qp, _encoderKind);
    }

    public void SetTiling(int tileWidth, int tileHeight, int mode)
    {
        var m = mode switch
        {
            0 => ImageToHeifPipeline.FfmpegImageHevcCodec.TilingMode.Off,
            1 => ImageToHeifPipeline.FfmpegImageHevcCodec.TilingMode.Auto,
            2 => ImageToHeifPipeline.FfmpegImageHevcCodec.TilingMode.Force,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), "tilingMode 取值必须是 0(off)、1(auto)、2(force)")
        };
        _codec.SetTiling(tileWidth, tileHeight, m);
    }

    public byte[] EncodeJpeg(ReadOnlySpan<byte> jpegBytes)
    {
        return _codec.ConvertJpegToHeicBytes(jpegBytes);
    }

    public long EncodeJpegToWriter(ReadOnlySpan<byte> jpegBytes, IHeifWriter writer)
    {
        return _codec.ConvertJpegToHeicToWriter(jpegBytes, writer);
    }

    public long EncodeYuv420pToWriter(byte* y, int yStride, byte* u, byte* v, int cStride, int width, int height, IHeifWriter writer)
    {
        return _codec.ConvertYuv420pToHeicToWriter(y, yStride, u, v, cStride, width, height, writer);
    }

    public bool EncoderUsesNv12 => _codec.EncoderUsesNv12;

    public long EncodeDecodedFrameToWriter(AVFrame* frame, IHeifWriter writer)
    {
        return _codec.ConvertDecodedFrameToHeicToWriter(frame, writer);
    }

    public byte[] EncodeRaw(byte* pixels, int stride, int width, int height, FFmpeg.AutoGen.Abstractions.AVPixelFormat pixelFormat)
    {
        return _codec.ConvertRawToHeicBytes(pixels, stride, width, height, pixelFormat);
    }

    public long EncodeRawToWriter(byte* pixels, int stride, int width, int height, FFmpeg.AutoGen.Abstractions.AVPixelFormat pixelFormat, IHeifWriter writer)
    {
        return _codec.ConvertRawToHeicToWriter(pixels, stride, width, height, pixelFormat, writer);
    }

    public long EncodeRawToWriterWithAlpha(byte* pixels, int stride, int width, int height, FFmpeg.AutoGen.Abstractions.AVPixelFormat pixelFormat, IHeifWriter writer)
    {
        return _codec.ConvertRawToHeicToWriterWithAlpha(pixels, stride, width, height, pixelFormat, writer);
    }

    public long EncodeRawToWriterWithAlpha(byte* pixels, int stride, int width, int height, FFmpeg.AutoGen.Abstractions.AVPixelFormat pixelFormat, IHeifWriter writer, bool premultipliedAlpha)
    {
        return _codec.ConvertRawToHeicToWriterWithAlpha(pixels, stride, width, height, pixelFormat, writer, premultipliedAlpha);
    }

    public void Dispose()
    {
        _codec.Dispose();
    }
}
