using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.IO;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FFmpeg.AutoGen;

namespace HeifEncoder.NativeLib;

public static unsafe class Exports
{
    private static readonly object s_lastErrorLock = new();
    private static string? s_lastError;

    private static void ClearLastError()
    {
        lock (s_lastErrorLock)
        {
            s_lastError = null;
        }
    }

    private static void SetLastError(Exception ex)
    {
        // 保持简单：存一段对调用方安全的错误信息。
        lock (s_lastErrorLock)
        {
            s_lastError = ex.ToString();
        }
    }

    // 返回使用 CoTaskMemAlloc 分配的 UTF-16 字符串。
    // 调用方必须用 FreeBuffer 释放。
    [UnmanagedCallersOnly(EntryPoint = "GetLastErrorMessage", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int GetLastErrorMessage(nint* outUtf16, int* outCharLength)
    {
        try
        {
            if (outUtf16 == null) throw new ArgumentNullException(nameof(outUtf16));
            if (outCharLength == null) throw new ArgumentNullException(nameof(outCharLength));

            string msg;
            lock (s_lastErrorLock)
            {
                msg = s_lastError ?? string.Empty;
            }
            *outUtf16 = msg.Length == 0 ? 0 : Marshal.StringToCoTaskMemUni(msg);
            *outCharLength = msg.Length;
            return 0;
        }
        catch
        {
            if (outUtf16 != null) *outUtf16 = 0;
            if (outCharLength != null) *outCharLength = 0;
            return -1;
        }
    }
    // -------------------- ABI 说明 --------------------
    //
    // QP(Quantization Parameter，量化参数)
    // - 用于控制画质/体积/速度的权衡。
    // - QP 越小：画质越好，文件通常更大(编码通常也更慢)。
    // - QP 越大：画质越差，文件通常更小(编码通常也更快)。
    // - 常见范围大约是 1..51(不同编码器可能略有差异)。本项目里 qp<=0 表示“使用默认值”。
    //
    // Encoder kind(ABI)
    // - 0=None, 1=保留, 2=Intel(QSV), 3=NVENC, 4=AMF
    //
    // Encoder availability mask(ABI)
    // - bit0=保留, bit1=Intel(QSV), bit2=NVENC, bit3=AMF
    // - 返回的是位掩码(bitmask)，不是单个 kind。
    // - 这里是“运行时可用”探测：会尝试初始化 encoder(而不只是检查 FFmpeg 是否编译进该 encoder)。
    //
    // 内存归属(非常重要)
    // - 返回 HEIC 字节的函数会用 CoTaskMemAlloc 分配内存。
    // - 调用方必须使用 FreeBuffer(ptr) 释放。

    [UnmanagedCallersOnly(EntryPoint = "GetAvailableEncoderMask", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int GetAvailableEncoderMask()
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();
            return ImageToHeifPipeline.GetAvailableEncoderMask();
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            return 0;
        }
    }

    // 探测指定 encoderKind 是否可用。
    // encoderKind 枚举值：1=保留, 2=Intel(QSV), 3=NVENC, 4=AMF
    [UnmanagedCallersOnly(EntryPoint = "ProbeEncoderKind", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int ProbeEncoderKind(int width, int height, int qp, int encoderKind)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();
            var kind = encoderKind switch
            {
                2 => ImageToHeifPipeline.HevcEncoderKind.IntelQsv,
                3 => ImageToHeifPipeline.HevcEncoderKind.Nvenc,
                4 => ImageToHeifPipeline.HevcEncoderKind.Amf,
                _ => (ImageToHeifPipeline.HevcEncoderKind)0,
            };

            if ((int)kind == 0) return 0;
            return ImageToHeifPipeline.ProbeEncoderKind(width, height, qp, kind) ? encoderKind : 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            return 0;
        }
    }

    private static void FreeImpl(nint p)
    {
        try
        {
            if (p != 0) Marshal.FreeCoTaskMem(p);
        }
        catch
        {
            // ignore
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "FreeBuffer", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static void FreeBuffer(nint p) => FreeImpl(p);

    // CreateHeifEncoder 返回的是一个不透明 handle：本质上是指向托管对象 HeifEncoderSession 的 GCHandle。
    private static HeifEncoderSession GetSession(nint handle)
    {
        if (handle == 0) throw new ArgumentNullException(nameof(handle));
        var gch = GCHandle.FromIntPtr(handle);
        if (!gch.IsAllocated || gch.Target is not HeifEncoderSession session)
        {
            throw new InvalidOperationException("Invalid session handle");
        }
        return session;
    }

    // 创建一个可复用的编码器 handle。
    // - encoderKind：1=保留, 2=Intel(QSV), 3=NVENC, 4=AMF
    // - outHeifEncoder：不透明 handle；必须用 FreeHeifEncoder 释放。
    [UnmanagedCallersOnly(EntryPoint = "CreateHeifEncoder", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int CreateHeifEncoder(int qp, int encoderKind, nint* outHeifEncoder)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (outHeifEncoder == null) throw new ArgumentNullException(nameof(outHeifEncoder));

            var session = new HeifEncoderSession(qp, encoderKind);
            var gch = GCHandle.Alloc(session);
            *outHeifEncoder = GCHandle.ToIntPtr(gch);
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            if (outHeifEncoder != null) *outHeifEncoder = 0;
            return -1;
        }
    }

    // 配置该编码器会话的 tiling。
    // tilingMode：0=off(仅在必须分块时分块), 1=auto(目前等价于 off), 2=force(总是 grid 分块)
    [UnmanagedCallersOnly(EntryPoint = "SetHeifEncoderTiling", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int SetHeifEncoderTiling(nint heifEncoder, int tileWidth, int tileHeight, int tilingMode)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();
            var session = GetSession(heifEncoder);
            session.SetTiling(tileWidth, tileHeight, tilingMode);
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            return -1;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "EncodeJpegBytes", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeJpegBytes(nint heifEncoder, byte* jpegBytes, int jpegLength, nint* outHeicBytes, int* outHeicLength)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (jpegBytes == null) throw new ArgumentNullException(nameof(jpegBytes));
            if (jpegLength <= 0) throw new ArgumentOutOfRangeException(nameof(jpegLength));
            if (outHeicBytes == null) throw new ArgumentNullException(nameof(outHeicBytes));
            if (outHeicLength == null) throw new ArgumentNullException(nameof(outHeicLength));

            var session = GetSession(heifEncoder);
            var jpegSpan = new ReadOnlySpan<byte>(jpegBytes, jpegLength);

            using var writer = new CoTaskMemHeifWriter(initialCapacity: Math.Min(Math.Max(jpegLength, 64 * 1024), 8 * 1024 * 1024));
            _ = session.EncodeJpegToWriter(jpegSpan, writer);
            nint p = writer.Detach(out int outLen);
            *outHeicBytes = p;
            *outHeicLength = outLen;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            return -1;
        }
    }

    // Streaming write callback:
    // int __stdcall write(void* user, const uint8_t* data, int len)
    // Return 0 on success; non-zero to abort.
    [UnmanagedCallersOnly(EntryPoint = "EncodeJpegBytesToCallback", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeJpegBytesToCallback(nint heifEncoder, byte* jpegBytes, int jpegLength, nint writeFn, nint user, long* outWritten)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (jpegBytes == null) throw new ArgumentNullException(nameof(jpegBytes));
            if (jpegLength <= 0) throw new ArgumentOutOfRangeException(nameof(jpegLength));
            if (writeFn == 0) throw new ArgumentNullException(nameof(writeFn));

            var session = GetSession(heifEncoder);
            var writer = new CallbackHeifWriter(writeFn, user);
            var jpegSpan = new ReadOnlySpan<byte>(jpegBytes, jpegLength);
            long written = session.EncodeJpegToWriter(jpegSpan, writer);
            if (outWritten != null) *outWritten = written;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            if (outWritten != null) *outWritten = 0;
            return -1;
        }
    }

    // Encode a JPEG file directly from disk to the streaming callback without allocating a managed byte[].
    // The file is read into a single av_malloc buffer.
    [UnmanagedCallersOnly(EntryPoint = "EncodeJpegFileToCallback", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeJpegFileToCallback(nint heifEncoder, char* jpegPath, nint writeFn, nint user, long* outWritten)
    {
        byte* p = null;
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (jpegPath == null) throw new ArgumentNullException(nameof(jpegPath));
            if (writeFn == 0) throw new ArgumentNullException(nameof(writeFn));

            string path = Marshal.PtrToStringUni((nint)jpegPath) ?? string.Empty;
            if (path.Length == 0) throw new ArgumentException("Empty jpegPath", nameof(jpegPath));

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long len64 = fs.Length;
            if (len64 <= 0) throw new InvalidOperationException("Input JPEG is empty");
            if (len64 > int.MaxValue) throw new InvalidOperationException("Input JPEG is too large");
            int len = (int)len64;

            p = (byte*)ffmpeg.av_malloc((nuint)len);
            if (p == null) throw new OutOfMemoryException("av_malloc (jpeg input)");

            var dst = new Span<byte>(p, len);
            int off = 0;
            while (off < len)
            {
                int n = fs.Read(dst[off..]);
                if (n <= 0) throw new EndOfStreamException("Unexpected EOF while reading JPEG");
                off += n;
            }

            var session = GetSession(heifEncoder);
            var writer = new CallbackHeifWriter(writeFn, user);
            long written = session.EncodeJpegToWriter(dst, writer);
            if (outWritten != null) *outWritten = written;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            if (outWritten != null) *outWritten = 0;
            return -1;
        }
        finally
        {
            if (p != null) ffmpeg.av_free(p);
        }
    }

    // -------------------- Batch JPEG pipeline (parallel decode, single-thread ordered encode) --------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct JpegBatchJobDesc
    {
        public int JobId;      // managed-assigned stable id for events/mapping
        public int InputKind;   // 1=file path, 2=jpeg bytes
        public int OutputKind;  // 1=callback, 2=file path

        public nint InputPathUtf16;   // UTF-16 (wchar_t*) valid during NextJob callback only
        public nint OutputPathUtf16;  // UTF-16 (wchar_t*) valid during NextJob callback only

        public nint JpegBytes;        // pointer to JPEG bytes (unmanaged or pinned)
        public int JpegLength;
        public int OwnsJpegBytes;     // 1 if native should free JpegBytes when done (NativeMemory.Free)

        // Stream input (InputKind=3): native reads from ReadFn until EOF.
        public nint ReadFn;           // int Read(user, dst, len) -> bytes read (0=EOF, <0=error)
        public nint ReadUser;

        public nint WriteFn;          // callback output only
        public nint User;             // callback output only
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int JpegBatchNextJobCallback(nint user, JpegBatchJobDesc* job);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void JpegBatchEventCallback(nint user, int status, int jobId);

    // One-shot simplified batch API:
    // - Pull jobs via NextJob callback on the calling thread
    // - Decode in parallel, encode in order
    // - Returns: 0=OK, -1=error (GetLastErrorMessage)
    [UnmanagedCallersOnly(EntryPoint = "RunJpegBatch", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int RunJpegBatch(nint heifEncoder, int maxParallelDecoders, int maxInFlight, nint nextJobFn, nint nextJobUser, nint doneFn)
    {
        return RunJpegBatchCore(heifEncoder, maxParallelDecoders, maxInFlight, nextJobFn, nextJobUser, doneFn, eventFn: 0, eventUser: 0);
    }

    // Extended batch API with optional per-job events.
    // event status: 1=Started (encode-stage), 2=Completed
    [UnmanagedCallersOnly(EntryPoint = "RunJpegBatchWithEvents", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int RunJpegBatchWithEvents(nint heifEncoder, int maxParallelDecoders, int maxInFlight, nint nextJobFn, nint nextJobUser, nint doneFn, nint eventFn, nint eventUser)
    {
        return RunJpegBatchCore(heifEncoder, maxParallelDecoders, maxInFlight, nextJobFn, nextJobUser, doneFn, eventFn, eventUser);
    }

    private static int RunJpegBatchCore(nint heifEncoder, int maxParallelDecoders, int maxInFlight, nint nextJobFn, nint nextJobUser, nint doneFn, nint eventFn, nint eventUser)
    {
        JpegBatchEncoder? batch = null;
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();
            if (heifEncoder == 0) throw new ArgumentNullException(nameof(heifEncoder));
            if (nextJobFn == 0) throw new ArgumentNullException(nameof(nextJobFn));

            var session = GetSession(heifEncoder);
            batch = new JpegBatchEncoder(session, maxParallelDecoders, maxInFlight, doneFn, eventFn, eventUser);

            var next = (delegate* unmanaged[Stdcall]<nint, JpegBatchJobDesc*, int>)nextJobFn;
            long seq = 0;
            while (true)
            {
                JpegBatchJobDesc d = default;
                int has = next(nextJobUser, &d);
                if (has == 0) break;
                if (has < 0) throw new InvalidOperationException("NextJob callback reported failure");

                var inputKind = (JpegBatchEncoder.InputKind)d.InputKind;
                var outputKind = (JpegBatchEncoder.OutputKind)d.OutputKind;
                if (inputKind != JpegBatchEncoder.InputKind.FilePath && inputKind != JpegBatchEncoder.InputKind.JpegBytes && inputKind != JpegBatchEncoder.InputKind.StreamCallback)
                    throw new ArgumentOutOfRangeException("InputKind");
                if (outputKind != JpegBatchEncoder.OutputKind.Callback && outputKind != JpegBatchEncoder.OutputKind.FilePath)
                    throw new ArgumentOutOfRangeException("OutputKind");

                // Assign seq in the same order we pull jobs.
                seq = batch.ReserveNextSeq();

                try
                {
                    if (inputKind == JpegBatchEncoder.InputKind.FilePath)
                    {
                        if (d.InputPathUtf16 == 0) throw new ArgumentNullException("InputPathUtf16");
                        if (d.OutputPathUtf16 == 0) throw new ArgumentNullException("OutputPathUtf16");
                        string inPath = Marshal.PtrToStringUni(d.InputPathUtf16) ?? string.Empty;
                        string outPath = Marshal.PtrToStringUni(d.OutputPathUtf16) ?? string.Empty;
                        if (inPath.Length == 0) throw new ArgumentException("Empty input path");
                        if (outPath.Length == 0) throw new ArgumentException("Empty output path");

                        var job = new JpegBatchEncoder.Job(seq, d.JobId, inPath, JpegBatchEncoder.OutputKind.FilePath, outPath, writeFn: 0, user: 0);
                        batch.Enqueue(in job);
                    }
                    else if (inputKind == JpegBatchEncoder.InputKind.StreamCallback)
                    {
                        if (d.ReadFn == 0) throw new ArgumentNullException("ReadFn");
                        if (outputKind == JpegBatchEncoder.OutputKind.Callback && d.WriteFn == 0) throw new ArgumentNullException("WriteFn");

                        var job = new JpegBatchEncoder.Job(seq, d.JobId, d.ReadFn, d.ReadUser, outputKind, outputPath: null, writeFn: d.WriteFn, user: d.User);
                        batch.Enqueue(in job);
                    }
                    else
                    {
                        if (d.JpegBytes == 0) throw new ArgumentNullException("JpegBytes");
                        if (d.JpegLength <= 0) throw new ArgumentOutOfRangeException("JpegLength");
                        if (outputKind == JpegBatchEncoder.OutputKind.Callback && d.WriteFn == 0) throw new ArgumentNullException("WriteFn");

                        nint jpegPtr = d.JpegBytes;
                        bool owns = d.OwnsJpegBytes != 0;

                        // If caller does NOT hand over ownership, copy into native-owned memory.
                        if (!owns)
                        {
                            nint copy = (nint)NativeMemory.Alloc((nuint)d.JpegLength);
                            if (copy == 0) throw new OutOfMemoryException("NativeMemory.Alloc (jpeg enqueue copy)");
                            try
                            {
                                NativeMemory.Copy((void*)jpegPtr, (void*)copy, (nuint)d.JpegLength);
                            }
                            catch
                            {
                                NativeMemory.Free((void*)copy);
                                throw;
                            }
                            jpegPtr = copy;
                            owns = true;
                        }

                        var job = new JpegBatchEncoder.Job(seq, d.JobId, jpegPtr, d.JpegLength, ownsJpegPtr: owns, outputKind, outputPath: null, writeFn: d.WriteFn, user: d.User);
                        batch.Enqueue(in job);
                    }
                }
                catch
                {
                    // If we were given an owned jpeg pointer but failed before enqueue completes, free it.
                    if (d.InputKind == (int)JpegBatchEncoder.InputKind.JpegBytes && d.OwnsJpegBytes != 0 && d.JpegBytes != 0)
                    {
                        try { NativeMemory.Free((void*)d.JpegBytes); } catch { }
                    }

                    // If we created a callback user handle but fail early, allow managed to free it.
                    if (outputKind == JpegBatchEncoder.OutputKind.Callback && doneFn != 0 && d.User != 0)
                    {
                        try
                        {
                            var done = (delegate* unmanaged[Stdcall]<nint, void>)doneFn;
                            done(d.User);
                        }
                        catch { }
                    }
                    throw;
                }
            }

            batch.Complete();
            batch.Wait();
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            return -1;
        }
        finally
        {
            try { batch?.Dispose(); } catch { }
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "EncodeRawBytes", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeRawBytes(nint heifEncoder, byte* pixels, int stride, int width, int height, int pixelFormat, nint* outHeicBytes, int* outHeicLength)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (outHeicBytes == null) throw new ArgumentNullException(nameof(outHeicBytes));
            if (outHeicLength == null) throw new ArgumentNullException(nameof(outHeicLength));

            AVPixelFormat fmt = pixelFormat switch
            {
                1 => AVPixelFormat.AV_PIX_FMT_RGB24,
                2 => AVPixelFormat.AV_PIX_FMT_BGR24,
                3 => AVPixelFormat.AV_PIX_FMT_RGBA,
                4 => AVPixelFormat.AV_PIX_FMT_BGRA,
                _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Unsupported pixelFormat")
            };

            var session = GetSession(heifEncoder);
            using var writer = new CoTaskMemHeifWriter();
            _ = session.EncodeRawToWriter(pixels, stride, width, height, fmt, writer);
            nint p = writer.Detach(out int outLen);
            *outHeicBytes = p;
            *outHeicLength = outLen;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            return -1;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "EncodeRawBytesToCallback", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeRawBytesToCallback(nint heifEncoder, byte* pixels, int stride, int width, int height, int pixelFormat, nint writeFn, nint user, long* outWritten)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (writeFn == 0) throw new ArgumentNullException(nameof(writeFn));

            AVPixelFormat fmt = pixelFormat switch
            {
                1 => AVPixelFormat.AV_PIX_FMT_RGB24,
                2 => AVPixelFormat.AV_PIX_FMT_BGR24,
                3 => AVPixelFormat.AV_PIX_FMT_RGBA,
                4 => AVPixelFormat.AV_PIX_FMT_BGRA,
                _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Unsupported pixelFormat")
            };

            var session = GetSession(heifEncoder);
            var writer = new CallbackHeifWriter(writeFn, user);
            long written = session.EncodeRawToWriter(pixels, stride, width, height, fmt, writer);
            if (outWritten != null) *outWritten = written;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            if (outWritten != null) *outWritten = 0;
            return -1;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "EncodeRawBytesWithAlpha", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeRawBytesWithAlpha(nint heifEncoder, byte* pixels, int stride, int width, int height, int pixelFormat, nint* outHeicBytes, int* outHeicLength)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (outHeicBytes == null) throw new ArgumentNullException(nameof(outHeicBytes));
            if (outHeicLength == null) throw new ArgumentNullException(nameof(outHeicLength));

            AVPixelFormat fmt = pixelFormat switch
            {
                3 => AVPixelFormat.AV_PIX_FMT_RGBA,
                4 => AVPixelFormat.AV_PIX_FMT_BGRA,
                _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Alpha requires pixelFormat=3(RGBA) or 4(BGRA)")
            };

            var session = GetSession(heifEncoder);
            using var writer = new CoTaskMemHeifWriter();
            _ = session.EncodeRawToWriterWithAlpha(pixels, stride, width, height, fmt, writer);
            nint p = writer.Detach(out int outLen);
            *outHeicBytes = p;
            *outHeicLength = outLen;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            return -1;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "EncodeRawBytesToCallbackWithAlpha", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeRawBytesToCallbackWithAlpha(nint heifEncoder, byte* pixels, int stride, int width, int height, int pixelFormat, nint writeFn, nint user, long* outWritten)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (writeFn == 0) throw new ArgumentNullException(nameof(writeFn));

            AVPixelFormat fmt = pixelFormat switch
            {
                3 => AVPixelFormat.AV_PIX_FMT_RGBA,
                4 => AVPixelFormat.AV_PIX_FMT_BGRA,
                _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Alpha requires pixelFormat=3(RGBA) or 4(BGRA)")
            };

            var session = GetSession(heifEncoder);
            var writer = new CallbackHeifWriter(writeFn, user);
            long written = session.EncodeRawToWriterWithAlpha(pixels, stride, width, height, fmt, writer);
            if (outWritten != null) *outWritten = written;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            if (outWritten != null) *outWritten = 0;
            return -1;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "EncodeRawBytesWithAlphaEx", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeRawBytesWithAlphaEx(nint heifEncoder, byte* pixels, int stride, int width, int height, int pixelFormat, int premultipliedAlpha, nint* outHeicBytes, int* outHeicLength)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (outHeicBytes == null) throw new ArgumentNullException(nameof(outHeicBytes));
            if (outHeicLength == null) throw new ArgumentNullException(nameof(outHeicLength));

            bool premul = premultipliedAlpha != 0;

            AVPixelFormat fmt = pixelFormat switch
            {
                3 => AVPixelFormat.AV_PIX_FMT_RGBA,
                4 => AVPixelFormat.AV_PIX_FMT_BGRA,
                _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Alpha requires pixelFormat=3(RGBA) or 4(BGRA)")
            };

            var session = GetSession(heifEncoder);
            using var writer = new CoTaskMemHeifWriter();
            _ = session.EncodeRawToWriterWithAlpha(pixels, stride, width, height, fmt, writer, premul);
            nint p = writer.Detach(out int outLen);
            *outHeicBytes = p;
            *outHeicLength = outLen;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            return -1;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "EncodeRawBytesToCallbackWithAlphaEx", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static int EncodeRawBytesToCallbackWithAlphaEx(nint heifEncoder, byte* pixels, int stride, int width, int height, int pixelFormat, int premultipliedAlpha, nint writeFn, nint user, long* outWritten)
    {
        try
        {
            ClearLastError();
            FfmpegVectorsMinimalInit.EnsureInitialized();

            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (writeFn == 0) throw new ArgumentNullException(nameof(writeFn));

            bool premul = premultipliedAlpha != 0;

            AVPixelFormat fmt = pixelFormat switch
            {
                3 => AVPixelFormat.AV_PIX_FMT_RGBA,
                4 => AVPixelFormat.AV_PIX_FMT_BGRA,
                _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Alpha requires pixelFormat=3(RGBA) or 4(BGRA)")
            };

            var session = GetSession(heifEncoder);
            var writer = new CallbackHeifWriter(writeFn, user);
            long written = session.EncodeRawToWriterWithAlpha(pixels, stride, width, height, fmt, writer, premul);
            if (outWritten != null) *outWritten = written;
            return 0;
        }
        catch (Exception ex)
        {
            SetLastError(ex);
            if (outWritten != null) *outWritten = 0;
            return -1;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "FreeHeifEncoder", CallConvs = new[] { typeof(CallConvStdcall) })]
    public static void FreeHeifEncoder(nint heifEncoder)
    {
        try
        {
            if (heifEncoder == 0) return;
            var gch = GCHandle.FromIntPtr(heifEncoder);
            if (gch.IsAllocated && gch.Target is HeifEncoderSession session)
            {
                session.Dispose();
            }
            if (gch.IsAllocated) gch.Free();
        }
        catch
        {
            // ignore
        }
    }
}
