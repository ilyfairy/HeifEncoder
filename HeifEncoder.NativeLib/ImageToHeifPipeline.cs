using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;

namespace HeifEncoder.NativeLib;

/// <summary>
/// HEIF still-image 编码管线(pipeline)。
/// 
/// - 输入：JPEG / raw pixels / decoded AVFrame
/// - 输出：HEIF-family still images(当前主要是 HEIC；未来可扩展到 AVIF)
/// 
/// 说明：该文件包含两层逻辑：
/// - <see cref="ImageToHeifPipeline"/>：进程级静态工具与 encoder probe
/// - <c>FfmpegImageHevcCodec</c>：实例级编码会话(SWS / encoder / mux)
/// </summary>
internal static unsafe class ImageToHeifPipeline
{
    // Single debug switch for the whole library.
    // Read environment variables once per process to avoid repeated overhead.
    private static readonly bool DebugEnabled = IsDebugEnabled();

    /// <summary>
    /// 读取并解析 <c>DEBUG</c> 环境变量(一次性)，作为全库调试输出总开关。
    /// 
    /// 支持值：<c>1/true/yes/on</c>(case-insensitive)。
    /// </summary>
    private static bool IsDebugEnabled()
    {
        try
        {
            string? v = Environment.GetEnvironmentVariable("DEBUG");
            if (string.IsNullOrWhiteSpace(v)) return false;
            v = v.Trim();
            return v == "1"
                || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                || v.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || v.Equals("on", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 将 probe / debug 信息写入 <see cref="Console.Error"/>。
    /// 
    /// 该方法必须不抛异常(避免污染调用方逻辑)，因此内部吞掉所有异常。
    /// </summary>
    /// <param name="message">要输出的日志内容。</param>
    private static void ProbeLog(string message)
    {
        if (!DebugEnabled) return;
        try { Console.Error.WriteLine(message); } catch { }
    }

    /// <summary>
    /// 将 <see cref="Stopwatch"/> ticks 转换成毫秒(ms)。
    /// </summary>
    /// <param name="ticks">Stopwatch ticks。</param>
    /// <returns>毫秒数(double)。</returns>
    private static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// 将返回码格式化为“十进制 + 16进制”形式，便于排查 FFmpeg/QSV/驱动错误。
    /// </summary>
    /// <param name="rc">FFmpeg-style return code。</param>
    /// <returns>格式化字符串。</returns>
    private static string FormatRc(int rc)
    {
        unchecked
        {
            return $"{rc} (0x{(uint)rc:X8})";
        }
    }

    /// <summary>
    /// 尝试把 FFmpeg error code 转成人类可读文本(av_strerror)。
    /// 
    /// 注意：该方法同样必须不抛异常(日志路径)。
    /// </summary>
    /// <param name="err">FFmpeg error code。</param>
    /// <returns>错误说明文本(失败则返回兜底字符串)。</returns>
    private static string TryFormatFfmpegError(int err)
    {
        try
        {
            Span<byte> buf = stackalloc byte[1024];
            fixed (byte* p = buf)
            {
                int rc = ffmpeg.av_strerror(err, p, (nuint)buf.Length);
                if (rc < 0) return "av_strerror failed";
                int zero = buf.IndexOf((byte)0);
                if (zero < 0) zero = buf.Length;
                return Encoding.UTF8.GetString(buf[..zero]);
            }
        }
        catch
        {
            return "(no error text)";
        }
    }
    /// <summary>
    /// 编码器类型枚举(ABI)。
    /// 
    /// 说明：该枚举的数值在 NativeLib/CLI 间可能有 ABI 依赖，修改需谨慎。
    /// </summary>
    public enum HevcEncoderKind : int
    {
        /// <summary>
        /// 保留值：历史上曾占用该数值，但本仓库不提供对应实现。
        /// </summary>
        Reserved = 1,
        IntelQsv = 2,
        Nvenc = 3,
        Amf = 4,
    }

    /// <summary>
    /// 返回当前机器运行时可用编码器集合的位掩码(mask)。
    /// 
    /// 注意：不能仅依赖 <c>avcodec_find_encoder_by_name</c>，因为它只说明 FFmpeg 编译进了 encoder，
    /// 并不代表当前机器驱动/硬件/运行时可用。这里会做一次轻量 probe(<c>avcodec_open2</c>)。
    /// </summary>
    /// <returns>位掩码(bit0=保留, bit1=QSV, bit2=NVENC, bit3=AMF)。</returns>
    public static int GetAvailableEncoderMask()
    {
        // 注意：这里返回的是“当前机器运行时可用”的编码器。
        // 不能只用 avcodec_find_encoder_by_name 判断，因为那只能说明 FFmpeg 编译进了 encoder，
        // 并不代表当前机器有对应硬件/驱动/运行时。
        // 因此这里会做一次轻量 probe(avcodec_open2；QSV 还需要 hwdevice ctx)。

        FfmpegVectorsMinimalInit.EnsureInitialized();

        const int qp = 25;
        const int probeSoftW = 256;
        const int probeSoftH = 256;
        const int probeHwW = 4096;
        const int probeHwH = 4096;

        int mask = 0;
        // 位掩码(ABI)：bit0=保留, bit1=Intel(QSV), bit2=NVENC, bit3=AMF
        if (TryOpenHevcEncoder(probeHwW, probeHwH, qp, HevcEncoderKind.IntelQsv)) mask |= 2;
        if (TryOpenHevcEncoder(probeSoftW, probeSoftH, qp, HevcEncoderKind.Nvenc)) mask |= 4;
        if (TryOpenHevcEncoder(probeHwW, probeHwH, qp, HevcEncoderKind.Amf)) mask |= 8;
        return mask;
    }

    internal static bool ProbeEncoderKind(int width, int height, int qp, HevcEncoderKind kind)
    {
        if (!IsHardwareEncoderKind(kind)) return false;

        int w = width;
        int h = height;
        if (w <= 0 || h <= 0)
        {
            if (kind == HevcEncoderKind.Nvenc)
            {
                w = 256;
                h = 256;
            }
            else
            {
                w = 4096;
                h = 4096;
            }
        }

        int probeQp = qp <= 0 ? 25 : qp;
        return TryOpenHevcEncoder(w, h, probeQp, kind);
    }

    /// <summary>
    /// 将 <see cref="HevcEncoderKind"/> 映射到 FFmpeg encoder name(如 <c>hevc_qsv</c>)。
    /// </summary>
    /// <param name="kind">编码器类型。</param>
    /// <returns>FFmpeg encoder name。</returns>
    private static string EncoderKindToFfmpegName(HevcEncoderKind kind)
    {
        return kind switch
        {
            HevcEncoderKind.IntelQsv => "hevc_qsv",
            HevcEncoderKind.Nvenc => "hevc_nvenc",
            HevcEncoderKind.Amf => "hevc_amf",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), "不支持的编码器类型"),
        };
    }

    /// <summary>
    /// 判断某个 encoder 是否为硬件编码器(hardware encoder)。
    /// </summary>
    /// <param name="kind">编码器类型。</param>
    /// <returns>是硬件 encoder 则为 true。</returns>
    private static bool IsHardwareEncoderKind(HevcEncoderKind kind)
    {
        return kind is HevcEncoderKind.IntelQsv or HevcEncoderKind.Nvenc or HevcEncoderKind.Amf;
    }

    /// <summary>
    /// 为指定 encoder 设置“默认参数”。
    /// 
    /// 约定：
    /// - 不新增环境变量开关
    /// - 选项设置采用 best-effort：不支持的选项会被 FFmpeg 忽略
    /// - 当前更偏吞吐(throughput)优先，体积(bitrate/size)不作为首要目标
    /// </summary>
    /// <param name="ctx">FFmpeg codec context。</param>
    /// <param name="encoderName">FFmpeg encoder name。</param>
    /// <param name="qp">Quantizer(质量/体积权衡参数)。</param>
    private static void ApplyEncoderOptions(AVCodecContext* ctx, string encoderName, int qp)
    {
        if (ctx == null || ctx->priv_data == null) return;

        if (string.Equals(encoderName, "hevc_nvenc", StringComparison.OrdinalIgnoreCase))
        {
            _ = ffmpeg.av_opt_set(ctx->priv_data, "preset", "p1", 0);
            _ = ffmpeg.av_opt_set(ctx->priv_data, "rc", "constqp", 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "qp", qp, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "bf", 0, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "repeat_headers", 1, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "zerolatency", 1, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "rc-lookahead", 0, 0);
            return;
        }

        if (string.Equals(encoderName, "hevc_qsv", StringComparison.OrdinalIgnoreCase))
        {
            // 默认偏向吞吐优先(体积/画质不是首要目标)。
            // best-effort：不支持的选项会被 FFmpeg 忽略。
            _ = ffmpeg.av_opt_set(ctx->priv_data, "preset", "veryfast", 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "global_quality", qp, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "bf", 0, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "repeat_headers", 1, 0);

            // 降低 pipeline 的延迟/缓冲。
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "async_depth", 1, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "look_ahead_depth", 0, 0);

            // 倾向更简单的码控行为。
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "extbrc", 0, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "low_delay_brc", 0, 0);

            // 其他吞吐相关的参数。
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "rdo", 0, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "mbbrc", 0, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "dblk_idc", 2, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "gpb", 0, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "forced_idr", 1, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "load_plugin", 2, 0); // hevc_hw
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "pic_timing_sei", 0, 0);
            return;
        }

        if (string.Equals(encoderName, "hevc_amf", StringComparison.OrdinalIgnoreCase))
        {
            _ = ffmpeg.av_opt_set(ctx->priv_data, "usage", "lowlatency", 0);
            _ = ffmpeg.av_opt_set(ctx->priv_data, "quality", "speed", 0);
            _ = ffmpeg.av_opt_set(ctx->priv_data, "rc", "cqp", 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "qp_i", qp, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "qp_p", qp, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "bf", 0, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "repeat_headers", 1, 0);
            return;
        }

        _ = ffmpeg.av_opt_set_int(ctx->priv_data, "bf", 0, 0);
        _ = ffmpeg.av_opt_set_int(ctx->priv_data, "qp", qp, 0);
        _ = ffmpeg.av_opt_set_int(ctx->priv_data, "repeat_headers", 1, 0);
    }

    /// <summary>
    /// 尝试打开指定 HEVC encoder(用于运行时可用性 probe)。
    /// 
    /// QSV 特别说明：Windows 上 <c>av_hwdevice_ctx_create(QSV)</c> 在部分驱动组合中可能失败，
    /// 但 <c>hevc_qsv</c> 仍可能支持 system-memory NV12 输入，因此 probe 会优先尝试无 hwdevice 的 open。
    /// </summary>
    /// <param name="width">测试宽度。</param>
    /// <param name="height">测试高度。</param>
    /// <param name="qp">测试 QP。</param>
    /// <param name="kind">编码器类型。</param>
    /// <returns>成功打开返回 true；否则返回 false。</returns>
    private static bool TryOpenHevcEncoder(int width, int height, int qp, HevcEncoderKind kind)
    {
        string encoderName = string.Empty;
        AVCodec* enc = null;
        AVCodecContext* ctx = null;
        AVBufferRef* hwDeviceCtx = null;
        AVBufferRef* d3d11DeviceCtx = null;

        try
        {
            encoderName = EncoderKindToFfmpegName(kind);

            enc = ffmpeg.avcodec_find_encoder_by_name(encoderName);
            if (enc == null)
            {
                ProbeLog($"[probe] {encoderName}: encoder not found (avcodec_find_encoder_by_name returned null)");
                return false;
            }

            ctx = ffmpeg.avcodec_alloc_context3(enc);
            if (ctx == null) return false;

            ctx->width = width;
            ctx->height = height;
            ctx->time_base = new AVRational { num = 1, den = 1 };
            ctx->framerate = new AVRational { num = 1, den = 1 };
            // 本项目仅使用硬件 HEVC 编码器，输入统一使用 NV12。
            ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
            ctx->max_b_frames = 0;
            ctx->gop_size = kind == HevcEncoderKind.IntelQsv ? 1 : 2;

            const int AV_CODEC_FLAG_GLOBAL_HEADER = 1 << 22;
            ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;

            // Fast path for QSV on Windows: on some systems av_hwdevice_ctx_create(QSV) fails
            // (classic MFX session issues), but the hevc_qsv encoder can still be opened and used
            // with system-memory NV12 frames. Try that first to avoid slow adapter scanning.
            if (kind == HevcEncoderKind.IntelQsv)
            {
                ApplyEncoderOptions(ctx, encoderName, qp);
                // Prefer VDEnc (low_power=1) if available; fall back to low_power=0 for compatibility.
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "low_power", 1, 0);
                int openRcFast = ffmpeg.avcodec_open2(ctx, enc, null);
                if (openRcFast < 0)
                {
                    ProbeLog($"[probe] {encoderName}: avcodec_open2 without hw_device_ctx low_power=1 failed rc={openRcFast} ({TryFormatFfmpegError(openRcFast)}); retry low_power=0");
                    _ = ffmpeg.av_opt_set_int(ctx->priv_data, "low_power", 0, 0);
                    openRcFast = ffmpeg.avcodec_open2(ctx, enc, null);
                }

                if (openRcFast >= 0) return true;

                ProbeLog($"[probe] {encoderName}: avcodec_open2 without hw_device_ctx failed rc={openRcFast} ({TryFormatFfmpegError(openRcFast)}); trying hwdevice init");

                // Reset context and retry with hwdevice init path.
                var c0 = ctx;
                ffmpeg.avcodec_free_context(&c0);
                ctx = null;

                ctx = ffmpeg.avcodec_alloc_context3(enc);
                if (ctx == null) return false;

                ctx->width = width;
                ctx->height = height;
                ctx->time_base = new AVRational { num = 1, den = 1 };
                ctx->framerate = new AVRational { num = 1, den = 1 };
                ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
                ctx->max_b_frames = 0;
                ctx->gop_size = 1;
                ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
            }

            if (kind == HevcEncoderKind.IntelQsv)
            {
                AVBufferRef* devCtx = null;
                // Prefer explicit "hw" like ffmpeg CLI: -init_hw_device qsv:hw,...
                int hwRc = ffmpeg.av_hwdevice_ctx_create(&devCtx, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, "hw", null, 0);
                if (hwRc >= 0 && devCtx != null)
                {
                    hwDeviceCtx = devCtx;
                    ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hwDeviceCtx);
                }
                else
                {
                    // Some systems only succeed with hw_any.
                    AVBufferRef* devCtxAny = null;
                    int hwAnyRc = ffmpeg.av_hwdevice_ctx_create(&devCtxAny, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, "hw_any", null, 0);
                    if (hwAnyRc >= 0 && devCtxAny != null)
                    {
                        ProbeLog($"[probe] {encoderName}: av_hwdevice_ctx_create(QSV, hw_any) OK after hw failed rc={FormatRc(hwRc)} ({TryFormatFfmpegError(hwRc)})");
                        hwDeviceCtx = devCtxAny;
                        ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hwDeviceCtx);
                        goto QsvDeviceReady;
                    }

                    ProbeLog($"[probe] {encoderName}: av_hwdevice_ctx_create(QSV) failed rc={FormatRc(hwRc)} ({TryFormatFfmpegError(hwRc)}); hw_any rc={FormatRc(hwAnyRc)} ({TryFormatFfmpegError(hwAnyRc)}); trying explicit child device binding");

                    // Fallback strategy for Windows + QSV oneVPL issues (classic MFX session errors):
                    // Use FFmpeg QSV device options to explicitly bind QSV to a D3D11VA child device.
                    // This mirrors: -init_hw_device qsv:hw,child_device=<N>,child_device_type=d3d11va
                    bool derivedOk = false;

                    // First, try letting FFmpeg pick an Intel child device by vendor_id (0x8086)
                    // by specifying only child_device_type, but not child_device.
                    // This is closer to: -init_hw_device qsv:hw_any,child_device_type=d3d11va
                    foreach (string childType in new[] { "d3d11va", "dxva2" })
                    {
                        foreach (string deviceStr in new[] { "hw_any", "hw" })
                        {
                            AVDictionary* qsvOpts = null;
                            _ = ffmpeg.av_dict_set(&qsvOpts, "child_device_type", childType, 0);

                            AVBufferRef* qsv = null;
                            int qsvRc = ffmpeg.av_hwdevice_ctx_create(&qsv, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, deviceStr, qsvOpts, 0);
                            ffmpeg.av_dict_free(&qsvOpts);

                            if (qsvRc >= 0 && qsv != null)
                            {
                                ProbeLog($"[probe] {encoderName}: QSV create OK device={deviceStr}, child_device_type={childType}, child_device=(auto)");
                                hwDeviceCtx = qsv;
                                ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hwDeviceCtx);
                                derivedOk = true;
                                break;
                            }

                            ProbeLog($"[probe] {encoderName}: QSV create failed device={deviceStr}, child_device_type={childType}, child_device=(auto) rc={FormatRc(qsvRc)} ({TryFormatFfmpegError(qsvRc)})");
                        }

                        if (derivedOk) break;
                    }

                    if (derivedOk) goto QsvDeviceReady;

                    // Second, match CLI: -init_hw_device d3d11va=d3d11 (with Intel vendor preference),
                    // then -init_hw_device qsv=qsv@d3d11.
                    // This uses a pre-created D3D11VA device and derives QSV from it.
                    try
                    {
                        AVDictionary* d3dOpts = null;
                        _ = ffmpeg.av_dict_set(&d3dOpts, "vendor_id", "0x8086", 0);
                        AVBufferRef* d3d11 = null;
                        int d3dRc = ffmpeg.av_hwdevice_ctx_create(&d3d11, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, d3dOpts, 0);
                        ffmpeg.av_dict_free(&d3dOpts);

                        if (d3dRc >= 0 && d3d11 != null)
                        {
                            AVBufferRef* qsvDerived = null;
                            int derRc = ffmpeg.av_hwdevice_ctx_create_derived(&qsvDerived, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, d3d11, 0);
                            if (derRc >= 0 && qsvDerived != null)
                            {
                                ProbeLog($"[probe] {encoderName}: derived QSV from D3D11VA(Intel vendor) OK");
                                d3d11DeviceCtx = d3d11; // keep until finally
                                hwDeviceCtx = qsvDerived;
                                ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hwDeviceCtx);
                                derivedOk = true;
                            }
                            else
                            {
                                ProbeLog($"[probe] {encoderName}: derive QSV from D3D11VA(Intel vendor) failed rc={FormatRc(derRc)} ({TryFormatFfmpegError(derRc)})");
                                ffmpeg.av_buffer_unref(&d3d11);
                            }
                        }
                        else
                        {
                            ProbeLog($"[probe] {encoderName}: D3D11VA create (Intel vendor) failed rc={FormatRc(d3dRc)} ({TryFormatFfmpegError(d3dRc)})");
                        }
                    }
                    catch (Exception ex)
                    {
                        ProbeLog($"[probe] {encoderName}: exception while deriving via D3D11VA(Intel vendor): {ex}");
                    }

                    if (derivedOk) goto QsvDeviceReady;

                    // The per-adapter QSV probing can be very slow on some systems if done serially.
                    // Keep probe semantics, but parallelize adapter attempts and pick one successful device context.
                    int maxAdapters = 16;
                    var candidates = new List<(int Ord, int Adapter, string ChildType, string DeviceStr)>(maxAdapters * 4);
                    int ord = 0;
                    for (int adapter = 0; adapter < maxAdapters; adapter++)
                    {
                        foreach (string childType in new[] { "d3d11va", "dxva2" })
                        {
                            foreach (string deviceStr in new[] { "hw", "hw_any" })
                            {
                                candidates.Add((ord++, adapter, childType, deviceStr));
                            }
                        }
                    }

                    var successRefs = new ConcurrentBag<(int Ord, nint Ref, int Adapter, string ChildType, string DeviceStr)>();
                    int stop = 0;
                    int maxParallel = Math.Min(Environment.ProcessorCount, 8);
                    if (maxParallel <= 0) maxParallel = 1;

                    Parallel.ForEach(
                        candidates,
                        new ParallelOptions { MaxDegreeOfParallelism = maxParallel },
                        candidate =>
                        {
                            if (Interlocked.CompareExchange(ref stop, 0, 0) != 0) return;

                            try
                            {
                                AVDictionary* qsvOpts = null;
                                _ = ffmpeg.av_dict_set(&qsvOpts, "child_device_type", candidate.ChildType, 0);
                                _ = ffmpeg.av_dict_set(&qsvOpts, "child_device", candidate.Adapter.ToString(), 0);

                                AVBufferRef* qsv = null;
                                int qsvRc = ffmpeg.av_hwdevice_ctx_create(&qsv, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, candidate.DeviceStr, qsvOpts, 0);
                                ffmpeg.av_dict_free(&qsvOpts);

                                if (qsvRc < 0 || qsv == null)
                                {
                                    ProbeLog($"[probe] {encoderName}: QSV create failed device={candidate.DeviceStr}, child_device_type={candidate.ChildType}, child_device={candidate.Adapter} rc={FormatRc(qsvRc)} ({TryFormatFfmpegError(qsvRc)})");
                                    if (qsv != null)
                                    {
                                        ffmpeg.av_buffer_unref(&qsv);
                                    }
                                    return;
                                }

                                ProbeLog($"[probe] {encoderName}: QSV create OK device={candidate.DeviceStr}, child_device_type={candidate.ChildType}, child_device={candidate.Adapter}");
                                successRefs.Add((candidate.Ord, (nint)qsv, candidate.Adapter, candidate.ChildType, candidate.DeviceStr));
                                Interlocked.Exchange(ref stop, 1);
                            }
                            catch (Exception ex)
                            {
                                ProbeLog($"[probe] {encoderName}: exception while trying D3D11VA adapter={candidate.Adapter}: {ex}");
                            }
                        });

                    if (!successRefs.IsEmpty)
                    {
                        bool hasBest = false;
                        int bestOrd = int.MaxValue;
                        nint bestRef = 0;

                        foreach (var s in successRefs)
                        {
                            if (!hasBest || s.Ord < bestOrd)
                            {
                                hasBest = true;
                                bestOrd = s.Ord;
                                bestRef = s.Ref;
                            }
                        }

                        foreach (var s in successRefs)
                        {
                            if (s.Ref == bestRef) continue;
                            AVBufferRef* p = (AVBufferRef*)s.Ref;
                            ffmpeg.av_buffer_unref(&p);
                        }

                        if (hasBest && bestRef != 0)
                        {
                            hwDeviceCtx = (AVBufferRef*)bestRef;
                            ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hwDeviceCtx);
                            derivedOk = true;
                        }
                    }

                    if (!derivedOk)
                    {
                        // Some Windows driver/runtime combinations can use hevc_qsv without going through
                        // av_hwdevice_ctx_create(QSV) at all (system-memory NV12 input). In that case,
                        // we'll try opening the encoder without a hw_device_ctx.
                        ProbeLog($"[probe] {encoderName}: QSV hwdevice init failed; will try opening encoder without hw_device_ctx");
                    }
                }

            QsvDeviceReady: ;
            }

            ApplyEncoderOptions(ctx, encoderName, qp);

            int rc;
            if (string.Equals(encoderName, "hevc_qsv", StringComparison.OrdinalIgnoreCase))
            {
                // Prefer VDEnc (low_power=1) when supported; fall back to low_power=0.
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "low_power", 1, 0);
                rc = ffmpeg.avcodec_open2(ctx, enc, null);
                if (rc < 0)
                {
                    ProbeLog($"[probe] {encoderName}: avcodec_open2 low_power=1 failed rc={rc} ({TryFormatFfmpegError(rc)}); retry low_power=0");
                    _ = ffmpeg.av_opt_set_int(ctx->priv_data, "low_power", 0, 0);
                    rc = ffmpeg.avcodec_open2(ctx, enc, null);
                }
            }
            else
            {
                rc = ffmpeg.avcodec_open2(ctx, enc, null);
            }
            if (rc < 0)
            {
                ProbeLog($"[probe] {encoderName}: avcodec_open2 failed rc={rc} ({TryFormatFfmpegError(rc)})");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            ProbeLog($"[probe] {encoderName}: exception thrown during TryOpenHevcEncoder: {ex}");
            return false;
        }
        finally
        {
            if (ctx != null)
            {
                var c = ctx;
                ffmpeg.avcodec_free_context(&c);
            }

            if (hwDeviceCtx != null)
            {
                ffmpeg.av_buffer_unref(&hwDeviceCtx);
            }

            if (d3d11DeviceCtx != null)
            {
                ffmpeg.av_buffer_unref(&d3d11DeviceCtx);
            }
        }
    }

    /// <summary>
    /// HEVC still-image 编码器会话(session)。
    /// 
    /// 负责：
    /// - JPEG decode(FFmpeg MJPEG / TurboJPEG 可选路径)
    /// - Colorspace/format conversion(sws_scale)
    /// - HEVC encode(QSV/NVENC/AMF)
    /// - HEIC mux(grid tiling + hvcc/extradata)
    /// 
    /// 设计目标：
    /// - 以吞吐(throughput)优先
    /// - 尽量复用内部缓冲，减少 GC/分配
    /// - 对硬件 encoder(尤其 QSV)做 best-effort 调参；失败自动回退
    /// </summary>
    internal sealed unsafe class FfmpegImageHevcCodec : IDisposable
    {
        private const int HardwareMaxDimension = 8192;

        /// <summary>
        /// Parallel producer(sws/copy)每线程本地统计，用于最终 thread-safe 汇总。
        /// 
        /// 注意：这些是 work sum(工作量累加)，不是 wall time。
        /// </summary>
        private struct ProducerLocalState
        {
            public nint Sws;
            public long SwsTicks;
            public long CopyTicks;
            public long WallTicks;
            public int PartialTiles;
        }

        internal enum TilingMode
        {
            /// <summary>
            /// 除非为了成功编码(例如超过硬件最大分辨率)，否则不进行分块。
            /// </summary>
            Off = 0,

            /// <summary>
            /// 仅在需要分块才能成功编码时(硬件最大分辨率限制)才分块，使用配置的 tile 尺寸。
            /// </summary>
            Auto = 1,

            /// <summary>
            /// 始终进行分块(grid)，使用配置的 tile 尺寸。
            /// 用于复用固定尺寸的硬件编码器来处理任意尺寸的图片。
            /// </summary>
            Force = 2,
        }

        private int _tileWidth = 4096;
        private int _tileHeight = 4096;
        private TilingMode _tilingMode = TilingMode.Auto;

        /// <summary>
        /// 配置 tiling(grid)参数。
        /// 
        /// 说明：tile 尺寸会被强制对齐到偶数(YUV420/NV12 的 chroma 对齐要求)。
        /// </summary>
        /// <param name="tileWidth">Tile 宽度(会被对齐到偶数)。</param>
        /// <param name="tileHeight">Tile 高度(会被对齐到偶数)。</param>
        /// <param name="mode">Tiling 模式。</param>
        public void SetTiling(int tileWidth, int tileHeight, TilingMode mode)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileWidth);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileHeight);

            // 色度对齐：NV12/YUV420 都要求宽高为偶数。
            tileWidth &= ~1;
            tileHeight &= ~1;
            if (tileWidth <= 0 || tileHeight <= 0) throw new ArgumentOutOfRangeException(nameof(tileWidth), "Tile size must be >=2 and even");

            _tileWidth = tileWidth;
            _tileHeight = tileHeight;
            _tilingMode = mode;
        }

        private readonly int _qp;
        private readonly HevcEncoderKind _encoderKind;
        private readonly ManagedHeicMuxer _muxer = new();

        private long _nextPts;

        private AVPixelFormat _lastSwsSrcFmt = (AVPixelFormat)(-1);

        private AVCodecContext* _jpegDecCtx;
        private AVCodec* _jpegDec;
        private AVPacket* _jpegPkt;
        private AVFrame* _jpegFrame;

        private nint _tjDec; // TurboJPEG decompressor handle (tjhandle)

        // TurboJPEG decode buffers (reused to avoid large per-call allocations/GC)
        private byte[]? _tjY;
        private byte[]? _tjU;
        private byte[]? _tjV;
        private int _tjW;
        private int _tjH;
        private int _tjYStride;
        private int _tjCStride;
        private int _tjCh;

        private AVCodecContext* _hevcEncCtx;
        private AVCodec* _hevcEnc;
        private AVPacket* _hevcPkt;
        private AVBufferRef* _hwDeviceCtx; // QSV hardware device context (owned, freed in Dispose)

        private bool _qsvHwdeviceAttempted;
        private bool _qsvHwdeviceUnavailable;

        /// <summary>返回编码器期望的输入像素格式。本项目统一使用 NV12。</summary>
        private AVPixelFormat EncoderPixelFormat => AVPixelFormat.AV_PIX_FMT_NV12;

        private static bool IsHardwareHevcEncoderKind(HevcEncoderKind encoderKind) => encoderKind is HevcEncoderKind.Nvenc or HevcEncoderKind.Amf or HevcEncoderKind.IntelQsv;

        private readonly MemoryStream _hevcAnnexBStream = new(capacity: 256 * 1024);

        private SwsContext* _sws;
        private AVFrame* _yuvFrame;

        private readonly byte*[] _rawSrcData = new byte*[4];
        private readonly int[] _rawSrcStride = new int[4];

        private byte[]? _packedTileBuf;
        private int _packedTileStride;
        private int _packedTileHeight;

        /// <summary>
        /// 获取或创建一个可复用的 tile 临时 buffer(packed/intermediate)。
        /// 
        /// 目的：避免每张图/每个 tile 都分配大数组，降低 GC 压力。
        /// </summary>
        /// <param name="tileStride">每行字节数。</param>
        /// <param name="tileHeight">高度(行数)。</param>
        /// <returns>满足容量要求的 buffer。</returns>
        private byte[] GetOrCreatePackedTileBuffer(int tileStride, int tileHeight)
        {
            int len = checked(tileStride * tileHeight);
            if (_packedTileBuf == null || _packedTileBuf.Length < len || _packedTileStride != tileStride || _packedTileHeight != tileHeight)
            {
                _packedTileBuf = GC.AllocateUninitializedArray<byte>(len);
                _packedTileStride = tileStride;
                _packedTileHeight = tileHeight;
            }
            return _packedTileBuf;
        }

        // ---- Pipeline 编码辅助 ----
        // 不对每个 tile 做 Drain+Flush；而是把所有 tile 当作一个短“视频流”连续送入，
        // 过程中持续收包，最后统一 drain 一次。

        /// <summary>
        /// 将一个编码输出 packet 追加到目标 tile 的 byte[]。
        /// 
        /// 说明：这里用简单拼接(copy)实现，适合“每 tile packet 数量很小”的场景。
        /// </summary>
        /// <param name="dst">目标 tile 的累计数据(可能为 null)。</param>
        /// <param name="src">本次追加的 packet bytes。</param>
        private static void AppendPacket(ref byte[]? dst, byte[] src)
        {
            if (dst == null)
            {
                dst = src;
                return;
            }

            var combined = new byte[dst.Length + src.Length];
            Buffer.BlockCopy(dst, 0, combined, 0, dst.Length);
            Buffer.BlockCopy(src, 0, combined, dst.Length, src.Length);
            dst = combined;
        }

        /// <summary>
        /// 捕获 HEVC encoder extradata(通常是 hvcc / codec private data)。
        /// 
        /// 该数据会写入 HEIC container，用于 decoder 初始化。
        /// </summary>
        /// <param name="hvcc">缓存字段；如果为 null 且 extradata 存在则会填充。</param>
        private void CaptureHvccIfNeeded(ref byte[]? hvcc)
        {
            if (hvcc != null) return;
            if (_hevcEncCtx->extradata == null || _hevcEncCtx->extradata_size <= 0) return;

            hvcc = new byte[_hevcEncCtx->extradata_size];
            Marshal.Copy((nint)_hevcEncCtx->extradata, hvcc, 0, hvcc.Length);
        }

        /// <summary>
        /// 将本次收集到的 packet 列表依序分配回对应的 tile index。
        /// 
        /// 说明：pipeline 中用 <paramref name="pending"/> 维护“送入 encoder 的 tile 顺序”。
        /// encoder 输出 packet 的顺序与输入 frame 顺序一致，因此可以 FIFO 出队分配。
        /// </summary>
        /// <param name="pending">等待分配 packet 的 tile index 队列(FIFO)。</param>
        /// <param name="packets">本轮从 encoder 拉取到的 packet 列表。</param>
        /// <param name="packetsByTile">按 tile index 存储的输出 buffer。</param>
        private static void AppendPacketsToTiles(Queue<int> pending, List<byte[]> packets, byte[]?[] packetsByTile)
        {
            foreach (var pkt in packets)
            {
                int tileIndex = pending.Dequeue();
                AppendPacket(ref packetsByTile[tileIndex], pkt);
            }
        }

        /// <summary>
        /// QSV 专用 fast-finalize：尝试在不发送 EOF 的情况下，把剩余 packet 全部 drain 出来。
        /// 
        /// 背景：某些 QSV 驱动/路径在 <c>avcodec_send_frame(NULL)</c> 的 EOF drain + flush 后，
        /// 下一次 still-image batch 可能进入明显慢路径。若当前 batch 已经产出全部 packet，
        /// 直接 drain 一把即可“保持 session hot”。
        /// </summary>
        /// <param name="pending">待分配 packet 的 tile 队列。</param>
        /// <param name="tmpPackets">临时 packet 列表(会被清空并复用)。</param>
        /// <param name="packetsByTile">按 tile index 存储输出。</param>
        /// <param name="hvcc">hvcc 缓存引用；成功 finalize 时会确保已捕获。</param>
        /// <returns>成功 finalize 返回 true；否则返回 false(调用方应回退到 EOF drain)。</returns>
        private bool TryFinalizeQsvWithoutEof(Queue<int> pending, List<byte[]> tmpPackets, byte[]?[] packetsByTile, ref byte[]? hvcc)
        {
            if (_encoderKind != HevcEncoderKind.IntelQsv) return false;

            tmpPackets.Clear();
            PipelineDrainAvailablePackets(tmpPackets, "pipeline finalize");
            AppendPacketsToTiles(pending, tmpPackets, packetsByTile);

            if (pending.Count != 0) return false;

            CaptureHvccIfNeeded(ref hvcc);
            return true;
        }

        /// <summary>
        /// 从 encoder 读取当前“已就绪”的 packet(non-blocking drain)。
        /// 
        /// 读到 EAGAIN/EOF 即停止。
        /// </summary>
        /// <param name="packetList">输出 packet 列表(追加)。</param>
        /// <param name="stage">日志/错误上下文(stage label)。</param>
        private void PipelineDrainAvailablePackets(List<byte[]> packetList, string stage)
        {
            while (true)
            {
                int ret = ffmpeg.avcodec_receive_packet(_hevcEncCtx, _hevcPkt);
                if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF) break;
                ThrowIfError(ret, $"avcodec_receive_packet ({stage})");

                packetList.Add(new ReadOnlySpan<byte>(_hevcPkt->data, _hevcPkt->size).ToArray());
                ffmpeg.av_packet_unref(_hevcPkt);
            }
        }

        /// <summary>
        /// 发送一帧到 HEVC encoder，并收集“立刻可用”的 packet。
        /// 
        /// 注意：该方法不会发送 EOF(不会结束 session)，用于把多 tile 作为 video stream 方式连续送入。
        /// 
        /// 特别处理：部分 encoder(尤其 QSV)在内部队列满时会对 send_frame 返回 EAGAIN。
        /// 此时需要先 receive_packet 再重试 send，避免 pipeline 卡死。
        /// </summary>
        /// <param name="frame">要发送的 frame(必须是可写/有效的 AVFrame)。</param>
        /// <param name="packetList">输出 packet 列表(追加)。</param>
        private void PipelineSendFrame(AVFrame* frame, List<byte[]> packetList)
        {
            // 部分编码器(尤其 QSV)内部队列满时 send_frame 会返回 EAGAIN。
            // 这时先把可用 packet 收出来，再重试 send。
            const int MaxSendAttempts = 32;
            for (int attempt = 0; attempt < MaxSendAttempts; attempt++)
            {
                int sendRc = ffmpeg.avcodec_send_frame(_hevcEncCtx, frame);
                if (sendRc == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    PipelineDrainAvailablePackets(packetList, "pipeline");
                    continue;
                }

                if (sendRc == ffmpeg.AVERROR_EOF)
                {
                    // 部分编码器 drain 后可能进入“卡住的 EOF”状态。
                    // NVENC/QSV 一般 flush_buffers 可恢复，但 AMF 更常需要重建 encoder。
                    //
                    // To avoid corrupting output, only attempt recovery when we haven't produced any packets
                    // for this batch yet (i.e., likely an initial stale-EOF state).
                    if (packetList.Count != 0)
                    {
                        ThrowIfError(sendRc, "avcodec_send_frame (pipeline) returned EOF mid-stream");
                    }

                    if (_encoderKind is HevcEncoderKind.Amf or HevcEncoderKind.IntelQsv)
                        RecreateHevcEncoder(frame->width, frame->height);
                    else
                        ffmpeg.avcodec_flush_buffers(_hevcEncCtx);

                    continue;
                }

                ThrowIfError(sendRc, "avcodec_send_frame (pipeline)");
                break;
            }

            PipelineDrainAvailablePackets(packetList, "pipeline");
        }

        /// <summary>
        /// 完整 drain：发送 EOF(send_frame(NULL))并收集剩余 packet，然后 reset encoder。
        /// 
        /// - 对 NVENC/QSV：<c>avcodec_flush_buffers</c> 通常足够
        /// - 对 AMF：可能进入 EOF 卡死状态，需要重建 encoder(recreate)
        /// </summary>
        /// <param name="packetList">输出 packet 列表(追加)。</param>
        /// <param name="hvcc">hvcc 缓存引用；若尚未捕获则会捕获。</param>
        private void PipelineDrainAndReset(List<byte[]> packetList, ref byte[]? hvcc)
        {
            // Send EOF to drain. If the encoder queue is full, drain packets and retry.
            const int MaxDrainAttempts = 32;
            for (int attempt = 0; attempt < MaxDrainAttempts; attempt++)
            {
                int flushRc = ffmpeg.avcodec_send_frame(_hevcEncCtx, null);
                if (flushRc == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    PipelineDrainAvailablePackets(packetList, "pipeline drain");
                    continue;
                }

                if (flushRc != ffmpeg.AVERROR_EOF)
                {
                    ThrowIfError(flushRc, "avcodec_send_frame (pipeline drain)");
                }
                break;
            }

            PipelineDrainAvailablePackets(packetList, "pipeline drain");

            // Capture extradata (hvcc) if not yet captured.
            if (hvcc == null && _hevcEncCtx->extradata != null && _hevcEncCtx->extradata_size > 0)
            {
                hvcc = new byte[_hevcEncCtx->extradata_size];
                Marshal.Copy((nint)_hevcEncCtx->extradata, hvcc, 0, hvcc.Length);
            }

            // 部分编码器 drain 后可能进入 EOF 卡死状态，需要重建。
            if (_encoderKind is HevcEncoderKind.Amf)
            {
                RecreateHevcEncoder(_hevcEncCtx->width, _hevcEncCtx->height);
            }
            else
            {
                // NVENC / QSV: lightweight reset.
                ffmpeg.avcodec_flush_buffers(_hevcEncCtx);
            }
        }

        // ---- Parallel tile data structures ----

        /// <summary>
        /// Per-tile YUV data prepared in parallel by sws_scale.
        /// Stored as managed byte arrays.
        /// For YUV420P: Y + U + V planes concatenated.
        /// For NV12: Y + UV interleaved planes concatenated.
        /// </summary>
        private readonly struct TileYuvData(byte[] planeData, int ySize, int uvSize, int yStride, int uvStride, bool isNV12)
        {
            public readonly byte[] PlaneData = planeData;
            public readonly int YSize = ySize;
            public readonly int UVSize = uvSize; // For YUV420P this is U size (V size is same); for NV12 this is the full UV interleaved size
            public readonly int YStride = yStride;
            public readonly int UVStride = uvStride;
            public readonly bool IsNV12 = isNV12;
        }

        /// <summary>
        /// Copy a TileYuvData into an AVFrame. The frame must already be writable.
        /// Supports both YUV420P (3 planes) and NV12 (2 planes).
        /// </summary>
        private static void CopyTileYuvDataToFrame(in TileYuvData tile, AVFrame* dst)
        {
            int tileW = dst->width;
            int tileH = dst->height;
            int chromaH = (tileH + 1) / 2;

            fixed (byte* pSrc = tile.PlaneData)
            {
                // Y plane (same for both formats)
                for (int y = 0; y < tileH; y++)
                {
                    NativeMemory.Copy(pSrc + y * tile.YStride, dst->data[0] + y * dst->linesize[0], (nuint)tileW);
                }

                byte* pUV = pSrc + tile.YSize;

                if (tile.IsNV12)
                {
                    // NV12: UV interleaved in a single plane (data[1])
                    int uvWidth = tileW; // Full width because UV are interleaved
                    for (int y = 0; y < chromaH; y++)
                    {
                        NativeMemory.Copy(pUV + y * tile.UVStride, dst->data[1] + y * dst->linesize[1], (nuint)uvWidth);
                    }
                }
                else
                {
                    // YUV420P: Separate U and V planes (data[1] and data[2])
                    int chromaW = (tileW + 1) / 2;
                    for (int y = 0; y < chromaH; y++)
                    {
                        NativeMemory.Copy(pUV + y * tile.UVStride, dst->data[1] + y * dst->linesize[1], (nuint)chromaW);
                    }

                    byte* pV = pUV + tile.UVSize;
                    for (int y = 0; y < chromaH; y++)
                    {
                        NativeMemory.Copy(pV + y * tile.UVStride, dst->data[2] + y * dst->linesize[2], (nuint)chromaW);
                    }
                }
            }
        }

        /// <summary>
        /// 创建一个编码会话。
        /// 
        /// 说明：decoder/encoder/sws 等重资源采用 lazy init；适合复用同一个实例编码多张图片。
        /// </summary>
        /// <param name="qp">质量参数(Quantizer)。</param>
        /// <param name="encoderKind">要使用的 encoder 类型。</param>
        public FfmpegImageHevcCodec(int qp, HevcEncoderKind encoderKind)
        {
            _qp = qp <= 0 ? 25 : qp;
            _encoderKind = encoderKind;

            // JPEG decoder is initialized lazily (raw-only workloads should not pay for it).

            // HEVC encoder is initialized lazily in EnsureHevcEncoder.
            _hevcPkt = ffmpeg.av_packet_alloc();
            if (_hevcPkt == null) throw new OutOfMemoryException("av_packet_alloc (hevc)");
        }

        /// <summary>
        /// 确保 FFmpeg MJPEG decoder 已初始化并打开。
        /// 
        /// 选择 MJPEG 的原因：作为“兼容路径”(TurboJPEG 不可用/失败时回退)。
        /// 同时尽量开启 slice threading 提升 decode 吞吐。
        /// </summary>
        private void EnsureJpegDecoder()
        {
            if (_jpegDecCtx != null && ffmpeg.avcodec_is_open(_jpegDecCtx) != 0 && _jpegPkt != null && _jpegFrame != null)
                return;

            _jpegDec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_MJPEG);
            if (_jpegDec == null) throw new InvalidOperationException("MJPEG decoder not found in this FFmpeg build.");

            _jpegDecCtx = ffmpeg.avcodec_alloc_context3(_jpegDec);
            if (_jpegDecCtx == null) throw new OutOfMemoryException("avcodec_alloc_context3 (jpeg)");

            // Many large JPEG workloads are decode-bound. Try enabling FFmpeg threading.
            // If the MJPEG decoder doesn't support it, FFmpeg will effectively ignore it.
            _jpegDecCtx->thread_count = Math.Min(Environment.ProcessorCount, 16);
            _jpegDecCtx->thread_type = ffmpeg.FF_THREAD_SLICE;
            _jpegDecCtx->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;

            ThrowIfError(ffmpeg.avcodec_open2(_jpegDecCtx, _jpegDec, null), "avcodec_open2 (jpeg)");

            _jpegPkt = ffmpeg.av_packet_alloc();
            _jpegFrame = ffmpeg.av_frame_alloc();
            if (_jpegPkt == null || _jpegFrame == null) throw new OutOfMemoryException("av_packet_alloc/av_frame_alloc (jpeg)");
        }

        /// <summary>
        /// 确保 TurboJPEG 解码器句柄已初始化。
        /// 
        /// TurboJPEG 通常比 FFmpeg MJPEG decode 更快；失败时仍可回退到 FFmpeg decode。
        /// </summary>
        private void EnsureTurboJpeg()
        {
            if (_tjDec != 0) return;
            _tjDec = TurboJpegNative.tjInitDecompress();
            if (_tjDec == 0) throw new InvalidOperationException("tjInitDecompress failed");
        }

        /// <summary>
        /// 为 TurboJPEG YUV420 解码 fast-path 准备/复用输出 plane buffers。
        /// 
        /// TurboJPEG 的 <c>tjDecompressToYUVPlanes</c> 会写入调用方提供的 planes，本方法负责：
        /// - 根据目标尺寸计算 stride/chroma 尺寸
        /// - 复用/重新分配 _tjY/_tjU/_tjV
        /// </summary>
        /// <param name="width">输出宽度。</param>
        /// <param name="height">输出高度。</param>
        private void EnsureTurboJpegBuffers(int width, int height)
        {
            int cw = (width + 1) / 2;
            int ch = (height + 1) / 2;
            int yStride = width;
            int cStride = cw;

            if (_tjY != null && _tjU != null && _tjV != null && _tjW == width && _tjH == height && _tjYStride == yStride && _tjCStride == cStride && _tjCh == ch)
            {
                return;
            }

            _tjW = width;
            _tjH = height;
            _tjYStride = yStride;
            _tjCStride = cStride;
            _tjCh = ch;

            _tjY = GC.AllocateUninitializedArray<byte>(checked(_tjYStride * height));
            _tjU = GC.AllocateUninitializedArray<byte>(checked(_tjCStride * ch));
            _tjV = GC.AllocateUninitializedArray<byte>(checked(_tjCStride * ch));
        }

        /// <summary>
        /// 尝试用 TurboJPEG 走“极速路径”解码 JPEG → YUV420P planes。
        /// 
        /// 限制：为了简化与保证速度，目前只 fast-path 4:2:0 subsampling(TJSAMP_420)。
        /// 其它 subsampling(4:2:2 / 4:4:4 等)会返回 false，调用方应回退到 FFmpeg decode。
        /// </summary>
        /// <param name="jpegBytes">JPEG 原始 bytes(ReadOnlySpan)。</param>
        /// <param name="width">输出宽度。</param>
        /// <param name="height">输出高度。</param>
        /// <param name="yPlane">输出 Y plane buffer(复用内部数组)。</param>
        /// <param name="uPlane">输出 U plane buffer(复用内部数组)。</param>
        /// <param name="vPlane">输出 V plane buffer(复用内部数组)。</param>
        /// <param name="yStride">输出 Y stride。</param>
        /// <param name="cStride">输出 chroma stride(U/V)。</param>
        /// <returns>成功返回 true；失败返回 false(应回退 FFmpeg decode)。</returns>
        private bool TryDecodeJpegWithTurboJpeg(ReadOnlySpan<byte> jpegBytes, out int width, out int height, out byte[] yPlane, out byte[] uPlane, out byte[] vPlane, out int yStride, out int cStride)
        {
            width = 0;
            height = 0;
            yPlane = [];
            uPlane = [];
            vPlane = [];
            yStride = 0;
            cStride = 0;

            try
            {
                EnsureTurboJpeg();

                int w;
                int h;
                int subsamp;
                int colorspace;

                unsafe
                {
                    fixed (byte* pJpeg = &MemoryMarshal.GetReference(jpegBytes))
                    {
                        int rc = TurboJpegNative.tjDecompressHeader3(_tjDec, pJpeg, (nuint)jpegBytes.Length, &w, &h, &subsamp, &colorspace);
                        if (rc != 0) return false;

                        if ((TurboJpegNative.TjSubsample)subsamp != TurboJpegNative.TjSubsample.TJSAMP_420)
                        {
                            // Keep it simple: only fast-path 4:2:0. Other subsampling falls back to FFmpeg.
                            return false;
                        }

                        EnsureTurboJpegBuffers(w, h);
                        yPlane = _tjY!;
                        uPlane = _tjU!;
                        vPlane = _tjV!;
                        yStride = _tjYStride;
                        cStride = _tjCStride;

                        fixed (byte* pY = _tjY)
                        fixed (byte* pU = _tjU)
                        fixed (byte* pV = _tjV)
                        {
                            byte** planes = stackalloc byte*[3];
                            planes[0] = pY;
                            planes[1] = pU;
                            planes[2] = pV;

                            int* strides = stackalloc int[3];
                            strides[0] = _tjYStride;
                            strides[1] = _tjCStride;
                            strides[2] = _tjCStride;

                            int flags = TurboJpegNative.TJFLAG_FASTDCT | TurboJpegNative.TJFLAG_FASTUPSAMPLE;
                            rc = TurboJpegNative.tjDecompressToYUVPlanes(_tjDec, pJpeg, (nuint)jpegBytes.Length, planes, w, strides, h, flags);
                            if (rc != 0) return false;
                        }
                    }
                }

                width = w;
                height = h;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 将 JPEG bytes 编码为 HEIC bytes(内存输出)。
        /// 
        /// 路径：优先 TurboJPEG decode(仅 4:2:0)，否则回退 FFmpeg MJPEG decode。
        /// 根据尺寸/encoder 限制可能自动启用 tiling(grid)。
        /// </summary>
        /// <param name="jpegBytes">JPEG bytes。</param>
        /// <returns>HEIC container bytes。</returns>
        public byte[] ConvertJpegToHeicBytes(byte[] jpegBytes)
        {
            return ConvertJpegToHeicBytes(jpegBytes.AsSpan());
        }

        /// <summary>
        /// 将 JPEG bytes 编码为 HEIC bytes(Span 输入)。
        /// </summary>
        /// <param name="jpegBytes">JPEG bytes(ReadOnlySpan)。</param>
        /// <returns>HEIC container bytes。</returns>
        public byte[] ConvertJpegToHeicBytes(ReadOnlySpan<byte> jpegBytes)
        {
            if (jpegBytes.Length == 0) throw new ArgumentException("jpegBytes is empty", nameof(jpegBytes));
            int width;
            int height;
            AVPixelFormat srcFmt;
            int yStride = 0;
            int cStride = 0;

            if (TryDecodeJpegWithTurboJpeg(jpegBytes, out width, out height, out var y, out var u, out var v, out yStride, out cStride))
            {
                fixed (byte* pY = y)
                fixed (byte* pU = u)
                fixed (byte* pV = v)
                {
                    AVFrame* tmp = ffmpeg.av_frame_alloc();
                    if (tmp == null) throw new OutOfMemoryException("av_frame_alloc (turbojpeg wrapper)");

                    try
                    {
                        tmp->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
                        tmp->width = width;
                        tmp->height = height;
                        tmp->data[0] = pY;
                        tmp->data[1] = pU;
                        tmp->data[2] = pV;
                        tmp->linesize[0] = yStride;
                        tmp->linesize[1] = cStride;
                        tmp->linesize[2] = cStride;
                        srcFmt = AVPixelFormat.AV_PIX_FMT_YUV420P;

                        byte[] bytes;
                        if (ShouldUseTiling(width, height))
                        {
                            int estimated = EstimateHeifBytes(width, height);
                            using var writer = new PooledBufferHeifWriter(initialCapacity: estimated);
                            ConvertDecodedFrameToHeicToWriterTiled(tmp, width, height, srcFmt, writer);
                            bytes = writer.ToArray();
                        }
                        else
                        {
                            EnsureYuvFrameOnly(width, height);
                            EnsureHevcEncoder(width, height);
                            ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");
                            CopyYuv420ToEncoderFrame(tmp->data[0], tmp->linesize[0], tmp->data[1], tmp->linesize[1], tmp->data[2], tmp->linesize[2], width, height);
                            _yuvFrame->pts = _nextPts++;
                            _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                            byte[]? hvccTmp = null;
                            var hevcTmp = EncodeSingleFrameToAnnexBToMemory(_yuvFrame, ref hvccTmp);
                            bytes = _muxer.MuxToHeicBytes(hevcTmp, width, height, hvccTmp);
                        }
                        return bytes;
                    }
                    finally
                    {
                        var f = tmp;
                        ffmpeg.av_frame_free(&f);
                    }
                }
            }

            EnsureJpegDecoder();
            DecodeJpegToFrame(jpegBytes);

            width = _jpegFrame->width;
            height = _jpegFrame->height;
            srcFmt = (AVPixelFormat)_jpegFrame->format;

            if (ShouldUseTiling(width, height))
            {
                int estimated = EstimateHeifBytes(width, height);
                using var writer = new PooledBufferHeifWriter(initialCapacity: estimated);
                ConvertDecodedFrameToHeicToWriterTiled(_jpegFrame, width, height, srcFmt, writer);
                var bytes = writer.ToArray();
                return bytes;
            }

            EnsureSwsAndYuvFrame(width, height, srcFmt);
            EnsureHevcEncoder(width, height);

            // Convert to YUV420P
            ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");
            ffmpeg.sws_scale(
                _sws,
                _jpegFrame->data,
                _jpegFrame->linesize,
                0,
                height,
                _yuvFrame->data,
                _yuvFrame->linesize);

            _yuvFrame->pts = _nextPts++;
            _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

            byte[]? hvcc = null;
            var hevc = EncodeSingleFrameToAnnexBToMemory(_yuvFrame, ref hvcc);

            var outBytes = _muxer.MuxToHeicBytes(hevc, width, height, hvcc);
            return outBytes;
        }

        /// <summary>
        /// 将 JPEG 编码为 HEIC，并写入到 <see cref="IHeifWriter"/>(streaming output)。
        /// 
        /// decode 策略：
        /// - 优先 TurboJPEG(仅 4:2:0 subsampling，速度优先)
        /// - 否则回退 FFmpeg MJPEG decoder
        /// 
        /// encode 策略：
        /// - 小图：单帧 encode + mux
        /// - 大图/硬件限制：自动 tiling(grid)+ mux
        /// </summary>
        /// <param name="jpegBytes">JPEG bytes。</param>
        /// <param name="writer">输出 writer(由调用方提供并管理生命周期)。</param>
        /// <returns>写入的 HEIC bytes 数。</returns>
        public long ConvertJpegToHeicToWriter(ReadOnlySpan<byte> jpegBytes, IHeifWriter writer)
        {
            if (jpegBytes.Length == 0) throw new ArgumentException("jpegBytes is empty", nameof(jpegBytes));
            ArgumentNullException.ThrowIfNull(writer);

            int width;
            int height;
            AVPixelFormat srcFmt;

            if (TryDecodeJpegWithTurboJpeg(jpegBytes, out width, out height, out var y, out var u, out var v, out int yStride, out int cStride))
            {
                fixed (byte* pY = y)
                fixed (byte* pU = u)
                fixed (byte* pV = v)
                {
                    AVFrame* tmp = ffmpeg.av_frame_alloc();
                    if (tmp == null) throw new OutOfMemoryException("av_frame_alloc (turbojpeg wrapper)");

                    try
                    {
                        tmp->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
                        tmp->width = width;
                        tmp->height = height;
                        tmp->data[0] = pY;
                        tmp->data[1] = pU;
                        tmp->data[2] = pV;
                        tmp->linesize[0] = yStride;
                        tmp->linesize[1] = cStride;
                        tmp->linesize[2] = cStride;
                        srcFmt = AVPixelFormat.AV_PIX_FMT_YUV420P;

                        if (ShouldUseTiling(width, height))
                        {
                            long written = ConvertDecodedFrameToHeicToWriterTiled(tmp, width, height, srcFmt, writer);
                            return written;
                        }

                        EnsureYuvFrameOnly(width, height);
                        EnsureHevcEncoder(width, height);
                        ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");
                        CopyYuv420ToEncoderFrame(tmp->data[0], tmp->linesize[0], tmp->data[1], tmp->linesize[1], tmp->data[2], tmp->linesize[2], width, height);
                        _yuvFrame->pts = _nextPts++;
                        _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                        byte[]? hvccTmp2 = null;
                        var hevcTmp2 = EncodeSingleFrameToAnnexBToMemory(_yuvFrame, ref hvccTmp2);
                        long written2 = _muxer.MuxToHeicToWriter(hevcTmp2, width, height, hvccTmp2, writer);
                        return written2;
                    }
                    finally
                    {
                        var f = tmp;
                        ffmpeg.av_frame_free(&f);
                    }
                }
            }

            EnsureJpegDecoder();
            DecodeJpegToFrame(jpegBytes);

            width = _jpegFrame->width;
            height = _jpegFrame->height;
            srcFmt = (AVPixelFormat)_jpegFrame->format;

            if (ShouldUseTiling(width, height))
            {
                long written = ConvertDecodedFrameToHeicToWriterTiled(_jpegFrame, width, height, srcFmt, writer);
                return written;
            }

            EnsureSwsAndYuvFrame(width, height, srcFmt);
            EnsureHevcEncoder(width, height);

            ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");
            ffmpeg.sws_scale(
                _sws,
                _jpegFrame->data,
                _jpegFrame->linesize,
                0,
                height,
                _yuvFrame->data,
                _yuvFrame->linesize);

            _yuvFrame->pts = _nextPts++;
            _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

            byte[]? hvcc = null;
            var hevc = EncodeSingleFrameToAnnexBToMemory(_yuvFrame, ref hvcc);

            long outWritten = _muxer.MuxToHeicToWriter(hevc, width, height, hvcc, writer);
            return outWritten;
        }

        /// <summary>
        /// 将 raw YUV420P planes(Y/U/V)编码为 HEIC，并写入 <see cref="IHeifWriter"/>。
        /// 
        /// 说明：输入指针由调用方管理生命周期；本方法在调用期间同步读取，不会缓存指针。
        /// 当尺寸过大或硬件 encoder 有最大分辨率限制时，会自动走 tiling(grid)路径。
        /// </summary>
        /// <param name="y">Y plane 指针。</param>
        /// <param name="yStride">Y stride(bytes per row)。</param>
        /// <param name="u">U plane 指针。</param>
        /// <param name="v">V plane 指针。</param>
        /// <param name="cStride">Chroma stride(U/V)。</param>
        /// <param name="width">图像宽度。</param>
        /// <param name="height">图像高度。</param>
        /// <param name="writer">输出 writer。</param>
        /// <returns>写入的 HEIC bytes 数。</returns>
        public long ConvertYuv420pToHeicToWriter(byte* y, int yStride, byte* u, byte* v, int cStride, int width, int height, IHeifWriter writer)
        {
            if (y == null) throw new ArgumentNullException(nameof(y));
            if (u == null) throw new ArgumentNullException(nameof(u));
            if (v == null) throw new ArgumentNullException(nameof(v));
            if (yStride <= 0) throw new ArgumentOutOfRangeException(nameof(yStride));
            if (cStride <= 0) throw new ArgumentOutOfRangeException(nameof(cStride));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentNullException.ThrowIfNull(writer);

            AVFrame* tmp = ffmpeg.av_frame_alloc();
            if (tmp == null) throw new OutOfMemoryException("av_frame_alloc (yuv420 wrapper)");

            try
            {
                tmp->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
                tmp->width = width;
                tmp->height = height;
                tmp->data[0] = y;
                tmp->data[1] = u;
                tmp->data[2] = v;
                tmp->linesize[0] = yStride;
                tmp->linesize[1] = cStride;
                tmp->linesize[2] = cStride;

                if (ShouldUseTiling(width, height))
                {
                    return ConvertDecodedFrameToHeicToWriterTiled(tmp, width, height, AVPixelFormat.AV_PIX_FMT_YUV420P, writer);
                }

                EnsureYuvFrameOnly(width, height);
                EnsureHevcEncoder(width, height);

                ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");
                CopyYuv420ToEncoderFrame(y, yStride, u, cStride, v, cStride, width, height);
                _yuvFrame->pts = _nextPts++;
                _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                byte[]? hvcc = null;
                var hevc = EncodeSingleFrameToAnnexBToMemory(_yuvFrame, ref hvcc);
                return _muxer.MuxToHeicToWriter(hevc, width, height, hvcc, writer);
            }
            finally
            {
                var f = tmp;
                ffmpeg.av_frame_free(&f);
            }
        }

        /// <summary>
        /// 将 raw 像素(如 BGRA/RGBA 等，由 <paramref name="srcFmt"/> 指定)编码为 HEIC bytes。
        /// 
        /// 说明：
        /// - 需要通过 sws_scale 转换到 encoder 目标像素格式(硬件通常为 NV12)
        /// - 对大图可能自动 tiling(grid)以复用固定大小的硬件 encoder
        /// </summary>
        /// <param name="src">源像素指针(packed)。</param>
        /// <param name="srcStride">源 stride(可为负，表示倒序)。</param>
        /// <param name="width">宽度。</param>
        /// <param name="height">高度。</param>
        /// <param name="srcFmt">源像素格式(FFmpeg AVPixelFormat)。</param>
        /// <returns>HEIC bytes。</returns>
        public byte[] ConvertRawToHeicBytes(byte* src, int srcStride, int width, int height, AVPixelFormat srcFmt)
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentOutOfRangeException.ThrowIfZero(srcStride);

            if (ShouldUseTiling(width, height))
            {
                int estimated = EstimateHeifBytes(width, height);
                using var writer = new PooledBufferHeifWriter(initialCapacity: estimated);
                ConvertRawToHeicToWriterTiled(src, srcStride, width, height, srcFmt, writer);
                return writer.ToArray();
            }

            EnsureSwsAndYuvFrame(width, height, srcFmt);
            EnsureHevcEncoder(width, height);

            ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");

            _rawSrcData[0] = src;
            _rawSrcData[1] = null;
            _rawSrcData[2] = null;
            _rawSrcData[3] = null;
            _rawSrcStride[0] = srcStride;
            _rawSrcStride[1] = 0;
            _rawSrcStride[2] = 0;
            _rawSrcStride[3] = 0;

            ffmpeg.sws_scale(
                _sws,
                _rawSrcData,
                _rawSrcStride,
                0,
                height,
                _yuvFrame->data,
                _yuvFrame->linesize);

            _yuvFrame->pts = _nextPts++;
            _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

            byte[]? hvcc = null;
            var hevc = EncodeSingleFrameToAnnexBToMemory(_yuvFrame, ref hvcc);
            return _muxer.MuxToHeicBytes(hevc, width, height, hvcc);
        }

        /// <summary>
        /// 估算 HEIC 输出大小，用于给 <see cref="PooledBufferHeifWriter"/> 预分配 initialCapacity。
        /// 
        /// 注意：这是非常粗略的估算(heuristic)。目标是减少 buffer 扩容次数，
        /// 而不是精确预测文件大小。
        /// </summary>
        /// <param name="width">宽度。</param>
        /// <param name="height">高度。</param>
        /// <returns>建议的初始容量(bytes)。</returns>
        private static int EstimateHeifBytes(int width, int height)
        {
            // Extremely rough: HEVC still-image payloads are typically much smaller than raw.
            // Provide a decent starting point to avoid repeated growth for common sizes.
            long pixels = (long)width * height;
            long estimate = pixels / 4; // ~0.25 bytes per pixel starting point
            if (estimate < 64 * 1024) estimate = 64 * 1024;
            if (estimate > 8L * 1024 * 1024) estimate = 8L * 1024 * 1024;
            return (int)estimate;
        }

        /// <summary>
        /// 将 raw packed pixels 编码为 HEIC，并写入 <see cref="IHeifWriter"/>。
        /// 
        /// 说明：
        /// - 会通过 sws_scale 转换到 encoder 需要的像素格式(硬件一般 NV12)。
        /// - 可能自动启用 tiling(grid)以规避硬件 encoder 最大分辨率限制。
        /// - 该方法同步执行；输入指针需在调用期间保持有效。
        /// </summary>
        /// <param name="src">源像素指针。</param>
        /// <param name="srcStride">源 stride(bytes per row，可为负)。</param>
        /// <param name="width">宽度。</param>
        /// <param name="height">高度。</param>
        /// <param name="srcFmt">源像素格式。</param>
        /// <param name="writer">输出 writer。</param>
        /// <returns>写入的 bytes 数。</returns>
        public long ConvertRawToHeicToWriter(byte* src, int srcStride, int width, int height, AVPixelFormat srcFmt, IHeifWriter writer)
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentOutOfRangeException.ThrowIfZero(srcStride);
            ArgumentNullException.ThrowIfNull(writer);

            if (ShouldUseTiling(width, height))
            {
                return ConvertRawToHeicToWriterTiled(src, srcStride, width, height, srcFmt, writer);
            }

            EnsureSwsAndYuvFrame(width, height, srcFmt);
            EnsureHevcEncoder(width, height);

            ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");

            _rawSrcData[0] = src;
            _rawSrcData[1] = null;
            _rawSrcData[2] = null;
            _rawSrcData[3] = null;
            _rawSrcStride[0] = srcStride;
            _rawSrcStride[1] = 0;
            _rawSrcStride[2] = 0;
            _rawSrcStride[3] = 0;

            ffmpeg.sws_scale(
                _sws,
                _rawSrcData,
                _rawSrcStride,
                0,
                height,
                _yuvFrame->data,
                _yuvFrame->linesize);

            _yuvFrame->pts = _nextPts++;
            _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

            byte[]? hvcc = null;
            var hevc = EncodeSingleFrameToAnnexBToMemory(_yuvFrame, ref hvcc);
            return _muxer.MuxToHeicToWriter(hevc, width, height, hvcc, writer);
        }

        /// <summary>
        /// 将带 alpha 的 raw packed pixels 编码为 HEIC(color + alpha)。
        /// 
        /// 注意：JPEG 输入没有 alpha；此 API 仅支持 RGBA/BGRA。
        /// alpha 可能作为 HEIC 的 auxiliary image 存储(由 muxer 实现决定)。
        /// </summary>
        /// <param name="src">源像素指针(RGBA/BGRA)。</param>
        /// <param name="srcStride">源 stride。</param>
        /// <param name="width">宽度。</param>
        /// <param name="height">高度。</param>
        /// <param name="srcFmt">源格式(必须 RGBA/BGRA)。</param>
        /// <param name="writer">输出 writer。</param>
        /// <returns>写入的 bytes 数。</returns>
        public long ConvertRawToHeicToWriterWithAlpha(byte* src, int srcStride, int width, int height, AVPixelFormat srcFmt, IHeifWriter writer)
        {
            return ConvertRawToHeicToWriterWithAlpha(src, srcStride, width, height, srcFmt, writer, premultipliedAlpha: false);
        }

        /// <summary>
        /// 将带 alpha 的 raw packed pixels 编码为 HEIC(可指定 alpha 是否预乘 premultiplied)。
        /// 
        /// 约定：
        /// - 当 <paramref name="premultipliedAlpha"/> 为 true 时，alpha plane 代表预乘 alpha 的语义；
        ///   调用方必须保证输入确实是 premultiplied。
        /// - 本方法会把 color/alpha 分离并分别编码，再由 muxer 组合。
        /// </summary>
        /// <param name="src">源像素指针(RGBA/BGRA)。</param>
        /// <param name="srcStride">源 stride。</param>
        /// <param name="width">宽度。</param>
        /// <param name="height">高度。</param>
        /// <param name="srcFmt">源格式(必须 RGBA/BGRA)。</param>
        /// <param name="writer">输出 writer。</param>
        /// <param name="premultipliedAlpha">是否预乘 alpha。</param>
        /// <returns>写入的 bytes 数。</returns>
        public long ConvertRawToHeicToWriterWithAlpha(byte* src, int srcStride, int width, int height, AVPixelFormat srcFmt, IHeifWriter writer, bool premultipliedAlpha)
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentOutOfRangeException.ThrowIfZero(srcStride);
            ArgumentNullException.ThrowIfNull(writer);

            // JPEG has no alpha; we only support alpha for packed RGBA/BGRA inputs.
            if (srcFmt != AVPixelFormat.AV_PIX_FMT_RGBA && srcFmt != AVPixelFormat.AV_PIX_FMT_BGRA)
            {
                throw new ArgumentOutOfRangeException(nameof(srcFmt), "Alpha is only supported for RGBA/BGRA inputs.");
            }

            if (ShouldUseTiling(width, height))
            {
                return ConvertRawToHeicToWriterTiledWithAlpha(src, srcStride, width, height, srcFmt, writer, premultipliedAlpha);
            }

            EnsureSwsAndYuvFrame(width, height, srcFmt);
            EnsureHevcEncoder(width, height);

            // ---- Encode color (drop alpha)
            ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");

            _rawSrcData[0] = src;
            _rawSrcData[1] = null;
            _rawSrcData[2] = null;
            _rawSrcData[3] = null;
            _rawSrcStride[0] = srcStride;
            _rawSrcStride[1] = 0;
            _rawSrcStride[2] = 0;
            _rawSrcStride[3] = 0;

            ffmpeg.sws_scale(_sws, _rawSrcData, _rawSrcStride, 0, height, _yuvFrame->data, _yuvFrame->linesize);

            _yuvFrame->pts = _nextPts++;
            _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

            byte[]? hvcc = null;
            var colorHevc = EncodeSingleFrameToAnnexB(_yuvFrame, ref hvcc);

            // ---- Encode alpha as a separate HEVC image (dummy chroma), like libheif does.
            ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable (alpha)");

            int absStride = Math.Abs(srcStride);
            int alphaOffset = 3; // RGBA/BGRA both have A at byte offset 3.

            byte* dstY = _yuvFrame->data[0];
            int dstYStride = _yuvFrame->linesize[0];

            for (int y = 0; y < height; y++)
            {
                int srcY = srcStride >= 0 ? y : (height - 1 - y);
                byte* pSrcRow = src + checked(srcY * absStride);
                byte* pDstRow = dstY + checked(y * dstYStride);

                for (int x = 0; x < width; x++)
                {
                    pDstRow[x] = pSrcRow[checked(x * 4 + alphaOffset)];
                }
            }

            int chromaW = (width + 1) / 2;
            int chromaH = (height + 1) / 2;
            FillPlane(_yuvFrame->data[1], _yuvFrame->linesize[1], chromaW, chromaH, 128);
            FillPlane(_yuvFrame->data[2], _yuvFrame->linesize[2], chromaW, chromaH, 128);

            _yuvFrame->pts = _nextPts++;
            _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

            var alphaHevc = EncodeSingleFrameToAnnexB(_yuvFrame, ref hvcc);

            return _muxer.MuxToHeicToWriterWithAlpha(colorHevc, alphaHevc, width, height, hvcc, hvcc, writer, premultipliedAlpha);
        }

        /// <summary>
        /// Tiling(grid)+ Alpha 的 raw → HEIC 编码路径。
        /// 
        /// 适用场景：
        /// - 图像尺寸较大，需要切成多个 tile 才能在固定大小的硬件 encoder 上编码
        /// - 同时需要输出 alpha auxiliary image
        /// 
        /// 实现要点：
        /// - 每个 tile 会分别编码 color 与 alpha(取 A 通道并编码为灰度)
        /// - 最终由 muxer 组合为带 alpha 的 HEIC
        /// - pipeline 采用 producer/consumer 模型：producer 并行准备 tile frame，consumer 串行送入 encoder
        /// </summary>
        /// <param name="src">源像素指针(RGBA/BGRA)。</param>
        /// <param name="srcStride">源 stride(可为负)。</param>
        /// <param name="width">宽度。</param>
        /// <param name="height">高度。</param>
        /// <param name="srcFmt">源像素格式(仅 RGBA/BGRA)。</param>
        /// <param name="writer">输出 writer。</param>
        /// <param name="premultipliedAlpha">alpha 是否预乘(premultiplied)。</param>
        /// <returns>写入 bytes 数。</returns>
        private long ConvertRawToHeicToWriterTiledWithAlpha(byte* src, int srcStride, int width, int height, AVPixelFormat srcFmt, IHeifWriter writer, bool premultipliedAlpha)
        {
            // Only RGBA/BGRA supported here.
            if (srcFmt != AVPixelFormat.AV_PIX_FMT_RGBA && srcFmt != AVPixelFormat.AV_PIX_FMT_BGRA)
                throw new ArgumentOutOfRangeException(nameof(srcFmt), "Alpha tiling only supports RGBA/BGRA");

            const int bytesPerPixel = 4;

            GetEffectiveTileSize(width, height, out int tileW, out int tileH);

            int cols = (width + tileW - 1) / tileW;
            int rows = (height + tileH - 1) / tileH;

            if (cols > 256 || rows > 256)
            {
                throw new InvalidOperationException($"Image too large for grid tiling with {tileW}x{tileH}: tiles={cols}x{rows} exceeds 256x256");
            }
            EnsureHevcEncoder(tileW, tileH);

            int tileStride = checked(tileW * bytesPerPixel);
            int tileCount = checked(cols * rows);
            int absSrcStride = Math.Abs(srcStride);
            int alphaOffset = 3; // RGBA/BGRA

            int chromaH = (tileH + 1) / 2;
            AVPixelFormat dstFmt = EncoderPixelFormat;
            bool isNV12 = dstFmt == AVPixelFormat.AV_PIX_FMT_NV12;

            byte[]? hvcc = null;

            static void EnsureAllPacketsPresent(byte[][] packets, int tileCount)
            {
                // 验证 pipeline 是否为每个 tile 都生成了输出；缺失通常意味着 encoder/mux 逻辑异常。
                for (int i = 0; i < tileCount; i++)
                {
                    if (packets[i] == null) throw new InvalidOperationException($"Pipeline: missing HEVC packet for tile {i}/{tileCount}");
                }
            }

            byte[][] RunEncodePipeline(Func<int, nint> produceFrame)
            {
                // 通用 pipeline：producer 负责生产 AVFrame*(每个 tile 一帧)，consumer 串行送入 encoder。
                var packetsByTile = new byte[tileCount][];
                using var queue = new BlockingCollection<(int TileIndex, nint Frame)>(boundedCapacity: Math.Min(tileCount, 4));

                Exception? consumerEx = null;
                var consumer = Task.Run(() =>
                {
                    try
                    {
                        var pending = new Queue<int>(capacity: tileCount);
                        var tmpPackets = new List<byte[]>(capacity: 4);

                        foreach (var item in queue.GetConsumingEnumerable())
                        {
                            pending.Enqueue(item.TileIndex);

                            AVFrame* frame = (AVFrame*)item.Frame;
                            if (frame == null) throw new InvalidOperationException("Pipeline consumer received null frame");
                            frame->pts = _nextPts++;
                            frame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

                            tmpPackets.Clear();
                            PipelineSendFrame(frame, tmpPackets);
                            ffmpeg.av_frame_free(&frame);

                            foreach (var pkt in tmpPackets)
                            {
                                int tileIndex = pending.Dequeue();
                                AppendPacket(ref packetsByTile[tileIndex], pkt);
                            }
                        }

                        tmpPackets.Clear();
                        PipelineDrainAndReset(tmpPackets, ref hvcc);
                        foreach (var pkt in tmpPackets)
                        {
                            int tileIndex = pending.Dequeue();
                            AppendPacket(ref packetsByTile[tileIndex], pkt);
                        }

                        if (pending.Count != 0)
                            throw new InvalidOperationException($"Pipeline: encoder produced fewer packets than frames (pending={pending.Count})");
                    }
                    catch (Exception ex)
                    {
                        consumerEx = ex;
                    }
                });

                try
                {
                    Parallel.For(0, tileCount, tileIndex =>
                    {
                        nint frame = produceFrame(tileIndex);
                        queue.Add((tileIndex, frame));
                    });
                }
                finally
                {
                    queue.CompleteAdding();
                    consumer.Wait();
                }

                if (consumerEx != null) throw consumerEx;
                EnsureAllPacketsPresent(packetsByTile, tileCount);
                return packetsByTile;
            }

            // ---- Color pass: sws_scale → encode ----
            byte[][] colorPacketsByTile = RunEncodePipeline(tileIndex =>
            {
                int ty = tileIndex / cols;
                int tx = tileIndex % cols;
                int srcX0 = tx * tileW;
                int srcY0 = ty * tileH;

                int copyW = Math.Min(tileW, Math.Max(0, width - srcX0));
                int copyH = Math.Min(tileH, Math.Max(0, height - srcY0));

                SwsContext* localSws = ffmpeg.sws_getContext(
                    tileW, tileH, srcFmt,
                    tileW, tileH, dstFmt,
                    (int)SwsFlags.SWS_POINT, null, null, null);
                if (localSws == null) throw new InvalidOperationException("sws_getContext failed (parallel alpha tile)");

                AVFrame* colorFrame = null;
                try
                {
                    colorFrame = ffmpeg.av_frame_alloc();
                    if (colorFrame == null) throw new OutOfMemoryException("av_frame_alloc (color tile)");
                    colorFrame->format = (int)dstFmt;
                    colorFrame->width = tileW;
                    colorFrame->height = tileH;
                    ThrowIfError(ffmpeg.av_frame_get_buffer(colorFrame, 32), "av_frame_get_buffer (color tile)");

                    if (copyW == tileW && copyH == tileH)
                    {
                        int xByteOffset = checked(srcX0 * bytesPerPixel);
                        byte* pSrcTile;
                        int srcLine;

                        if (srcStride >= 0)
                        {
                            pSrcTile = src + checked(srcY0 * srcStride + xByteOffset);
                            srcLine = srcStride;
                        }
                        else
                        {
                            pSrcTile = src + checked((height - 1 - srcY0) * absSrcStride + xByteOffset);
                            srcLine = -absSrcStride;
                        }

                        byte*[] srcData = [pSrcTile, null, null, null];
                        int[] srcStrides = [srcLine, 0, 0, 0];
                        ffmpeg.sws_scale(localSws, srcData, srcStrides, 0, tileH, colorFrame->data, colorFrame->linesize);
                    }
                    else
                    {
                        byte[] tileBuf = GC.AllocateUninitializedArray<byte>(checked(tileStride * tileH));
                        fixed (byte* pTile = tileBuf)
                        {
                            new Span<byte>(pTile, tileBuf.Length).Clear();

                            if (copyW > 0 && copyH > 0)
                            {
                                int copyBytesPerRow = checked(copyW * bytesPerPixel);
                                int xByteOffset = checked(srcX0 * bytesPerPixel);
                                for (int y = 0; y < copyH; y++)
                                {
                                    int srcY = srcY0 + y;
                                    int srcRowIndex = srcStride >= 0 ? srcY : (height - 1 - srcY);
                                    byte* pSrcRow = src + checked(srcRowIndex * absSrcStride + xByteOffset);
                                    byte* pDstRow = pTile + checked(y * tileStride);
                                    NativeMemory.Copy(pSrcRow, pDstRow, (nuint)copyBytesPerRow);
                                }
                            }

                            byte*[] srcData = [pTile, null, null, null];
                            int[] srcStrides = [tileStride, 0, 0, 0];
                            ffmpeg.sws_scale(localSws, srcData, srcStrides, 0, tileH, colorFrame->data, colorFrame->linesize);
                        }
                    }

                    return (nint)colorFrame;
                }
                catch
                {
                    if (colorFrame != null) { var f = colorFrame; ffmpeg.av_frame_free(&f); }
                    throw;
                }
                finally
                {
                    ffmpeg.sws_freeContext(localSws);
                }
            });

            // ---- Alpha pass: extract A → encode ----
            byte[][] alphaPacketsByTile = RunEncodePipeline(tileIndex =>
            {
                int ty = tileIndex / cols;
                int tx = tileIndex % cols;
                int srcX0 = tx * tileW;
                int srcY0 = ty * tileH;

                int copyW = Math.Min(tileW, Math.Max(0, width - srcX0));
                int copyH = Math.Min(tileH, Math.Max(0, height - srcY0));

                AVFrame* alphaFrame = null;
                try
                {
                    alphaFrame = ffmpeg.av_frame_alloc();
                    if (alphaFrame == null) throw new OutOfMemoryException("av_frame_alloc (alpha tile)");
                    alphaFrame->format = (int)dstFmt;
                    alphaFrame->width = tileW;
                    alphaFrame->height = tileH;
                    ThrowIfError(ffmpeg.av_frame_get_buffer(alphaFrame, 32), "av_frame_get_buffer (alpha tile)");

                    FillPlane(alphaFrame->data[0], alphaFrame->linesize[0], tileW, tileH, 0);
                    if (isNV12)
                    {
                        FillPlane(alphaFrame->data[1], alphaFrame->linesize[1], tileW, chromaH, 128);
                    }
                    else
                    {
                        int chromaW = (tileW + 1) / 2;
                        FillPlane(alphaFrame->data[1], alphaFrame->linesize[1], chromaW, chromaH, 128);
                        FillPlane(alphaFrame->data[2], alphaFrame->linesize[2], chromaW, chromaH, 128);
                    }

                    if (copyW > 0 && copyH > 0)
                    {
                        int xByteOffset = checked(srcX0 * bytesPerPixel);
                        for (int y = 0; y < copyH; y++)
                        {
                            int srcY = srcY0 + y;
                            int srcRowIndex = srcStride >= 0 ? srcY : (height - 1 - srcY);
                            byte* pSrcRow = src + checked(srcRowIndex * absSrcStride + xByteOffset);
                            byte* pDstRow = alphaFrame->data[0] + checked(y * alphaFrame->linesize[0]);
                            for (int x = 0; x < copyW; x++)
                            {
                                pDstRow[x] = pSrcRow[checked(x * 4 + alphaOffset)];
                            }
                        }
                    }

                    return (nint)alphaFrame;
                }
                catch
                {
                    if (alphaFrame != null) { var f = alphaFrame; ffmpeg.av_frame_free(&f); }
                    throw;
                }
            });

            var colorPackets = new List<byte[]>(tileCount);
            var alphaPackets = new List<byte[]>(tileCount);
            for (int i = 0; i < tileCount; i++)
            {
                colorPackets.Add(colorPacketsByTile[i]);
                alphaPackets.Add(alphaPacketsByTile[i]);
            }

            return _muxer.MuxGridToHeicToWriterWithAlpha(
                colorPackets,
                alphaPackets,
                tileWidth: tileW,
                tileHeight: tileH,
                columns: cols,
                rows: rows,
                outputWidth: width,
                outputHeight: height,
                hvcc: hvcc,
                writer: writer,
                premultipliedAlpha: premultipliedAlpha);
        }

        /// <summary>
        /// 核心 tiling(grid)路径：将 raw packed pixels 切成 tile 后编码，并以 grid 形式 mux 成 HEIC。
        /// 
        /// 目的：
        /// - 规避硬件 encoder 最大分辨率限制(HardwareMaxDimension)
        /// - 固定 encoder 会话尺寸(tileW/tileH)，跨不同输入尺寸复用同一个 encoder
        /// 
        /// 实现：producer/consumer pipeline
        /// - producer：并行 sws_scale/copy，准备每个 tile 的 AVFrame
        /// - consumer：串行送入 encoder，按输入顺序收集 packet
        /// 
        /// Debug：若启用 <c>DEBUG=1</c>，会记录 sws/copy/encode/mux 等时间统计，便于定位瓶颈。
        /// </summary>
        /// <param name="src">源像素指针(packed)。</param>
        /// <param name="srcStride">源 stride(可为负)。</param>
        /// <param name="width">输出宽度。</param>
        /// <param name="height">输出高度。</param>
        /// <param name="srcFmt">源像素格式(目前仅支持 RGB24/BGR24/RGBA/BGRA)。</param>
        /// <param name="writer">输出 writer。</param>
        /// <returns>写入 bytes 数。</returns>
        private long ConvertRawToHeicToWriterTiled(byte* src, int srcStride, int width, int height, AVPixelFormat srcFmt, IHeifWriter writer)
        {
            long wallStart = DebugEnabled ? Stopwatch.GetTimestamp() : 0;

            int bytesPerPixel = srcFmt switch
            {
                AVPixelFormat.AV_PIX_FMT_RGB24 => 3,
                AVPixelFormat.AV_PIX_FMT_BGR24 => 3,
                AVPixelFormat.AV_PIX_FMT_RGBA => 4,
                AVPixelFormat.AV_PIX_FMT_BGRA => 4,
                _ => throw new ArgumentOutOfRangeException(nameof(srcFmt), "Unsupported pixel format for tiling")
            };

            GetEffectiveTileSize(width, height, out int tileW, out int tileH);

            int cols = (width + tileW - 1) / tileW;
            int rows = (height + tileH - 1) / tileH;

            if (cols > 256 || rows > 256)
            {
                throw new InvalidOperationException($"Image too large for grid tiling with {tileW}x{tileH}: tiles={cols}x{rows} exceeds 256x256");
            }
            EnsureHevcEncoder(tileW, tileH);

            int tileStride = checked(tileW * bytesPerPixel);
            int tileCount = checked(cols * rows);
            int absSrcStride = Math.Abs(srcStride);

            // Pipeline: producer (parallel sws_scale) + consumer (single-threaded encoder)
            AVPixelFormat dstFmt = EncoderPixelFormat;
            byte[]? hvcc = null;
            byte[]?[] packetsByTile = new byte[tileCount][];

            long producerWallTicks = 0;
            long producerSwsTicks = 0;
            long producerCopyTicks = 0;
            long consumerEncodeTicks = 0;
            long consumerDrainTicks = 0;
            long muxTicks = 0;
            int partialTiles = 0;

            using var queue = new BlockingCollection<(int TileIndex, nint Frame)>(boundedCapacity: Math.Min(tileCount, 4));

            Exception? consumerEx = null;
            var consumer = Task.Run(() =>
            {
                try
                {
                    var pending = new Queue<int>(capacity: tileCount);
                    var tmpPackets = new List<byte[]>(capacity: 4);

                    foreach (var item in queue.GetConsumingEnumerable())
                    {
                        pending.Enqueue(item.TileIndex);

                        AVFrame* frame = (AVFrame*)item.Frame;
                        if (frame == null) throw new InvalidOperationException("Pipeline consumer received null frame");
                        frame->pts = _nextPts++;
                        frame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

                        tmpPackets.Clear();
                        long enc0 = DebugEnabled ? Stopwatch.GetTimestamp() : 0;
                        PipelineSendFrame(frame, tmpPackets);
                        if (DebugEnabled) consumerEncodeTicks += Stopwatch.GetTimestamp() - enc0;

                        ffmpeg.av_frame_free(&frame);

                        AppendPacketsToTiles(pending, tmpPackets, packetsByTile);
                    }

                    long dr0 = DebugEnabled ? Stopwatch.GetTimestamp() : 0;
                    bool finalized = TryFinalizeQsvWithoutEof(pending, tmpPackets, packetsByTile, ref hvcc);
                    if (!finalized)
                    {
                        // Fallback: send EOF and fully drain/reset.
                        tmpPackets.Clear();
                        PipelineDrainAndReset(tmpPackets, ref hvcc);
                        AppendPacketsToTiles(pending, tmpPackets, packetsByTile);
                    }

                    if (DebugEnabled) consumerDrainTicks += Stopwatch.GetTimestamp() - dr0;

                    if (pending.Count != 0)
                        throw new InvalidOperationException($"Pipeline: encoder produced fewer packets than frames (pending={pending.Count})");
                }
                catch (Exception ex)
                {
                    consumerEx = ex;
                }
            });

            try
            {
                Parallel.For(0, tileCount,
                    () =>
                    {
                        SwsContext* sws = ffmpeg.sws_getContext(
                            tileW, tileH, srcFmt,
                            tileW, tileH, dstFmt,
                            (int)SwsFlags.SWS_POINT, null, null, null);
                        if (sws == null) throw new InvalidOperationException("sws_getContext failed (parallel tile localInit)");
                        return new ProducerLocalState { Sws = (nint)sws };
                    },
                    (tileIndex, _, local) =>
                    {
                        SwsContext* localSws = (SwsContext*)local.Sws;

                        long tile0 = DebugEnabled ? Stopwatch.GetTimestamp() : 0;

                    int ty = tileIndex / cols;
                    int tx = tileIndex % cols;
                    int srcX0 = tx * tileW;
                    int srcY0 = ty * tileH;

                    int copyW = Math.Min(tileW, Math.Max(0, width - srcX0));
                    int copyH = Math.Min(tileH, Math.Max(0, height - srcY0));

                    AVFrame* localFrame = null;
                    try
                    {
                        localFrame = ffmpeg.av_frame_alloc();
                        if (localFrame == null) throw new OutOfMemoryException("av_frame_alloc (tile)");
                        localFrame->format = (int)dstFmt;
                        localFrame->width = tileW;
                        localFrame->height = tileH;
                        ThrowIfError(ffmpeg.av_frame_get_buffer(localFrame, 32), "av_frame_get_buffer (tile)");

                        if (copyW == tileW && copyH == tileH)
                        {
                            int xByteOffset = checked(srcX0 * bytesPerPixel);
                            byte* pSrcTile;
                            int srcLine;

                            if (srcStride >= 0)
                            {
                                pSrcTile = src + checked(srcY0 * srcStride + xByteOffset);
                                srcLine = srcStride;
                            }
                            else
                            {
                                pSrcTile = src + checked((height - 1 - srcY0) * absSrcStride + xByteOffset);
                                srcLine = -absSrcStride;
                            }

                            byte*[] srcData = [pSrcTile, null, null, null];
                            int[] srcStrides = [srcLine, 0, 0, 0];
                            long sw0 = DebugEnabled ? Stopwatch.GetTimestamp() : 0;
                            ffmpeg.sws_scale(localSws, srcData, srcStrides, 0, tileH, localFrame->data, localFrame->linesize);
                            if (DebugEnabled) local.SwsTicks += Stopwatch.GetTimestamp() - sw0;
                        }
                        else
                        {
                            if (DebugEnabled) local.PartialTiles++;
                            byte[] tileBuf = GC.AllocateUninitializedArray<byte>(checked(tileStride * tileH));
                            fixed (byte* pTile = tileBuf)
                            {
                                new Span<byte>(pTile, tileBuf.Length).Clear();

                                if (copyW > 0 && copyH > 0)
                                {
                                    long cp0 = DebugEnabled ? Stopwatch.GetTimestamp() : 0;
                                    int copyBytesPerRow = checked(copyW * bytesPerPixel);
                                    int xByteOffset = checked(srcX0 * bytesPerPixel);
                                    for (int y = 0; y < copyH; y++)
                                    {
                                        int srcY = srcY0 + y;
                                        int srcRowIndex = srcStride >= 0 ? srcY : (height - 1 - srcY);
                                        byte* pSrcRow = src + checked(srcRowIndex * absSrcStride + xByteOffset);
                                        byte* pDstRow = pTile + checked(y * tileStride);
                                        NativeMemory.Copy(pSrcRow, pDstRow, (nuint)copyBytesPerRow);
                                    }
                                    if (DebugEnabled) local.CopyTicks += Stopwatch.GetTimestamp() - cp0;
                                }

                                byte*[] srcData = [pTile, null, null, null];
                                int[] srcStrides = [tileStride, 0, 0, 0];
                                long sw0 = DebugEnabled ? Stopwatch.GetTimestamp() : 0;
                                ffmpeg.sws_scale(localSws, srcData, srcStrides, 0, tileH, localFrame->data, localFrame->linesize);
                                if (DebugEnabled) local.SwsTicks += Stopwatch.GetTimestamp() - sw0;
                            }
                        }

                        queue.Add((tileIndex, (nint)localFrame));
                        localFrame = null;
                    }
                    finally
                    {
                        if (localFrame != null) { var f = localFrame; ffmpeg.av_frame_free(&f); }
                    }

                        if (DebugEnabled) local.WallTicks += Stopwatch.GetTimestamp() - tile0;
                        return local;
                    },
                    local =>
                    {
                        if (local.Sws != 0) ffmpeg.sws_freeContext((SwsContext*)local.Sws);

                        if (DebugEnabled)
                        {
                            System.Threading.Interlocked.Add(ref producerSwsTicks, local.SwsTicks);
                            System.Threading.Interlocked.Add(ref producerCopyTicks, local.CopyTicks);
                            System.Threading.Interlocked.Add(ref producerWallTicks, local.WallTicks);
                            System.Threading.Interlocked.Add(ref partialTiles, local.PartialTiles);
                        }
                    });
            }
            finally
            {
                queue.CompleteAdding();
                consumer.Wait();
            }

            if (consumerEx != null) throw consumerEx;

            for (int i = 0; i < tileCount; i++)
            {
                if (packetsByTile[i] == null)
                    throw new InvalidOperationException($"Pipeline: missing HEVC packet for tile {i}/{tileCount}");
            }

            var packetList = new List<byte[]>(tileCount);
            for (int i = 0; i < tileCount; i++) packetList.Add(packetsByTile[i]!);

            long mux0 = DebugEnabled ? Stopwatch.GetTimestamp() : 0;
            long written = _muxer.MuxGridToHeicToWriter(
                packetList,
                tileWidth: tileW,
                tileHeight: tileH,
                columns: cols,
                rows: rows,
                outputWidth: width,
                outputHeight: height,
                hvcc: hvcc,
                writer: writer);

            if (DebugEnabled)
            {
                muxTicks = Stopwatch.GetTimestamp() - mux0;
                long wallTicks = Stopwatch.GetTimestamp() - wallStart;
                int tiles = tileCount;
                double swsWorkMs = ToMs(producerSwsTicks);
                double copyWorkMs = ToMs(producerCopyTicks);
                double encWorkMs = ToMs(consumerEncodeTicks);
                double prodWorkMs = ToMs(producerWallTicks);
                double drainMs = ToMs(consumerDrainTicks);
                double muxMs = ToMs(muxTicks);
                double wallMs = ToMs(wallTicks);
                double swsWorkPerWall = wallMs > 0 ? swsWorkMs / wallMs : 0;
                double encWorkPerWall = wallMs > 0 ? encWorkMs / wallMs : 0;
                ProbeLog($"[dbg] RAW tiled: src={srcFmt} dst={dstFmt} {width}x{height} tiles={cols}x{rows} tile={tileW}x{tileH} bpp={bytesPerPixel} written={written}");
                ProbeLog($"[dbg] RAW tiled timings: wall={wallMs:F3}ms tiles={tiles} swsWorkSum={swsWorkMs:F3}ms swsAvg={swsWorkMs / tiles:F3}ms copyWorkSum={copyWorkMs:F3}ms copyAvg={copyWorkMs / tiles:F3}ms encWorkSum={encWorkMs:F3}ms encAvg={encWorkMs / tiles:F3}ms drain={drainMs:F3}ms mux={muxMs:F3}ms producerWorkSum={prodWorkMs:F3}ms partialTiles={partialTiles} swsWork/wall={swsWorkPerWall:F2}x encWork/wall={encWorkPerWall:F2}x");
            }

            return written;
        }

        /// <summary>
        /// 将“已解码”的 <see cref="AVFrame"/>(例如 JPEG decode 输出)按 tile 切分并编码为 HEIC(grid)。
        /// 
        /// 该方法是 tiling 分支的核心入口之一，支持多种 srcFmt：
        /// - YUV420P/YUVJ420P：在 encoder 也为 YUV420P 时可走快速拷贝 fast-path
        /// - 其它格式：通过 sws_scale/copy 转到 encoder 目标格式(硬件通常 NV12)
        /// 
        /// 限制：网格最大 256x256 tiles(HEIF grid 常见约束)。
        /// </summary>
        /// <param name="frame">输入 frame(由调用方拥有；调用期间必须有效)。</param>
        /// <param name="width">输出宽度。</param>
        /// <param name="height">输出高度。</param>
        /// <param name="srcFmt">输入 frame 的像素格式。</param>
        /// <param name="writer">输出 writer。</param>
        /// <returns>写入的 bytes 数。</returns>
        private long ConvertDecodedFrameToHeicToWriterTiled(AVFrame* frame, int width, int height, AVPixelFormat srcFmt, IHeifWriter writer)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            ArgumentNullException.ThrowIfNull(writer);

            GetEffectiveTileSize(width, height, out int tileW, out int tileH);

            int cols = (width + tileW - 1) / tileW;
            int rows = (height + tileH - 1) / tileH;
            if (cols > 256 || rows > 256)
            {
                throw new InvalidOperationException($"Image too large for grid tiling with {tileW}x{tileH}: tiles={cols}x{rows} exceeds 256x256");
            }

            EnsureHevcEncoder(tileW, tileH);

            int tileCount = checked(cols * rows);
            byte[]? hvcc = null;

            int chromaW = (tileW + 1) / 2;
            int chromaH = (tileH + 1) / 2;
            int yPlaneSize = checked(tileW * tileH);
            int uvPlaneSize = checked(chromaW * chromaH);
            int totalPlaneSize = checked(yPlaneSize + 2 * uvPlaneSize);

            // Fast path: decoded JPEG is already YUV420P (or YUVJ420P) AND encoder wants YUV420P.
            // QSV uses NV12 which has different plane layout, so skip fast path for QSV.
            bool canUseFastPath = (srcFmt == AVPixelFormat.AV_PIX_FMT_YUV420P || srcFmt == AVPixelFormat.AV_PIX_FMT_YUVJ420P)
                && EncoderPixelFormat == AVPixelFormat.AV_PIX_FMT_YUV420P;
            if (canUseFastPath)
            {
                EnsureSwsAndYuvFrame(tileW, tileH, EncoderPixelFormat);

                // Parallel tile copy (YUV plane extraction is CPU-bound for large images).
                var tileYuvs = new TileYuvData[tileCount];
                // Capture frame pointers outside Parallel.For (they don't change).
                byte* frameY = frame->data[0]; int frameYStride = frame->linesize[0];
                byte* frameU = frame->data[1]; int frameUStride = frame->linesize[1];
                byte* frameV = frame->data[2]; int frameVStride = frame->linesize[2];

                Parallel.For(0, tileCount, tileIndex =>
                {
                    int ty = tileIndex / cols;
                    int tx = tileIndex % cols;
                    int x0 = tx * tileW;
                    int y0 = ty * tileH;

                    int copyW = Math.Min(tileW, Math.Max(0, width - x0));
                    int copyH = Math.Min(tileH, Math.Max(0, height - y0));

                    byte[] planeData = GC.AllocateUninitializedArray<byte>(totalPlaneSize);

                    fixed (byte* pDst = planeData)
                    {
                        // Fill with black (Y=0, U=128, V=128)
                        new Span<byte>(pDst, yPlaneSize).Clear();
                        new Span<byte>(pDst + yPlaneSize, 2 * uvPlaneSize).Fill(128);

                        if (copyW > 0 && copyH > 0)
                        {
                            // Y
                            for (int y = 0; y < copyH; y++)
                            {
                                byte* srcRow = frameY + checked((y0 + y) * frameYStride + x0);
                                NativeMemory.Copy(srcRow, pDst + y * tileW, (nuint)copyW);
                            }

                            // U/V
                            int x0c = x0 / 2, y0c = y0 / 2;
                            int copyWc = (copyW + 1) / 2, copyHc = (copyH + 1) / 2;
                            byte* pU = pDst + yPlaneSize;
                            byte* pV = pU + uvPlaneSize;

                            for (int y = 0; y < copyHc; y++)
                            {
                                NativeMemory.Copy(frameU + checked((y0c + y) * frameUStride + x0c), pU + y * chromaW, (nuint)copyWc);
                                NativeMemory.Copy(frameV + checked((y0c + y) * frameVStride + x0c), pV + y * chromaW, (nuint)copyWc);
                            }
                        }
                    }

                    tileYuvs[tileIndex] = new TileYuvData(planeData, yPlaneSize, uvPlaneSize, tileW, chromaW, isNV12: false);
                });

                // Pipeline encode.
                var packetList = new List<byte[]>(tileCount);
                for (int i = 0; i < tileCount; i++)
                {
                    ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");
                    CopyTileYuvDataToFrame(in tileYuvs[i], _yuvFrame);
                    _yuvFrame->pts = _nextPts++;
                    _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                    PipelineSendFrame(_yuvFrame, packetList);
                }
                PipelineDrainAndReset(packetList, ref hvcc);

                if (packetList.Count != tileCount)
                    throw new InvalidOperationException($"Expected {tileCount} HEVC packets but got {packetList.Count}");

                return _muxer.MuxGridToHeicToWriter(
                    packetList,
                    tileWidth: tileW,
                    tileHeight: tileH,
                    columns: cols,
                    rows: rows,
                    outputWidth: width,
                    outputHeight: height,
                    hvcc: hvcc,
                    writer: writer);
            }

            // NV12 decoded input (common for FFmpeg HW MJPEG decode after hw->sw transfer).
            // If the encoder also expects NV12 (NVENC/QSV/AMF), we can tile-copy without sws_scale.
            if (srcFmt == AVPixelFormat.AV_PIX_FMT_NV12)
            {
                if (EncoderPixelFormat != AVPixelFormat.AV_PIX_FMT_NV12)
                    throw new InvalidOperationException($"Tiled JPEG encode: NV12 input is only supported when the encoder uses NV12 (dst={EncoderPixelFormat}).");

                EnsureYuvFrameOnly(tileW, tileH);

                var packetList = new List<byte[]>(tileCount);
                for (int tileIndex = 0; tileIndex < tileCount; tileIndex++)
                {
                    int ty = tileIndex / cols;
                    int tx = tileIndex % cols;
                    int x0 = tx * tileW;
                    int y0 = ty * tileH;

                    ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");
                    CopyNv12TileToNv12Frame(frame, x0, y0, width, height, tileW, tileH, _yuvFrame);
                    _yuvFrame->pts = _nextPts++;
                    _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                    PipelineSendFrame(_yuvFrame, packetList);
                }

                if (_encoderKind == HevcEncoderKind.IntelQsv && packetList.Count == tileCount)
                    CaptureHvccIfNeeded(ref hvcc);
                else
                    PipelineDrainAndReset(packetList, ref hvcc);

                if (packetList.Count != tileCount)
                    throw new InvalidOperationException($"Expected {tileCount} HEVC packets but got {packetList.Count}");

                return _muxer.MuxGridToHeicToWriter(
                    packetList,
                    tileWidth: tileW,
                    tileHeight: tileH,
                    columns: cols,
                    rows: rows,
                    outputWidth: width,
                    outputHeight: height,
                    hvcc: hvcc,
                    writer: writer);
            }

            // Planar 4:2:0 decoded JPEG (YUV420P / YUVJ420P): sws_scale each tile into encoder pixel format.
            // This supports hardware encoders that require NV12.
            if (srcFmt == AVPixelFormat.AV_PIX_FMT_YUV420P || srcFmt == AVPixelFormat.AV_PIX_FMT_YUVJ420P)
            {
                // Fastest path for NVENC/QSV/AMF: directly copy Y and interleave UV into an NV12 tile frame.
                if (EncoderPixelFormat == AVPixelFormat.AV_PIX_FMT_NV12)
                {
                    int frameYStride = frame->linesize[0];
                    int frameUStride = frame->linesize[1];
                    int frameVStride = frame->linesize[2];
                    int absY = Math.Abs(frameYStride);
                    int absU = Math.Abs(frameUStride);
                    int absV = Math.Abs(frameVStride);

                    int srcChromaH = (height + 1) / 2;
                    byte[]? hvcc2 = null;
                    byte[]?[] packetsByTile = new byte[tileCount][];

                    using var queue = new BlockingCollection<(int TileIndex, nint Frame)>(boundedCapacity: Math.Min(tileCount, 4));

                    Exception? consumerEx = null;
                    var consumer = Task.Run(() =>
                    {
                        try
                        {
                            var pending = new Queue<int>(capacity: tileCount);
                            var tmpPackets = new List<byte[]>(capacity: 4);

                            foreach (var item in queue.GetConsumingEnumerable())
                            {
                                pending.Enqueue(item.TileIndex);

                                AVFrame* tileFrame = (AVFrame*)item.Frame;
                                if (tileFrame == null) throw new InvalidOperationException("Pipeline consumer received null frame");
                                tileFrame->pts = _nextPts++;
                                tileFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;

                                tmpPackets.Clear();
                                PipelineSendFrame(tileFrame, tmpPackets);
                                ffmpeg.av_frame_free(&tileFrame);

                                AppendPacketsToTiles(pending, tmpPackets, packetsByTile);
                            }

                            bool finalized = TryFinalizeQsvWithoutEof(pending, tmpPackets, packetsByTile, ref hvcc2);
                            if (!finalized)
                            {
                                tmpPackets.Clear();
                                PipelineDrainAndReset(tmpPackets, ref hvcc2);
                                AppendPacketsToTiles(pending, tmpPackets, packetsByTile);
                            }

                            if (pending.Count != 0)
                                throw new InvalidOperationException($"Pipeline: encoder produced fewer packets than frames (pending={pending.Count})");
                        }
                        catch (Exception ex)
                        {
                            consumerEx = ex;
                        }
                    });

                    try
                    {
                        Parallel.For(0, tileCount, tileIndex =>
                        {
                            int ty = tileIndex / cols;
                            int tx = tileIndex % cols;
                            int x0 = tx * tileW;
                            int y0 = ty * tileH;

                            int copyW = Math.Min(tileW, Math.Max(0, width - x0));
                            int copyH = Math.Min(tileH, Math.Max(0, height - y0));

                            AVFrame* localFrame = ffmpeg.av_frame_alloc();
                            if (localFrame == null) throw new OutOfMemoryException("av_frame_alloc (nv12 tile)");
                            localFrame->format = (int)AVPixelFormat.AV_PIX_FMT_NV12;
                            localFrame->width = tileW;
                            localFrame->height = tileH;
                            ThrowIfError(ffmpeg.av_frame_get_buffer(localFrame, 32), "av_frame_get_buffer (nv12 tile)");

                            try
                            {
                                // Fill padded area (black)
                                FillPlane(localFrame->data[0], localFrame->linesize[0], tileW, tileH, 0);
                                FillPlane(localFrame->data[1], localFrame->linesize[1], tileW, chromaH, 128);

                                if (copyW > 0 && copyH > 0)
                                {
                                    // Y plane copy
                                    for (int y = 0; y < copyH; y++)
                                    {
                                        int srcY = y0 + y;
                                        int srcRowIndex = frameYStride >= 0 ? srcY : (height - 1 - srcY);
                                        byte* srcRow = frame->data[0] + checked(srcRowIndex * absY + x0);
                                        byte* dstRow = localFrame->data[0] + checked(y * localFrame->linesize[0]);
                                        NativeMemory.Copy(srcRow, dstRow, (nuint)copyW);
                                    }

                                    int x0c = x0 / 2;
                                    int y0c = y0 / 2;
                                    int copyWc = (copyW + 1) / 2;
                                    int copyHc = (copyH + 1) / 2;

                                    // UV interleave
                                    for (int y = 0; y < copyHc; y++)
                                    {
                                        int srcCy = y0c + y;
                                        int srcCRowIndexU = frameUStride >= 0 ? srcCy : (srcChromaH - 1 - srcCy);
                                        int srcCRowIndexV = frameVStride >= 0 ? srcCy : (srcChromaH - 1 - srcCy);
                                        byte* srcU = frame->data[1] + checked(srcCRowIndexU * absU + x0c);
                                        byte* srcV = frame->data[2] + checked(srcCRowIndexV * absV + x0c);
                                        byte* dstUV = localFrame->data[1] + checked(y * localFrame->linesize[1]);

                                        // SIMD: pack (U,V) into ushort = U | (V<<8), then store as little-endian bytes.
                                        int x = 0;
                                        if (Vector.IsHardwareAccelerated && copyWc >= Vector<byte>.Count)
                                        {
                                            var uSpan = new ReadOnlySpan<byte>(srcU, copyWc);
                                            var vSpan = new ReadOnlySpan<byte>(srcV, copyWc);
                                            var dstSpan = new Span<byte>(dstUV, copyWc * 2);
                                            var dstU16 = MemoryMarshal.Cast<byte, ushort>(dstSpan);

                                            int limit = copyWc - (copyWc % Vector<byte>.Count);

                                            for (; x < limit; x += Vector<byte>.Count)
                                            {
                                                var vu = new Vector<byte>(uSpan.Slice(x, Vector<byte>.Count));
                                                var vv = new Vector<byte>(vSpan.Slice(x, Vector<byte>.Count));

                                                Vector.Widen(vu, out Vector<ushort> uLo, out Vector<ushort> uHi);
                                                Vector.Widen(vv, out Vector<ushort> vLo, out Vector<ushort> vHi);

                                                var uvLo = uLo | (vLo << 8);
                                                var uvHi = uHi | (vHi << 8);

                                                uvLo.CopyTo(dstU16.Slice(x, Vector<ushort>.Count));
                                                uvHi.CopyTo(dstU16.Slice(x + Vector<ushort>.Count, Vector<ushort>.Count));
                                            }
                                        }

                                        for (; x < copyWc; x++)
                                        {
                                            int o = x * 2;
                                            dstUV[o] = srcU[x];
                                            dstUV[o + 1] = srcV[x];
                                        }
                                    }
                                }

                                queue.Add((tileIndex, (nint)localFrame));
                                localFrame = null;
                            }
                            finally
                            {
                                if (localFrame != null)
                                {
                                    var f = localFrame;
                                    ffmpeg.av_frame_free(&f);
                                }
                            }
                        });
                    }
                    finally
                    {
                        queue.CompleteAdding();
                        consumer.Wait();
                    }

                    if (consumerEx != null) throw consumerEx;

                    for (int i = 0; i < tileCount; i++)
                    {
                        if (packetsByTile[i] == null)
                            throw new InvalidOperationException($"Pipeline: missing HEVC packet for tile {i}/{tileCount}");
                    }

                    var packetList = new List<byte[]>(tileCount);
                    for (int i = 0; i < tileCount; i++) packetList.Add(packetsByTile[i]);

                    return _muxer.MuxGridToHeicToWriter(
                        packetList,
                        tileWidth: tileW,
                        tileHeight: tileH,
                        columns: cols,
                        rows: rows,
                        outputWidth: width,
                        outputHeight: height,
                        hvcc: hvcc2,
                        writer: writer);
                }

                // Fallback: use sws_scale to match encoder pixel format.
                EnsureSwsAndYuvFrame(tileW, tileH, srcFmt);
                byte[]? hvccFallback = null;
                var packetListFallback = new List<byte[]>(tileCount);

                for (int tileIndex = 0; tileIndex < tileCount; tileIndex++)
                {
                    int ty = tileIndex / cols;
                    int tx = tileIndex % cols;
                    int x0 = tx * tileW;
                    int y0 = ty * tileH;

                    int copyW = Math.Min(tileW, Math.Max(0, width - x0));
                    int copyH = Math.Min(tileH, Math.Max(0, height - y0));

                    ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");

                    // Edge tile: build a padded source tile frame (black) then sws_scale.
                    AVFrame* srcTile = ffmpeg.av_frame_alloc();
                    if (srcTile == null) throw new OutOfMemoryException("av_frame_alloc (jpeg tile)");
                    srcTile->format = (int)srcFmt;
                    srcTile->width = tileW;
                    srcTile->height = tileH;
                    ThrowIfError(ffmpeg.av_frame_get_buffer(srcTile, 32), "av_frame_get_buffer (jpeg tile)");

                    try
                    {
                        // Fill black for YUV 4:2:0
                        FillPlane(srcTile->data[0], srcTile->linesize[0], tileW, tileH, 0);
                        FillPlane(srcTile->data[1], srcTile->linesize[1], chromaW, chromaH, 128);
                        FillPlane(srcTile->data[2], srcTile->linesize[2], chromaW, chromaH, 128);

                        if (copyW > 0 && copyH > 0)
                        {
                            int frameYStride = frame->linesize[0];
                            int frameUStride = frame->linesize[1];
                            int frameVStride = frame->linesize[2];
                            int absY = Math.Abs(frameYStride);
                            int absU = Math.Abs(frameUStride);
                            int absV = Math.Abs(frameVStride);
                            int srcChromaH = (height + 1) / 2;

                            // Copy Y
                            for (int y = 0; y < copyH; y++)
                            {
                                int srcY = y0 + y;
                                int srcRowIndex = frameYStride >= 0 ? srcY : (height - 1 - srcY);
                                byte* srcRow = frame->data[0] + checked(srcRowIndex * absY + x0);
                                byte* dstRow = srcTile->data[0] + checked(y * srcTile->linesize[0]);
                                NativeMemory.Copy(srcRow, dstRow, (nuint)copyW);
                            }

                            // Copy U/V
                            int x0c = x0 / 2;
                            int y0c = y0 / 2;
                            int copyWc = (copyW + 1) / 2;
                            int copyHc = (copyH + 1) / 2;
                            for (int y = 0; y < copyHc; y++)
                            {
                                int srcCy = y0c + y;
                                int srcCRowIndexU = frameUStride >= 0 ? srcCy : (srcChromaH - 1 - srcCy);
                                int srcCRowIndexV = frameVStride >= 0 ? srcCy : (srcChromaH - 1 - srcCy);
                                byte* srcURow = frame->data[1] + checked(srcCRowIndexU * absU + x0c);
                                byte* srcVRow = frame->data[2] + checked(srcCRowIndexV * absV + x0c);
                                byte* dstURow = srcTile->data[1] + checked(y * srcTile->linesize[1]);
                                byte* dstVRow = srcTile->data[2] + checked(y * srcTile->linesize[2]);
                                NativeMemory.Copy(srcURow, dstURow, (nuint)copyWc);
                                NativeMemory.Copy(srcVRow, dstVRow, (nuint)copyWc);
                            }
                        }

                        ffmpeg.sws_scale(
                            _sws,
                            srcTile->data,
                            srcTile->linesize,
                            0,
                            tileH,
                            _yuvFrame->data,
                            _yuvFrame->linesize);
                    }
                    finally
                    {
                        var f = srcTile;
                        ffmpeg.av_frame_free(&f);
                    }

                    _yuvFrame->pts = _nextPts++;
                    _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                    PipelineSendFrame(_yuvFrame, packetListFallback);
                }

                PipelineDrainAndReset(packetListFallback, ref hvccFallback);
                if (packetListFallback.Count != tileCount)
                    throw new InvalidOperationException($"Expected {tileCount} HEVC packets but got {packetListFallback.Count}");

                return _muxer.MuxGridToHeicToWriter(
                    packetListFallback,
                    tileWidth: tileW,
                    tileHeight: tileH,
                    columns: cols,
                    rows: rows,
                    outputWidth: width,
                    outputHeight: height,
                    hvcc: hvccFallback,
                    writer: writer);
            }

            // Packed formats: parallel sws_scale + pipeline encode.
            if (srcFmt is AVPixelFormat.AV_PIX_FMT_BGR24 or AVPixelFormat.AV_PIX_FMT_RGB24 or
                AVPixelFormat.AV_PIX_FMT_BGRA or AVPixelFormat.AV_PIX_FMT_RGBA)
            {
                int bpp = (srcFmt is AVPixelFormat.AV_PIX_FMT_BGR24 or AVPixelFormat.AV_PIX_FMT_RGB24) ? 3 : 4;
                int tileStride = checked(tileW * bpp);

                // Recalculate plane sizes based on actual encoder format
                AVPixelFormat targetFmtPacked = EncoderPixelFormat;
                bool isNV12Packed = targetFmtPacked == AVPixelFormat.AV_PIX_FMT_NV12;
                int uvPlaneSizePacked = isNV12Packed ? checked(tileW * chromaH) : checked(chromaW * chromaH);
                int totalPlaneSizePacked = isNV12Packed ? checked(yPlaneSize + uvPlaneSizePacked) : checked(yPlaneSize + 2 * uvPlaneSizePacked);
                int uvStridePacked = isNV12Packed ? tileW : chromaW;

                EnsureSwsAndYuvFrame(tileW, tileH, srcFmt);
                int absSrcStride = Math.Abs(frame->linesize[0]);

                byte* frameData0 = frame->data[0];
                int frameLine0 = frame->linesize[0];

                var tileYuvs = new TileYuvData[tileCount];

                Parallel.For(0, tileCount, tileIndex =>
                {
                    int ty = tileIndex / cols;
                    int tx = tileIndex % cols;
                    int srcX0 = tx * tileW;
                    int srcY0 = ty * tileH;

                    byte[] tileBuf = GC.AllocateUninitializedArray<byte>(checked(tileStride * tileH));

                    fixed (byte* pTile = tileBuf)
                    {
                        int copyW = Math.Min(tileW, Math.Max(0, width - srcX0));
                        int copyH = Math.Min(tileH, Math.Max(0, height - srcY0));
                        if (copyW != tileW || copyH != tileH)
                        {
                            new Span<byte>(pTile, tileBuf.Length).Clear();
                        }

                        if (copyW > 0 && copyH > 0)
                        {
                            int copyBytesPerRow = checked(copyW * bpp);
                            int xByteOffset = checked(srcX0 * bpp);

                            for (int y = 0; y < copyH; y++)
                            {
                                int srcY = srcY0 + y;
                                int srcRowIndex = frameLine0 >= 0 ? srcY : (height - 1 - srcY);
                                byte* pSrcRow = frameData0 + checked(srcRowIndex * absSrcStride + xByteOffset);
                                byte* pDstRow = pTile + checked(y * tileStride);
                                NativeMemory.Copy(pSrcRow, pDstRow, (nuint)copyBytesPerRow);
                            }
                        }

                        AVPixelFormat dstFmt = targetFmtPacked;
                        SwsContext* localSws = ffmpeg.sws_getContext(
                            tileW, tileH, srcFmt,
                            tileW, tileH, dstFmt,
                            (int)SwsFlags.SWS_POINT, null, null, null);
                        if (localSws == null) throw new InvalidOperationException("sws_getContext failed");

                        AVFrame* localYuv = ffmpeg.av_frame_alloc();
                        if (localYuv == null) { ffmpeg.sws_freeContext(localSws); throw new OutOfMemoryException(); }
                        localYuv->format = (int)dstFmt;
                        localYuv->width = tileW;
                        localYuv->height = tileH;
                        int bufRc = ffmpeg.av_frame_get_buffer(localYuv, 32);
                        if (bufRc < 0) { var f = localYuv; ffmpeg.av_frame_free(&f); ffmpeg.sws_freeContext(localSws); ThrowIfError(bufRc, "av_frame_get_buffer"); }

                        try
                        {
                            byte*[] srcData = [pTile, null, null, null];
                            int[] srcDataStrides = [tileStride, 0, 0, 0];
                            ffmpeg.sws_scale(localSws, srcData, srcDataStrides, 0, tileH, localYuv->data, localYuv->linesize);

                            byte[] planeData = GC.AllocateUninitializedArray<byte>(totalPlaneSizePacked);
                            fixed (byte* pDst = planeData)
                            {
                                // Y plane (same for both formats)
                                for (int y2 = 0; y2 < tileH; y2++)
                                    NativeMemory.Copy(localYuv->data[0] + y2 * localYuv->linesize[0], pDst + y2 * tileW, (nuint)tileW);

                                byte* pUV = pDst + yPlaneSize;
                                if (isNV12Packed)
                                {
                                    // NV12: UV interleaved in data[1]
                                    for (int y2 = 0; y2 < chromaH; y2++)
                                        NativeMemory.Copy(localYuv->data[1] + y2 * localYuv->linesize[1], pUV + y2 * tileW, (nuint)tileW);
                                }
                                else
                                {
                                    // YUV420P: separate U (data[1]) and V (data[2]) planes
                                    for (int y2 = 0; y2 < chromaH; y2++)
                                        NativeMemory.Copy(localYuv->data[1] + y2 * localYuv->linesize[1], pUV + y2 * chromaW, (nuint)chromaW);
                                    byte* pV = pUV + uvPlaneSizePacked;
                                    for (int y2 = 0; y2 < chromaH; y2++)
                                        NativeMemory.Copy(localYuv->data[2] + y2 * localYuv->linesize[2], pV + y2 * chromaW, (nuint)chromaW);
                                }
                            }

                            tileYuvs[tileIndex] = new TileYuvData(planeData, yPlaneSize, uvPlaneSizePacked, tileW, uvStridePacked, isNV12Packed);
                        }
                        finally
                        {
                            var f2 = localYuv;
                            ffmpeg.av_frame_free(&f2);
                            ffmpeg.sws_freeContext(localSws);
                        }
                    }
                });

                // Pipeline encode.
                var packetList = new List<byte[]>(tileCount);
                for (int i = 0; i < tileCount; i++)
                {
                    ThrowIfError(ffmpeg.av_frame_make_writable(_yuvFrame), "av_frame_make_writable");
                    CopyTileYuvDataToFrame(in tileYuvs[i], _yuvFrame);
                    _yuvFrame->pts = _nextPts++;
                    _yuvFrame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
                    PipelineSendFrame(_yuvFrame, packetList);
                }
                PipelineDrainAndReset(packetList, ref hvcc);

                if (packetList.Count != tileCount)
                    throw new InvalidOperationException($"Expected {tileCount} HEVC packets but got {packetList.Count}");

                return _muxer.MuxGridToHeicToWriter(
                    packetList,
                    tileWidth: tileW,
                    tileHeight: tileH,
                    columns: cols,
                    rows: rows,
                    outputWidth: width,
                    outputHeight: height,
                    hvcc: hvcc,
                    writer: writer);
            }

            throw new InvalidOperationException($"Tiled JPEG encode: unsupported decoded pixel format: {srcFmt}");
        }

        /// <summary>
        /// 判断当前输入尺寸是否应该走 tiling(grid)路径。
        /// 
        /// 规则：
        /// - Force：总是 tiling
        /// - Auto/Off：仅当“为了成功编码必须 tiling”时才 tiling(主要针对硬件 encoder 最大分辨率限制)
        /// </summary>
        /// <param name="width">输入宽度。</param>
        /// <param name="height">输入高度。</param>
        /// <returns>需要/选择 tiling 返回 true。</returns>
        private bool ShouldUseTiling(int width, int height)
        {
            // Force mode: always tile (grid).
            if (_tilingMode == TilingMode.Force) return true;

            // Auto/off: only tile when it is required to succeed with a hardware encoder.
            bool exceedsHardwareLimit = width > HardwareMaxDimension || height > HardwareMaxDimension;
            if (!exceedsHardwareLimit) return false;

            // If the requested encoder is hardware, we must tile for >8192.
            if (IsHardwareHevcEncoderKind(_encoderKind)) return true;

            // Software encoders can encode large single frames (slow, but valid).
            return false;
        }

        /// <summary>
        /// 计算实际生效的 tile 尺寸(tileW/tileH)。
        /// 
        /// - 基于用户配置(SetTiling)
        /// - 在 Auto + hardware encoder 情况下，若 tilingRequired，会尝试把 tile 调到尽可能大(<=8192)，减少 tile 数。
        /// - 最终会保证 tile 尺寸为偶数(YUV420/NV12 的 chroma 对齐要求)。
        /// </summary>
        /// <param name="width">输入宽度。</param>
        /// <param name="height">输入高度。</param>
        /// <param name="tileW">输出 tile 宽度。</param>
        /// <param name="tileH">输出 tile 高度。</param>
        private void GetEffectiveTileSize(int width, int height, out int tileW, out int tileH)
        {
            tileW = _tileWidth;
            tileH = _tileHeight;

            // For hardware encoders, prefer fewer (larger) tiles when Auto tiling is triggered.
            // This reduces per-tile sws/copy/encode overhead substantially.
            if (_tilingMode == TilingMode.Auto && IsHardwareHevcEncoderKind(_encoderKind))
            {
                bool tilingRequired = width > HardwareMaxDimension || height > HardwareMaxDimension;
                if (tilingRequired)
                {
                    tileW = Math.Min(width, HardwareMaxDimension);
                    tileH = Math.Min(height, HardwareMaxDimension);

                    // Must be even for YUV420.
                    tileW &= ~1;
                    tileH &= ~1;
                }
            }

            if (IsHardwareHevcEncoderKind(_encoderKind))
            {
                tileW = Math.Min(tileW, HardwareMaxDimension) & ~1;
                tileH = Math.Min(tileH, HardwareMaxDimension) & ~1;
            }

            if (tileW <= 0 || tileH <= 0)
                throw new InvalidOperationException($"Invalid tile size {tileW}x{tileH}");
        }

        /// <summary>
        /// 从一个 YUV420P frame 中裁剪出 tile(x0,y0,tileW,tileH)，并写入到另一个 YUV420P tile frame。
        /// 
        /// 处理边界：超出原图的区域会填充为 black(Y=0, U/V=128)。
        /// </summary>
        /// <param name="srcFrame">源 frame(YUV420P)。</param>
        /// <param name="x0">tile 左上角 x。</param>
        /// <param name="y0">tile 左上角 y。</param>
        /// <param name="srcW">源宽度。</param>
        /// <param name="srcH">源高度。</param>
        /// <param name="tileW">tile 宽度。</param>
        /// <param name="tileH">tile 高度。</param>
        /// <param name="dstYuv420">目标 tile frame(YUV420P)。</param>
        private static void CopyYuv420TileToYuv420Frame(AVFrame* srcFrame, int x0, int y0, int srcW, int srcH, int tileW, int tileH, AVFrame* dstYuv420)
        {
            if (srcFrame == null) throw new ArgumentNullException(nameof(srcFrame));
            if (dstYuv420 == null) throw new ArgumentNullException(nameof(dstYuv420));

            // Fill destination with black (Y=0, U=128, V=128)
            FillPlane(dstYuv420->data[0], dstYuv420->linesize[0], tileW, tileH, 0);
            FillPlane(dstYuv420->data[1], dstYuv420->linesize[1], tileW / 2, tileH / 2, 128);
            FillPlane(dstYuv420->data[2], dstYuv420->linesize[2], tileW / 2, tileH / 2, 128);

            int copyW = Math.Min(tileW, Math.Max(0, srcW - x0));
            int copyH = Math.Min(tileH, Math.Max(0, srcH - y0));
            if (copyW <= 0 || copyH <= 0) return;

            // Y plane
            for (int y = 0; y < copyH; y++)
            {
                byte* srcRow = srcFrame->data[0] + checked((y0 + y) * srcFrame->linesize[0] + x0);
                byte* dstRow = dstYuv420->data[0] + checked(y * dstYuv420->linesize[0]);
                NativeMemory.Copy(srcRow, dstRow, (nuint)copyW);
            }

            // U/V planes (4:2:0)
            int x0c = x0 / 2;
            int y0c = y0 / 2;
            int copyWc = (copyW + 1) / 2;
            int copyHc = (copyH + 1) / 2;

            for (int y = 0; y < copyHc; y++)
            {
                byte* srcU = srcFrame->data[1] + checked((y0c + y) * srcFrame->linesize[1] + x0c);
                byte* srcV = srcFrame->data[2] + checked((y0c + y) * srcFrame->linesize[2] + x0c);
                byte* dstU = dstYuv420->data[1] + checked(y * dstYuv420->linesize[1]);
                byte* dstV = dstYuv420->data[2] + checked(y * dstYuv420->linesize[2]);

                NativeMemory.Copy(srcU, dstU, (nuint)copyWc);
                NativeMemory.Copy(srcV, dstV, (nuint)copyWc);
            }
        }

        /// <summary>
        /// 从一个 NV12 frame 中裁剪出 tile，并写入到另一个 NV12 tile frame。
        /// 
        /// NV12 UV plane 需要 2 像素对齐，因此 x0/copyW 会做偶数对齐。
        /// 超出原图区域填充 black(Y=0, UV=128)。
        /// </summary>
        /// <param name="srcFrame">源 frame(NV12)。</param>
        /// <param name="x0">tile 左上角 x。</param>
        /// <param name="y0">tile 左上角 y。</param>
        /// <param name="srcW">源宽度。</param>
        /// <param name="srcH">源高度。</param>
        /// <param name="tileW">tile 宽度。</param>
        /// <param name="tileH">tile 高度。</param>
        /// <param name="dstNv12">目标 tile frame(NV12)。</param>
        private static void CopyNv12TileToNv12Frame(AVFrame* srcFrame, int x0, int y0, int srcW, int srcH, int tileW, int tileH, AVFrame* dstNv12)
        {
            if (srcFrame == null) throw new ArgumentNullException(nameof(srcFrame));
            if (dstNv12 == null) throw new ArgumentNullException(nameof(dstNv12));

            // Fill destination with black (Y=0, UV=128)
            FillPlane(dstNv12->data[0], dstNv12->linesize[0], tileW, tileH, 0);
            FillPlane(dstNv12->data[1], dstNv12->linesize[1], tileW, tileH / 2, 128);

            int copyW = Math.Min(tileW, Math.Max(0, srcW - x0));
            int copyH = Math.Min(tileH, Math.Max(0, srcH - y0));
            if (copyW <= 0 || copyH <= 0) return;

            // Y plane
            for (int y = 0; y < copyH; y++)
            {
                byte* srcRow = srcFrame->data[0] + checked((y0 + y) * srcFrame->linesize[0] + x0);
                byte* dstRow = dstNv12->data[0] + checked(y * dstNv12->linesize[0]);
                NativeMemory.Copy(srcRow, dstRow, (nuint)copyW);
            }

            // UV plane (4:2:0, interleaved)
            int x0uv = x0 & ~1; // keep UV aligned to 2 pixels
            int y0uv = y0 / 2;
            int copyWuv = (copyW + 1) & ~1;
            int copyHuv = (copyH + 1) / 2;

            for (int y = 0; y < copyHuv; y++)
            {
                byte* srcUV = srcFrame->data[1] + checked((y0uv + y) * srcFrame->linesize[1] + x0uv);
                byte* dstUV = dstNv12->data[1] + checked(y * dstNv12->linesize[1]);
                NativeMemory.Copy(srcUV, dstUV, (nuint)Math.Min(copyWuv, tileW));
            }
        }

        /// <summary>
        /// 用常量值填充一个 planar buffer(按 stride)。
        /// 
        /// 常用于把 tile padded 区域填充为黑色/中性 chroma。
        /// </summary>
        /// <param name="dst">目标 plane 指针。</param>
        /// <param name="dstStride">stride(bytes per row)。</param>
        /// <param name="width">要填充的每行字节数。</param>
        /// <param name="height">行数。</param>
        /// <param name="value">填充值。</param>
        private static void FillPlane(byte* dst, int dstStride, int width, int height, byte value)
        {
            if (dst == null) return;
            for (int y = 0; y < height; y++)
            {
                new Span<byte>(dst + checked(y * dstStride), width).Fill(value);
            }
        }

        /// <summary>
        /// 使用 FFmpeg MJPEG decoder 将 JPEG bytes 解码到内部复用的 <c>_jpegFrame</c>。
        /// 
        /// 注意：该方法会分配一个临时 av_malloc buffer 并交由 FFmpeg packet 管理。
        /// </summary>
        /// <param name="jpegBytes">JPEG bytes。</param>
        private void DecodeJpegToFrame(ReadOnlySpan<byte> jpegBytes)
        {
            EnsureJpegDecoder();
            ffmpeg.av_packet_unref(_jpegPkt);
            ffmpeg.av_frame_unref(_jpegFrame);

            void* buf = ffmpeg.av_malloc((ulong)jpegBytes.Length);
            if (buf == null) throw new OutOfMemoryException("av_malloc (jpeg)");

            fixed (byte* src = jpegBytes)
            {
                NativeMemory.Copy(src, buf, (nuint)jpegBytes.Length);
            }

            int ret = ffmpeg.av_packet_from_data(_jpegPkt, (byte*)buf, jpegBytes.Length);
            if (ret < 0)
            {
                ffmpeg.av_free(buf);
                ThrowIfError(ret, "av_packet_from_data");
            }

            ThrowIfError(ffmpeg.avcodec_send_packet(_jpegDecCtx, _jpegPkt), "avcodec_send_packet (jpeg)");
            ThrowIfError(ffmpeg.avcodec_receive_frame(_jpegDecCtx, _jpegFrame), "avcodec_receive_frame (jpeg)");
        }

        /// <summary>
        /// 确保 sws context(<c>_sws</c>)和目标 encoder frame(<c>_yuvFrame</c>)已按给定尺寸初始化。
        /// 
        /// 缓存策略：只有当 (width,height,srcFmt) 与上次完全一致时才复用；否则会释放并重建。
        /// 输出像素格式固定为 <see cref="EncoderPixelFormat"/>(硬件一般 NV12，软件一般 YUV420P)。
        /// </summary>
        /// <param name="width">目标宽度。</param>
        /// <param name="height">目标高度。</param>
        /// <param name="srcFmt">输入像素格式。</param>
        private void EnsureSwsAndYuvFrame(int width, int height, AVPixelFormat srcFmt)
        {
            if (_sws != null && _yuvFrame != null && _yuvFrame->width == width && _yuvFrame->height == height && _lastSwsSrcFmt == srcFmt)
            {
                return;
            }

            if (_sws != null)
            {
                ffmpeg.sws_freeContext(_sws);
                _sws = null;
            }

            if (_yuvFrame != null)
            {
                var f = _yuvFrame;
                ffmpeg.av_frame_free(&f);
                _yuvFrame = null;
            }

            _sws = ffmpeg.sws_getContext(
                width,
                height,
                srcFmt,
                width,
                height,
                EncoderPixelFormat,
                (int)SwsFlags.SWS_POINT, // Same resolution; only pixel format conversion → fastest filter
                null,
                null,
                null);
            if (_sws == null) throw new InvalidOperationException("sws_getContext failed");

            _lastSwsSrcFmt = srcFmt;

            _yuvFrame = ffmpeg.av_frame_alloc();
            if (_yuvFrame == null) throw new OutOfMemoryException("av_frame_alloc (yuv)");
            _yuvFrame->format = (int)EncoderPixelFormat;
            _yuvFrame->width = width;
            _yuvFrame->height = height;

            ThrowIfError(ffmpeg.av_frame_get_buffer(_yuvFrame, 32), "av_frame_get_buffer (yuv)");
        }

        /// <summary>
        /// 仅确保 <c>_yuvFrame</c> 已初始化(不创建/更新 sws context)。
        /// 
        /// 适用：调用方已经是目标像素格式，或会手工填充 _yuvFrame 数据。
        /// </summary>
        /// <param name="width">目标宽度。</param>
        /// <param name="height">目标高度。</param>
        private void EnsureYuvFrameOnly(int width, int height)
        {
            if (_yuvFrame != null && _yuvFrame->width == width && _yuvFrame->height == height && (AVPixelFormat)_yuvFrame->format == EncoderPixelFormat)
            {
                return;
            }

            if (_yuvFrame != null)
            {
                var f = _yuvFrame;
                ffmpeg.av_frame_free(&f);
                _yuvFrame = null;
            }

            _yuvFrame = ffmpeg.av_frame_alloc();
            if (_yuvFrame == null) throw new OutOfMemoryException("av_frame_alloc (yuv)");
            _yuvFrame->format = (int)EncoderPixelFormat;
            _yuvFrame->width = width;
            _yuvFrame->height = height;
            ThrowIfError(ffmpeg.av_frame_get_buffer(_yuvFrame, 32), "av_frame_get_buffer (yuv)");
        }

        /// <summary>
        /// 将 U/V 两个 plane 交织(interleave)成 NV12 的 UV plane。
        /// 
        /// - 输入：U[0..count), V[0..count)
        /// - 输出：dstUV 长度必须至少为 count*2，布局为 U0,V0,U1,V1,...
        /// 
        /// 优先使用 <see cref="Vector"/> SIMD 加速；剩余尾部用标量处理。
        /// </summary>
        /// <param name="srcU">U plane。</param>
        /// <param name="srcV">V plane。</param>
        /// <param name="dstUV">目标 UV interleaved buffer。</param>
        /// <param name="count">要处理的 chroma samples 数。</param>
        internal static void InterleaveUV_SIMD(byte* srcU, byte* srcV, byte* dstUV, int count)
        {
            int x = 0;
            if (Vector.IsHardwareAccelerated && count >= Vector<byte>.Count)
            {
                var uSpan = new ReadOnlySpan<byte>(srcU, count);
                var vSpan = new ReadOnlySpan<byte>(srcV, count);
                var dstSpan = new Span<byte>(dstUV, checked(count * 2));
                var dstU16 = MemoryMarshal.Cast<byte, ushort>(dstSpan);

                int limit = count - (count % Vector<byte>.Count);

                for (; x < limit; x += Vector<byte>.Count)
                {
                    var vu = new Vector<byte>(uSpan.Slice(x, Vector<byte>.Count));
                    var vv = new Vector<byte>(vSpan.Slice(x, Vector<byte>.Count));

                    Vector.Widen(vu, out Vector<ushort> uLo, out Vector<ushort> uHi);
                    Vector.Widen(vv, out Vector<ushort> vLo, out Vector<ushort> vHi);

                    var uvLo = uLo | (vLo << 8);
                    var uvHi = uHi | (vHi << 8);

                    uvLo.CopyTo(dstU16.Slice(x, Vector<ushort>.Count));
                    uvHi.CopyTo(dstU16.Slice(x + Vector<ushort>.Count, Vector<ushort>.Count));
                }
            }

            for (; x < count; x++)
            {
                int o = x * 2;
                dstUV[o] = srcU[x];
                dstUV[o + 1] = srcV[x];
            }
        }

        /// <summary>
        /// 当前 encoder 是否要求 NV12 输入(通常为硬件 encoder：QSV/NVENC/AMF)。
        /// </summary>
        internal bool EncoderUsesNv12 => EncoderPixelFormat == AVPixelFormat.AV_PIX_FMT_NV12;

        /// <summary>
        /// 将已解码的 <see cref="AVFrame"/>(NV12 或 YUV420P/YUVJ420P)编码为 HEIC，并写入 writer。
        /// 
        /// 注意：本方法不会做 colorspace/format conversion。
        /// 若不走 tiling，则要求 <paramref name="frame"/> 的像素格式必须与 encoder 目标格式一致。
        /// </summary>
        /// <param name="frame">输入 frame(调用方拥有)。</param>
        /// <param name="writer">输出 writer。</param>
        /// <returns>写入 bytes 数。</returns>
        public long ConvertDecodedFrameToHeicToWriter(AVFrame* frame, IHeifWriter writer)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            ArgumentNullException.ThrowIfNull(writer);

            int width = frame->width;
            int height = frame->height;
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

            AVPixelFormat srcFmt = (AVPixelFormat)frame->format;
            if (srcFmt != AVPixelFormat.AV_PIX_FMT_NV12 && srcFmt != AVPixelFormat.AV_PIX_FMT_YUV420P && srcFmt != AVPixelFormat.AV_PIX_FMT_YUVJ420P)
                throw new InvalidOperationException($"Unsupported decoded frame format: {srcFmt}");

            if (ShouldUseTiling(width, height))
            {
                return ConvertDecodedFrameToHeicToWriterTiled(frame, width, height, srcFmt, writer);
            }

            if (srcFmt != EncoderPixelFormat)
            {
                throw new InvalidOperationException($"Decoded frame format must match encoder pixel format for the no-conversion path (src={srcFmt}, dst={EncoderPixelFormat}).");
            }

            EnsureHevcEncoder(width, height);

            frame->pts = _nextPts++;
            frame->pict_type = AVPictureType.AV_PICTURE_TYPE_I;
            byte[]? hvcc = null;
            var hevc = EncodeSingleFrameToAnnexBToMemory(frame, ref hvcc);
            return _muxer.MuxToHeicToWriter(hevc, width, height, hvcc, writer);
        }

        /// <summary>
        /// 快速拷贝路径：将 YUV420P 的 Y/U/V planes 拷贝到内部 encoder frame(_yuvFrame)。
        /// 
        /// 当 encoder 目标格式为：
        /// - YUV420P：直接 plane copy
        /// - NV12：在 chroma 部分做 U/V interleave(SIMD 优先)
        /// </summary>
        /// <param name="srcY">源 Y plane。</param>
        /// <param name="srcYStride">源 Y stride。</param>
        /// <param name="srcU">源 U plane。</param>
        /// <param name="srcUStride">源 U stride。</param>
        /// <param name="srcV">源 V plane。</param>
        /// <param name="srcVStride">源 V stride。</param>
        /// <param name="width">宽度。</param>
        /// <param name="height">高度。</param>
        private void CopyYuv420ToEncoderFrame(byte* srcY, int srcYStride, byte* srcU, int srcUStride, byte* srcV, int srcVStride, int width, int height)
        {
            if (_yuvFrame == null) throw new InvalidOperationException("yuv frame not allocated");
            if (srcYStride <= 0 || srcUStride <= 0 || srcVStride <= 0) throw new ArgumentOutOfRangeException(nameof(srcYStride), "Negative/zero strides are not supported in this fast path");

            AVPixelFormat dstFmt = (AVPixelFormat)_yuvFrame->format;
            if (dstFmt != AVPixelFormat.AV_PIX_FMT_NV12 && dstFmt != AVPixelFormat.AV_PIX_FMT_YUV420P)
            {
                throw new InvalidOperationException($"Unsupported dst format for fast copy: {dstFmt}");
            }

            int cw = (width + 1) / 2;
            int ch = (height + 1) / 2;

            // Y
            int dstYStride = _yuvFrame->linesize[0];
            byte* dstY = _yuvFrame->data[0];
            for (int y = 0; y < height; y++)
            {
                NativeMemory.Copy(srcY + y * srcYStride, dstY + y * dstYStride, (nuint)width);
            }

            if (dstFmt == AVPixelFormat.AV_PIX_FMT_YUV420P)
            {
                int dstUStride = _yuvFrame->linesize[1];
                int dstVStride = _yuvFrame->linesize[2];
                byte* dstU = _yuvFrame->data[1];
                byte* dstV = _yuvFrame->data[2];
                for (int y = 0; y < ch; y++)
                {
                    NativeMemory.Copy(srcU + y * srcUStride, dstU + y * dstUStride, (nuint)cw);
                    NativeMemory.Copy(srcV + y * srcVStride, dstV + y * dstVStride, (nuint)cw);
                }
                return;
            }

            // NV12 UV
            int dstUVStride = _yuvFrame->linesize[1];
            byte* dstUV = _yuvFrame->data[1];
            for (int y = 0; y < ch; y++)
            {
                InterleaveUV_SIMD(srcU + y * srcUStride, srcV + y * srcVStride, dstUV + y * dstUVStride, cw);
            }
        }

        /// <summary>
        /// 确保 HEVC encoder 已按指定尺寸/像素格式初始化并打开。
        /// 
        /// 约定：
        /// - 若尺寸/像素格式变化，会销毁并重建 encoder context
        /// - 对 QSV：会尽量创建并绑定 hw_device_ctx；失败则允许回退到 system-memory NV12
        /// </summary>
        /// <param name="width">目标宽度。</param>
        /// <param name="height">目标高度。</param>
        private void EnsureHevcEncoder(int width, int height)
        {
            // 尺寸变化时需要重建 encoder
            if (_hevcEncCtx != null && _hevcEncCtx->width == width && _hevcEncCtx->height == height && _hevcEncCtx->codec_id == AVCodecID.AV_CODEC_ID_HEVC && _hevcEncCtx->pix_fmt == EncoderPixelFormat && ffmpeg.avcodec_is_open(_hevcEncCtx) != 0)
            {
                return;
            }

            // 新版 FFmpeg 已移除 avcodec_close；最稳妥的方式是直接重建 context。
            if (_hevcEncCtx != null)
            {
                var c = _hevcEncCtx;
                ffmpeg.avcodec_free_context(&c);
                _hevcEncCtx = null;
            }

            TryInitHevcEncoder(width, height);
        }

        /// <summary>
        /// 将 <see cref="HevcEncoderKind"/> 映射到 FFmpeg encoder name(实例级，供 session init 使用)。
        /// </summary>
        /// <param name="kind">编码器类型。</param>
        /// <returns>FFmpeg encoder name。</returns>
        private static string EncoderKindToFfmpegName(HevcEncoderKind kind)
        {
            return kind switch
            {
                HevcEncoderKind.Nvenc => "hevc_nvenc",
                HevcEncoderKind.IntelQsv => "hevc_qsv",
                HevcEncoderKind.Amf => "hevc_amf",
                _ => throw new ArgumentOutOfRangeException(nameof(kind), "不支持的编码器类型"),
            };
        }

        /// <summary>
        /// 初始化并打开 HEVC encoder(创建 codec/context，设置基础参数与选项)。
        /// 
        /// QSV 说明：优先尝试创建并绑定 hw_device_ctx(MFX/D3D11)，但失败不视为致命错误，
        /// 因为部分环境仍可使用 system-memory NV12 输入进行编码。
        /// </summary>
        /// <param name="width">编码目标宽度。</param>
        /// <param name="height">编码目标高度。</param>
        private void TryInitHevcEncoder(int width, int height)
        {
            string encoderName = EncoderKindToFfmpegName(_encoderKind);
            _hevcEnc = ffmpeg.avcodec_find_encoder_by_name(encoderName);
            if (_hevcEnc == null)
                throw new InvalidOperationException($"{encoderName} encoder not found in this FFmpeg build.");

            _hevcEncCtx = ffmpeg.avcodec_alloc_context3(_hevcEnc);
            if (_hevcEncCtx == null) throw new OutOfMemoryException("avcodec_alloc_context3 (hevc reinit)");

            _hevcEncCtx->width = width;
            _hevcEncCtx->height = height;
            _hevcEncCtx->time_base = new AVRational { num = 1, den = 1 };
            _hevcEncCtx->framerate = new AVRational { num = 1, den = 1 };
            // 本项目统一使用 NV12 输入
            _hevcEncCtx->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
            _hevcEncCtx->max_b_frames = 0;
            _hevcEncCtx->gop_size = _encoderKind == HevcEncoderKind.IntelQsv ? 1 : 2;

            // out-of-band config (hvcC)
            const int AV_CODEC_FLAG_GLOBAL_HEADER = 1 << 22;
            _hevcEncCtx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;

            // Prefer using a QSV hwdevice context when available.
            // However, some Windows environments fail av_hwdevice_ctx_create(QSV) / derive even though
            // the hevc_qsv encoder itself can still work with system-memory NV12 input.
            if (_encoderKind == HevcEncoderKind.IntelQsv)
            {
                // Free old hw device context if any.
                if (_hwDeviceCtx != null)
                {
                    var old = _hwDeviceCtx;
                    ffmpeg.av_buffer_unref(&old);
                    _hwDeviceCtx = null;
                }

                // Only attempt hwdevice initialization once per session to avoid very slow retries.
                if (!_qsvHwdeviceUnavailable && !_qsvHwdeviceAttempted)
                {
                    _qsvHwdeviceAttempted = true;

                    // Best-effort: attempt several known-good device strings.
                    AVBufferRef* devCtx = null;
                    int hwRc = ffmpeg.av_hwdevice_ctx_create(&devCtx, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, "hw", null, 0);
                    if (hwRc < 0 || devCtx == null)
                    {
                        AVBufferRef* devCtxAny = null;
                        int hwAnyRc = ffmpeg.av_hwdevice_ctx_create(&devCtxAny, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, "hw_any", null, 0);
                        if (hwAnyRc >= 0 && devCtxAny != null)
                        {
                            devCtx = devCtxAny;
                            hwRc = hwAnyRc;
                        }
                    }

                    if (hwRc >= 0 && devCtx != null)
                    {
                        _hwDeviceCtx = devCtx;
                        _hevcEncCtx->hw_device_ctx = ffmpeg.av_buffer_ref(_hwDeviceCtx);
                    }
                    else
                    {
                        _qsvHwdeviceUnavailable = true;
                        ProbeLog($"[qsv] av_hwdevice_ctx_create(QSV) failed rc={FormatRc(hwRc)} ({TryFormatFfmpegError(hwRc)}); continuing without hw_device_ctx");
                    }
                }
            }

            ApplyEncoderOptions(_hevcEncCtx);

            int rc;
            if (_encoderKind == HevcEncoderKind.IntelQsv)
            {
                // Prefer VDEnc (low_power=1) when supported; fall back to low_power=0.
                _ = ffmpeg.av_opt_set_int(_hevcEncCtx->priv_data, "low_power", 1, 0);
                rc = ffmpeg.avcodec_open2(_hevcEncCtx, _hevcEnc, null);
                if (rc < 0)
                {
                    ProbeLog($"[qsv] avcodec_open2 low_power=1 failed rc={FormatRc(rc)} ({TryFormatFfmpegError(rc)}); retry low_power=0");
                    _ = ffmpeg.av_opt_set_int(_hevcEncCtx->priv_data, "low_power", 0, 0);
                    rc = ffmpeg.avcodec_open2(_hevcEncCtx, _hevcEnc, null);
                }
            }
            else
            {
                rc = ffmpeg.avcodec_open2(_hevcEncCtx, _hevcEnc, null);
            }
            if (rc < 0)
            {
                var c = _hevcEncCtx;
                ffmpeg.avcodec_free_context(&c);
                _hevcEncCtx = null;
                ThrowIfError(rc, $"avcodec_open2 ({encoderName})");
            }
        }

        /// <summary>
        /// 按当前 <c>_encoderKind</c> 设置 encoder 选项(throughput-first)。
        /// 
        /// 策略：best-effort，FFmpeg 不支持的选项会被忽略。
        /// </summary>
        /// <param name="ctx">codec context(必须已分配且 priv_data 可用)。</param>
        private void ApplyEncoderOptions(AVCodecContext* ctx)
        {
            if (ctx == null || ctx->priv_data == null) return;

            if (_encoderKind == HevcEncoderKind.Nvenc)
            {
                _ = ffmpeg.av_opt_set(ctx->priv_data, "preset", "p2", 0); // fast preset for still-image
                _ = ffmpeg.av_opt_set(ctx->priv_data, "rc", "constqp", 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "qp", _qp, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "bf", 0, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "repeat_headers", 1, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "zerolatency", 1, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "rc-lookahead", 0, 0);
                return;
            }

            if (_encoderKind == HevcEncoderKind.IntelQsv)
            {
                // Throughput-first defaults (size/quality less important).
                // Best-effort: unsupported options are ignored by FFmpeg.
                _ = ffmpeg.av_opt_set(ctx->priv_data, "preset", "veryfast", 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "global_quality", _qp, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "bf", 0, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "repeat_headers", 1, 0);

                // Reduce pipeline latency / buffering.
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "async_depth", 1, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "look_ahead_depth", 0, 0);

                // Prefer simpler RC behavior.
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "extbrc", 0, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "low_delay_brc", 0, 0);

                // Extra throughput-oriented knobs.
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "rdo", 0, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "mbbrc", 0, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "dblk_idc", 2, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "gpb", 0, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "forced_idr", 1, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "load_plugin", 2, 0); // hevc_hw
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "pic_timing_sei", 0, 0);
                return;
            }

            if (_encoderKind == HevcEncoderKind.Amf)
            {
                // AMF：偏低延迟/速度优先的参数(面向 still-image)
                _ = ffmpeg.av_opt_set(ctx->priv_data, "usage", "lowlatency", 0);
                _ = ffmpeg.av_opt_set(ctx->priv_data, "quality", "speed", 0);
                _ = ffmpeg.av_opt_set(ctx->priv_data, "rc", "cqp", 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "qp_i", _qp, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "qp_p", _qp, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "bf", 0, 0);
                _ = ffmpeg.av_opt_set_int(ctx->priv_data, "repeat_headers", 1, 0);
                return;
            }

            // Generic (try common knobs, ignore if unsupported)
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "bf", 0, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "qp", _qp, 0);
            _ = ffmpeg.av_opt_set_int(ctx->priv_data, "repeat_headers", 1, 0);
        }

        /// <summary>
        /// 编码单帧并输出 Annex-B bitstream 到内存(<see cref="MemoryStream"/> backing buffer)。
        /// 
        /// 备注：该方法包含一次 drain/reset(send EOF)以确保收集完整 packet。
        /// 对部分 encoder(如 AMF/QSV)drain 后可能进入 EOF 状态，因此会按需重建 encoder。
        /// </summary>
        /// <param name="frame">要编码的 frame。</param>
        /// <param name="hvcc">hvcc 输出缓存(如为 null 且 extradata 可用则会填充)。</param>
        /// <returns>Annex-B bitstream(ReadOnlyMemory，引用内部 buffer)。</returns>
        private ReadOnlyMemory<byte> EncodeSingleFrameToAnnexBToMemory(AVFrame* frame, ref byte[]? hvcc)
        {
            EnsureHevcEncoder(frame->width, frame->height);
            _hevcAnnexBStream.Position = 0;
            _hevcAnnexBStream.SetLength(0);

            ffmpeg.av_packet_unref(_hevcPkt);

            // Some encoders can enter a drained (EOF) state after a flush.
            // If that happens, recreate the encoder context and retry once.
            int sendRc = ffmpeg.avcodec_send_frame(_hevcEncCtx, frame);
            if (sendRc == ffmpeg.AVERROR_EOF)
            {
                RecreateHevcEncoder(frame->width, frame->height);
                sendRc = ffmpeg.avcodec_send_frame(_hevcEncCtx, frame);
            }
            ThrowIfError(sendRc, "avcodec_send_frame");

            while (true)
            {
                int ret = ffmpeg.avcodec_receive_packet(_hevcEncCtx, _hevcPkt);
                if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF) break;
                ThrowIfError(ret, "avcodec_receive_packet");

                _hevcAnnexBStream.Write(new ReadOnlySpan<byte>(_hevcPkt->data, _hevcPkt->size));
                ffmpeg.av_packet_unref(_hevcPkt);
            }

            // 统一 drain 一次以收集剩余 packet，然后重置 encoder。
            // NVENC/QSV 通常 flush_buffers 足够；AMF 在部分情况下需要重建。
            {
                int flushRc = ffmpeg.avcodec_send_frame(_hevcEncCtx, null);
                if (flushRc != ffmpeg.AVERROR_EOF)
                {
                    ThrowIfError(flushRc, "avcodec_send_frame (drain)");
                }

                while (true)
                {
                    int ret = ffmpeg.avcodec_receive_packet(_hevcEncCtx, _hevcPkt);
                    if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF) break;
                    ThrowIfError(ret, "avcodec_receive_packet (drain)");

                    _hevcAnnexBStream.Write(new ReadOnlySpan<byte>(_hevcPkt->data, _hevcPkt->size));
                    ffmpeg.av_packet_unref(_hevcPkt);
                }

                if (_encoderKind is HevcEncoderKind.Amf or HevcEncoderKind.IntelQsv)
                {
                    RecreateHevcEncoder(frame->width, frame->height);
                }
                else
                {
                    ffmpeg.avcodec_flush_buffers(_hevcEncCtx);
                }
            }

            if (hvcc == null && _hevcEncCtx->extradata != null && _hevcEncCtx->extradata_size > 0)
            {
                hvcc = new byte[_hevcEncCtx->extradata_size];
                Marshal.Copy((nint)_hevcEncCtx->extradata, hvcc, 0, hvcc.Length);
            }

            if (_hevcAnnexBStream.Length == 0) throw new InvalidOperationException("hevc encoder produced no packets");
            if (!_hevcAnnexBStream.TryGetBuffer(out ArraySegment<byte> seg))
            {
                // Should not happen for expandable MemoryStream, but keep a safe fallback.
                return _hevcAnnexBStream.ToArray();
            }

            int len = checked((int)_hevcAnnexBStream.Length);
            return new ReadOnlyMemory<byte>(seg.Array!, seg.Offset, len);
        }

        /// <summary>
        /// <see cref="EncodeSingleFrameToAnnexBToMemory"/> 的便捷封装，返回新分配的 byte[]。
        /// </summary>
        /// <param name="frame">要编码的 frame。</param>
        /// <param name="hvcc">hvcc 输出缓存。</param>
        /// <returns>Annex-B bytes。</returns>
        private byte[] EncodeSingleFrameToAnnexB(AVFrame* frame, ref byte[]? hvcc)
        {
            var mem = EncodeSingleFrameToAnnexBToMemory(frame, ref hvcc);
            return mem.Span.ToArray();
        }

        /// <summary>
        /// 销毁并重建 HEVC encoder。
        /// 
        /// 用途：从 encoder 的 stale/EOF 状态恢复，或在某些 encoder(例如 AMF)drain 后继续工作。
        /// </summary>
        /// <param name="width">目标宽度。</param>
        /// <param name="height">目标高度。</param>
        private void RecreateHevcEncoder(int width, int height)
        {
            if (_hevcEncCtx != null)
            {
                var c = _hevcEncCtx;
                ffmpeg.avcodec_free_context(&c);
                _hevcEncCtx = null;
            }

            TryInitHevcEncoder(width, height);
        }

        /// <summary>
        /// 释放所有 native/managed 资源。
        /// 
        /// 重要：该类持有多个 FFmpeg 资源(AVCodecContext/AVFrame/SwsContext/AVPacket)以及 TurboJPEG handle，
        /// 必须显式 Dispose 才能及时释放 native 内存。
        /// </summary>
        public void Dispose()
        {
            if (_sws != null)
            {
                ffmpeg.sws_freeContext(_sws);
                _sws = null;
            }

            if (_yuvFrame != null)
            {
                var f = _yuvFrame;
                ffmpeg.av_frame_free(&f);
                _yuvFrame = null;
            }

            if (_hevcPkt != null)
            {
                var p = _hevcPkt;
                ffmpeg.av_packet_free(&p);
                _hevcPkt = null;
            }

            if (_hevcEncCtx != null)
            {
                var c = _hevcEncCtx;
                ffmpeg.avcodec_free_context(&c);
                _hevcEncCtx = null;
            }

            if (_hwDeviceCtx != null)
            {
                var hw = _hwDeviceCtx;
                ffmpeg.av_buffer_unref(&hw);
                _hwDeviceCtx = null;
            }

            if (_jpegFrame != null)
            {
                var f = _jpegFrame;
                ffmpeg.av_frame_free(&f);
                _jpegFrame = null;
            }

            if (_jpegPkt != null)
            {
                var p = _jpegPkt;
                ffmpeg.av_packet_free(&p);
                _jpegPkt = null;
            }

            if (_jpegDecCtx != null)
            {
                var c = _jpegDecCtx;
                ffmpeg.avcodec_free_context(&c);
                _jpegDecCtx = null;
            }

            if (_tjDec != 0)
            {
                _ = TurboJpegNative.tjDestroy(_tjDec);
                _tjDec = 0;
            }

            _tjY = null;
            _tjU = null;
            _tjV = null;
        }
    }

    /// <summary>
    /// 统一的 FFmpeg error handling：当返回值为负数时抛异常。
    /// 
    /// FFmpeg API 约定：
    /// - 返回值 &gt;= 0 表示成功(或成功的结果值)
    /// - 返回值 &lt; 0 表示错误码(通常是 -AVERROR_xxx)
    /// </summary>
    /// <param name="error">FFmpeg return code。</param>
    /// <param name="api">API 名称/上下文，用于错误信息。</param>
    private static void ThrowIfError(int error, string api)
    {
        if (error >= 0) return;
        throw new InvalidOperationException($"{api} failed: {AvStrError(error)}");
    }

    /// <summary>
    /// 将 FFmpeg error code 格式化为可读字符串(av_strerror)。
    /// </summary>
    /// <param name="error">FFmpeg error code(负数)。</param>
    /// <returns>错误说明文本(尽力而为)。</returns>
    private static string AvStrError(int error)
    {
        const int bufferSize = 1024;
        byte* buffer = stackalloc byte[bufferSize];
        ffmpeg.av_strerror(error, buffer, (ulong)bufferSize);
        return Marshal.PtrToStringAnsi((nint)buffer) ?? $"ffmpeg error {error}";
    }
}
