using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using FFmpeg.AutoGen;

namespace HeifEncoder.NativeLib;

internal sealed unsafe class JpegBatchEncoder : IDisposable
{
    private static void ThrowIfError(int rc, string what)
    {
        if (rc < 0) throw new InvalidOperationException($"{what} failed (rc={rc})");
    }

    internal enum OutputKind : int
    {
        Callback = 1,
        FilePath = 2,
    }

    internal enum InputKind : int
    {
        FilePath = 1,
        JpegBytes = 2,
        StreamCallback = 3,
    }

    internal readonly struct Job
    {
        public readonly long Seq;
        public readonly int JobId;
        public readonly InputKind InputKind;
        public readonly string? InputPath;
        public readonly nint JpegPtr;
        public readonly int JpegLen;
        public readonly bool OwnsJpegPtr;

        public readonly nint ReadFn;
        public readonly nint ReadUser;

        public readonly OutputKind OutputKind;
        public readonly string? OutputPath;
        public readonly nint WriteFn;
        public readonly nint User;

        public Job(long seq, int jobId, string inputPath, OutputKind outKind, string? outputPath, nint writeFn, nint user)
        {
            Seq = seq;
            JobId = jobId;
            InputKind = InputKind.FilePath;
            InputPath = inputPath;
            JpegPtr = 0;
            JpegLen = 0;
            OwnsJpegPtr = false;

            ReadFn = 0;
            ReadUser = 0;

            OutputKind = outKind;
            OutputPath = outputPath;
            WriteFn = writeFn;
            User = user;
        }

        public Job(long seq, int jobId, nint jpegPtr, int jpegLen, bool ownsJpegPtr, OutputKind outKind, string? outputPath, nint writeFn, nint user)
        {
            Seq = seq;
            JobId = jobId;
            InputKind = InputKind.JpegBytes;
            InputPath = null;
            JpegPtr = jpegPtr;
            JpegLen = jpegLen;
            OwnsJpegPtr = ownsJpegPtr;

            ReadFn = 0;
            ReadUser = 0;

            OutputKind = outKind;
            OutputPath = outputPath;
            WriteFn = writeFn;
            User = user;
        }

        public Job(long seq, int jobId, nint readFn, nint readUser, OutputKind outKind, string? outputPath, nint writeFn, nint user)
        {
            Seq = seq;
            JobId = jobId;
            InputKind = InputKind.StreamCallback;
            InputPath = null;
            JpegPtr = 0;
            JpegLen = 0;
            OwnsJpegPtr = false;

            ReadFn = readFn;
            ReadUser = readUser;

            OutputKind = outKind;
            OutputPath = outputPath;
            WriteFn = writeFn;
            User = user;
        }
    }

    internal enum ResultKind : int
    {
        Frame = 1,
        FallbackJpegBytes = 2,
        FallbackJpegFile = 3,
    }

    internal readonly struct Result
    {
        public readonly long Seq;
        public readonly ResultKind Kind;
        public readonly Job Job;
        public readonly nint Frame;
        public readonly int FrameFormat;
        public readonly int Width;
        public readonly int Height;

        public Result(long seq, ResultKind kind, in Job job, nint frame, int frameFormat, int width, int height)
        {
            Seq = seq;
            Kind = kind;
            Job = job;
            Frame = frame;
            FrameFormat = frameFormat;
            Width = width;
            Height = height;
        }
    }

    private sealed class NativeStreamWriteState
    {
        public readonly Stream Stream;
        public byte[] Buffer = new byte[64 * 1024];
        public Exception? Error;

        public NativeStreamWriteState(Stream stream) => Stream = stream;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int NativeStreamWriteCallback(nint user, nint data, int len)
    {
        if (user == 0) return 1;
        var gch = GCHandle.FromIntPtr(user);
        var state = (NativeStreamWriteState)gch.Target!;

        if (state.Error != null) return 1;
        if (len <= 0) return 0;

        try
        {
            if (state.Buffer == null || state.Buffer.Length < len)
                state.Buffer = new byte[Math.Max(len, 64 * 1024)];

            Marshal.Copy(data, state.Buffer, 0, len);
            state.Stream.Write(state.Buffer, 0, len);
            return 0;
        }
        catch (Exception ex)
        {
            state.Error = ex;
            return 1;
        }
    }

    private readonly HeifEncoderSession _session;
    private readonly int _maxParallel;
    private readonly BlockingCollection<Job> _jobs;
    private readonly BlockingCollection<Result> _results;
    private readonly CancellationTokenSource _cts = new();

    private readonly bool _encoderUsesNv12;

    private readonly Task[] _decodeWorkers;
    private readonly Task _encodeWorker;

    private readonly nint _doneFn;

    private readonly nint _eventFn;
    private readonly nint _eventUser;

    private long _nextSeq;

    private volatile Exception? _backgroundError;

    public JpegBatchEncoder(HeifEncoderSession session, int maxParallel, int maxInFlight, nint doneFn, nint eventFn, nint eventUser)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _maxParallel = Math.Max(1, maxParallel);
        if (maxInFlight <= 0) maxInFlight = _maxParallel;

        _encoderUsesNv12 = session.EncoderUsesNv12;

        _doneFn = doneFn;

        _eventFn = eventFn;
        _eventUser = eventUser;

        _jobs = new BlockingCollection<Job>(boundedCapacity: maxInFlight);
        _results = new BlockingCollection<Result>(boundedCapacity: maxInFlight);

        _decodeWorkers = new Task[_maxParallel];
        for (int i = 0; i < _decodeWorkers.Length; i++)
            _decodeWorkers[i] = Task.Run(DecodeWorkerLoop);

        // When all decoders complete, signal end of results.
        _ = Task.Run(() =>
        {
            try { Task.WaitAll(_decodeWorkers); }
            catch { }
            finally { try { _results.CompleteAdding(); } catch { } }
        });

        _encodeWorker = Task.Run(EncodeWorkerLoop);
    }

    public long ReserveNextSeq() => Interlocked.Increment(ref _nextSeq) - 1;

    public void Enqueue(in Job job)
    {
        ThrowIfFaulted();
        _jobs.Add(job, _cts.Token);
    }

    public void Complete() => _jobs.CompleteAdding();

    public void Wait()
    {
        ThrowIfFaulted();
        try
        {
            _encodeWorker.Wait();
            Task.WaitAll(_decodeWorkers);
            ThrowIfFaulted();
        }
        catch (AggregateException ae)
        {
            _backgroundError = _backgroundError ?? ae.Flatten();
            ThrowIfFaulted();
        }
    }

    public void Cancel()
    {
        try { _cts.Cancel(); } catch { }
        try { _jobs.CompleteAdding(); } catch { }
        try { _results.CompleteAdding(); } catch { }
    }

    private void ThrowIfFaulted()
    {
        var ex = _backgroundError;
        if (ex != null) throw new InvalidOperationException("Batch encoder failed", ex);
    }

    private static int ReadExactly(Stream s, Span<byte> dst)
    {
        int off = 0;
        while (off < dst.Length)
        {
            int n = s.Read(dst[off..]);
            if (n <= 0) break;
            off += n;
        }
        return off;
    }

    private static void ReadFileToUnmanaged(string path, ref nint ptr, ref int cap, out int len)
    {
        var fi = new FileInfo(path);
        long len64 = fi.Length;
        if (len64 <= 0) throw new InvalidOperationException("Input JPEG is empty");
        if (len64 > int.MaxValue) throw new InvalidOperationException("Input JPEG is too large");
        len = (int)len64;

        if (ptr == 0 || cap < len)
        {
            if (ptr != 0) NativeMemory.Free((void*)ptr);
            ptr = (nint)NativeMemory.Alloc((nuint)len);
            if (ptr == 0) throw new OutOfMemoryException("NativeMemory.Alloc (jpeg input)");
            cap = len;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 128 * 1024, options: FileOptions.SequentialScan);
        var span = new Span<byte>((void*)ptr, len);
        int got = ReadExactly(fs, span);
        if (got != len) throw new EndOfStreamException("Unexpected EOF while reading JPEG file");
    }

    private static void ReadStreamCallbackToUnmanaged(nint readFn, nint readUser, ref nint ptr, ref int cap, out int len)
    {
        if (readFn == 0) throw new ArgumentNullException(nameof(readFn));
        var read = (delegate* unmanaged[Stdcall]<nint, nint, int, int>)readFn;

        const int Initial = 256 * 1024;
        const int Max = 512 * 1024 * 1024; // sanity limit

        if (ptr == 0)
        {
            ptr = (nint)NativeMemory.Alloc(Initial);
            if (ptr == 0) throw new OutOfMemoryException("NativeMemory.Alloc (stream jpeg initial)");
            cap = Initial;
        }

        int total = 0;
        while (true)
        {
            int free = cap - total;
            if (free == 0)
            {
                int newCap = checked(cap * 2);
                if (newCap <= cap || newCap > Max) throw new InvalidOperationException("JPEG stream too large");
                nint bigger = (nint)NativeMemory.Alloc((nuint)newCap);
                if (bigger == 0) throw new OutOfMemoryException("NativeMemory.Alloc (stream jpeg grow)");
                try
                {
                    NativeMemory.Copy((void*)ptr, (void*)bigger, (nuint)total);
                }
                catch
                {
                    NativeMemory.Free((void*)bigger);
                    throw;
                }
                NativeMemory.Free((void*)ptr);
                ptr = bigger;
                cap = newCap;
                free = cap - total;
            }

            int n = read(readUser, ptr + total, free);
            if (n < 0) throw new InvalidOperationException("ReadFn reported failure");
            if (n == 0) break;
            total = checked(total + n);
        }

        if (total <= 0) throw new InvalidOperationException("Input JPEG stream is empty");
        len = total;
    }

    private static void CopyIntoUnmanaged(byte* src, int len, out nint dst)
    {
        dst = (nint)NativeMemory.Alloc((nuint)len);
        if (dst == 0) throw new OutOfMemoryException("NativeMemory.Alloc (jpeg copy)");
        NativeMemory.Copy(src, (void*)dst, (nuint)len);
    }

    private static void EnsureUvTemp(ref nint u, ref nint v, ref int cap, int bytes)
    {
        if (bytes <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        if (u != 0 && v != 0 && cap >= bytes) return;

        if (u != 0) NativeMemory.Free((void*)u);
        if (v != 0) NativeMemory.Free((void*)v);

        u = (nint)NativeMemory.Alloc((nuint)bytes);
        v = (nint)NativeMemory.Alloc((nuint)bytes);
        if (u == 0 || v == 0)
        {
            if (u != 0) NativeMemory.Free((void*)u);
            if (v != 0) NativeMemory.Free((void*)v);
            u = 0;
            v = 0;
            cap = 0;
            throw new OutOfMemoryException("NativeMemory.Alloc (uv temp)");
        }
        cap = bytes;
    }

    private void DecodeWorkerLoop()
    {
        nint tj = 0;
        nint fileBuf = 0;
        int fileCap = 0;
        nint uTmp = 0;
        nint vTmp = 0;
        int uvCap = 0;

        try
        {
            tj = TurboJpegNative.tjInitDecompress();
            if (tj == 0) throw new InvalidOperationException("tjInitDecompress failed");

            byte** planes = stackalloc byte*[3];
            int* strides = stackalloc int[3];

            foreach (var job in _jobs.GetConsumingEnumerable(_cts.Token))
            {
                byte* jpegPtr;
                int jpegLen;
                bool ownsJpeg = job.OwnsJpegPtr;

                if (job.InputKind == InputKind.FilePath)
                {
                    ReadFileToUnmanaged(job.InputPath!, ref fileBuf, ref fileCap, out int len);
                    jpegPtr = (byte*)fileBuf;
                    jpegLen = len;
                    ownsJpeg = false;
                }
                else if (job.InputKind == InputKind.StreamCallback)
                {
                    ReadStreamCallbackToUnmanaged(job.ReadFn, job.ReadUser, ref fileBuf, ref fileCap, out int len);
                    jpegPtr = (byte*)fileBuf;
                    jpegLen = len;
                    ownsJpeg = false;
                }
                else
                {
                    jpegPtr = (byte*)job.JpegPtr;
                    jpegLen = job.JpegLen;
                }

                int w = 0, h = 0, subsamp = 0, colorspace = 0;
                int rc = TurboJpegNative.tjDecompressHeader3(tj, jpegPtr, (nuint)jpegLen, &w, &h, &subsamp, &colorspace);
                if (rc != 0 || w <= 0 || h <= 0 || (TurboJpegNative.TjSubsample)subsamp != TurboJpegNative.TjSubsample.TJSAMP_420)
                {
                    // Fallback path: encode JPEG bytes on single encode thread.
                    var kind = job.InputKind == InputKind.FilePath ? ResultKind.FallbackJpegFile : ResultKind.FallbackJpegBytes;
                    _results.Add(new Result(job.Seq, kind, job, frame: 0, frameFormat: 0, width: 0, height: 0), _cts.Token);
                    continue;
                }

                AVPixelFormat fmt = _encoderUsesNv12 ? AVPixelFormat.AV_PIX_FMT_NV12 : AVPixelFormat.AV_PIX_FMT_YUV420P;
                AVFrame* frame = ffmpeg.av_frame_alloc();
                if (frame == null) throw new OutOfMemoryException("av_frame_alloc (batch decoded frame)");
                try
                {
                    frame->format = (int)fmt;
                    frame->width = w;
                    frame->height = h;
                    ThrowIfError(ffmpeg.av_frame_get_buffer(frame, 32), "av_frame_get_buffer (batch decoded frame)");
                    ThrowIfError(ffmpeg.av_frame_make_writable(frame), "av_frame_make_writable (batch decoded frame)");

                    int cw = (w + 1) / 2;
                    int ch = (h + 1) / 2;

                    if (fmt == AVPixelFormat.AV_PIX_FMT_YUV420P)
                    {
                        planes[0] = frame->data[0];
                        planes[1] = frame->data[1];
                        planes[2] = frame->data[2];
                        strides[0] = frame->linesize[0];
                        strides[1] = frame->linesize[1];
                        strides[2] = frame->linesize[2];
                    }
                    else
                    {
                        // TurboJPEG only outputs planar YUV420. Decode Y directly into the NV12 Y plane,
                        // decode U/V into temporary planar buffers, then interleave into NV12 UV.
                        EnsureUvTemp(ref uTmp, ref vTmp, ref uvCap, checked(cw * ch));

                        planes[0] = frame->data[0];
                        planes[1] = (byte*)uTmp;
                        planes[2] = (byte*)vTmp;
                        strides[0] = frame->linesize[0];
                        strides[1] = cw;
                        strides[2] = cw;
                    }

                    int flags = TurboJpegNative.TJFLAG_FASTDCT | TurboJpegNative.TJFLAG_FASTUPSAMPLE;
                    rc = TurboJpegNative.tjDecompressToYUVPlanes(tj, jpegPtr, (nuint)jpegLen, planes, w, strides, h, flags);
                    if (rc != 0)
                        throw new InvalidOperationException(TurboJpegNative.GetError(tj));

                    if (fmt == AVPixelFormat.AV_PIX_FMT_NV12)
                    {
                        byte* dstUV = frame->data[1];
                        int dstUVStride = frame->linesize[1];
                        for (int yRow = 0; yRow < ch; yRow++)
                        {
                            byte* srcU = (byte*)uTmp + yRow * cw;
                            byte* srcV = (byte*)vTmp + yRow * cw;
                            byte* outUV = dstUV + yRow * dstUVStride;
                            ImageToHeifPipeline.FfmpegImageHevcCodec.InterleaveUV_SIMD(srcU, srcV, outUV, cw);
                        }
                    }

                    _results.Add(new Result(job.Seq, ResultKind.Frame, job, frame: (nint)frame, frameFormat: (int)fmt, width: w, height: h), _cts.Token);
                    frame = null;
                }
                finally
                {
                    if (frame != null)
                    {
                        var f = frame;
                        ffmpeg.av_frame_free(&f);
                    }

                    if (job.InputKind == InputKind.JpegBytes && ownsJpeg && job.JpegPtr != 0)
                    {
                        // For decode success, JPEG bytes are no longer needed.
                        NativeMemory.Free((void*)job.JpegPtr);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            _backgroundError = ex;
            Cancel();
        }
        finally
        {
            if (tj != 0) _ = TurboJpegNative.tjDestroy(tj);
            if (fileBuf != 0) NativeMemory.Free((void*)fileBuf);
            if (uTmp != 0) NativeMemory.Free((void*)uTmp);
            if (vTmp != 0) NativeMemory.Free((void*)vTmp);
        }
    }

    private void EncodeWorkerLoop()
    {
        nint fileBuf = 0;
        int fileCap = 0;

        // output ordering buffer
        var pending = new Dictionary<long, Result>(capacity: 16);
        long next = 0;

        try
        {
            foreach (var r in _results.GetConsumingEnumerable(_cts.Token))
            {
                pending[r.Seq] = r;
                while (pending.TryGetValue(next, out var cur))
                {
                    pending.Remove(next);
                    EncodeOne(in cur, ref fileBuf, ref fileCap);
                    next++;
                }
            }

            // drain remaining (if any) in order
            while (pending.TryGetValue(next, out var cur2))
            {
                pending.Remove(next);
                EncodeOne(in cur2, ref fileBuf, ref fileCap);
                next++;
            }
        }
        catch (OperationCanceledException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            _backgroundError = ex;
            Cancel();
        }
        finally
        {
            if (fileBuf != 0) NativeMemory.Free((void*)fileBuf);
            _results.CompleteAdding();
        }
    }

    private void EncodeOne(in Result r, ref nint fileBuf, ref int fileCap)
    {
        ThrowIfFaulted();

        if (_eventFn != 0)
        {
            try
            {
                var evt = (delegate* unmanaged[Stdcall]<nint, int, int, void>)_eventFn;
                evt(_eventUser, 1, r.Job.JobId); // Started (encode-stage)
            }
            catch { }
        }

        // Construct writer per job
        if (r.Job.OutputKind == OutputKind.FilePath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(r.Job.OutputPath!)) ?? ".");
            using var fs = new FileStream(r.Job.OutputPath!, FileMode.Create, FileAccess.Write, FileShare.Read);
            var state = new NativeStreamWriteState(fs);
            var gch = GCHandle.Alloc(state);
            try
            {
                nint fp;
                // get unmanaged function pointer to NativeStreamWriteCallback
                fp = (nint)(delegate* unmanaged[Stdcall]<nint, nint, int, int>)&NativeStreamWriteCallback;
                var writer = new CallbackHeifWriter(fp, GCHandle.ToIntPtr(gch));
                EncodeToWriter(in r, writer, ref fileBuf, ref fileCap);
                if (state.Error != null) throw new IOException("Write failed", state.Error);
            }
            finally
            {
                gch.Free();
            }
        }
        else
        {
            if (r.Job.WriteFn == 0) throw new ArgumentNullException("writeFn");
            var writer = new CallbackHeifWriter(r.Job.WriteFn, r.Job.User);
            EncodeToWriter(in r, writer, ref fileBuf, ref fileCap);

            // Notify managed that this job is fully done so it can free its GCHandle.
            if (_doneFn != 0)
            {
                var done = (delegate* unmanaged[Stdcall]<nint, void>)_doneFn;
                done(r.Job.User);
            }
        }

        if (_eventFn != 0)
        {
            try
            {
                var evt = (delegate* unmanaged[Stdcall]<nint, int, int, void>)_eventFn;
                evt(_eventUser, 2, r.Job.JobId); // Completed
            }
            catch { }
        }
    }

    private void EncodeToWriter(in Result r, IHeifWriter writer, ref nint fileBuf, ref int fileCap)
    {
        switch (r.Kind)
        {
            case ResultKind.Frame:
            {
                if (r.Frame == 0) throw new InvalidOperationException("Missing decoded frame");
                AVFrame* f = (AVFrame*)r.Frame;
                try
                {
                    _ = _session.EncodeDecodedFrameToWriter(f, writer);
                }
                finally
                {
                    ffmpeg.av_frame_free(&f);
                }
                break;
            }
            case ResultKind.FallbackJpegFile:
            {
                ReadFileToUnmanaged(r.Job.InputPath!, ref fileBuf, ref fileCap, out int len);
                var span = new ReadOnlySpan<byte>((void*)fileBuf, len);
                _ = _session.EncodeJpegToWriter(span, writer);
                break;
            }
            case ResultKind.FallbackJpegBytes:
            {
                if (r.Job.JpegPtr == 0 || r.Job.JpegLen <= 0) throw new InvalidOperationException("Missing jpeg bytes");
                try
                {
                    var span = new ReadOnlySpan<byte>((void*)r.Job.JpegPtr, r.Job.JpegLen);
                    _ = _session.EncodeJpegToWriter(span, writer);
                }
                finally
                {
                    if (r.Job.OwnsJpegPtr && r.Job.JpegPtr != 0) NativeMemory.Free((void*)r.Job.JpegPtr);
                }
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(r.Kind));
        }
    }

    public void Dispose()
    {
        Cancel();
        try { _jobs.CompleteAdding(); } catch { }

        try { Task.WaitAll(_decodeWorkers); } catch { }
        try { _encodeWorker.Wait(); } catch { }

        // Drain remaining items (if cancelled/failed) and free owned resources.
        try
        {
            while (_jobs.TryTake(out var j))
            {
                if (j.InputKind == InputKind.JpegBytes && j.OwnsJpegPtr && j.JpegPtr != 0)
                    NativeMemory.Free((void*)j.JpegPtr);
            }
        }
        catch { }

        try
        {
            while (_results.TryTake(out var r))
            {
                if (r.Kind == ResultKind.Frame && r.Frame != 0)
                {
                    try
                    {
                        AVFrame* f = (AVFrame*)r.Frame;
                        ffmpeg.av_frame_free(&f);
                    }
                    catch { }
                }
                else if (r.Kind == ResultKind.FallbackJpegBytes && r.Job.OwnsJpegPtr && r.Job.JpegPtr != 0)
                {
                    NativeMemory.Free((void*)r.Job.JpegPtr);
                }
            }
        }
        catch { }

        _cts.Dispose();
        _jobs.Dispose();
        _results.Dispose();
    }
}
