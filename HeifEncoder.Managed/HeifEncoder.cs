// 最低支持 .NET Framework 4.6.2
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

public sealed class HeifEncoder : IDisposable
{
    private static class NativeMethods
    {
        private const string DllName = "HeifEncoder.dll";

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int WriteCallback(IntPtr user, IntPtr data, int len);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void DoneCallback(IntPtr user);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int ReadCallback(IntPtr user, IntPtr dst, int len);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate void BatchEventCallback(IntPtr user, int status, int jobId);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "CreateHeifEncoder")]
        internal static extern int CreateHeifEncoder(int qp, Encoder encoderKind, out IntPtr outHeifEncoder);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "SetHeifEncoderTiling")]
        internal static extern int SetHeifEncoderTiling(IntPtr heifEncoder, int tileWidth, int tileHeight, TilingMode tilingMode);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "FreeHeifEncoder")]
        internal static extern void FreeHeifEncoder(IntPtr heifEncoder);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeJpegBytes")]
        internal static extern int EncodeJpegBytes(IntPtr heifEncoder, IntPtr jpegBytes, int jpegLength, out IntPtr outHeicBytes, out int outHeicLength);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeJpegBytesToCallback")]
        internal static extern int EncodeJpegBytesToCallback(IntPtr heifEncoder, IntPtr jpegBytes, int jpegLength, IntPtr writeFn, IntPtr user, out long outWritten);

        [DllImport(DllName, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeJpegFileToCallback")]
        internal static extern int EncodeJpegFileToCallback(IntPtr heifEncoder, string jpegPath, IntPtr writeFn, IntPtr user, out long outWritten);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeRawBytes")]
        internal static extern int EncodeRawBytes(IntPtr heifEncoder, IntPtr pixels, int stride, int width, int height, RawPixelFormat pixelFormat, out IntPtr outHeicBytes, out int outHeicLength);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeRawBytesWithAlpha")]
        internal static extern int EncodeRawBytesWithAlpha(IntPtr heifEncoder, IntPtr pixels, int stride, int width, int height, RawPixelFormat pixelFormat, out IntPtr outHeicBytes, out int outHeicLength);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeRawBytesWithAlphaEx")]
        internal static extern int EncodeRawBytesWithAlphaEx(IntPtr heifEncoder, IntPtr pixels, int stride, int width, int height, RawPixelFormat pixelFormat, int premultipliedAlpha, out IntPtr outHeicBytes, out int outHeicLength);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeRawBytesToCallback")]
        internal static extern int EncodeRawBytesToCallback(IntPtr heifEncoder, IntPtr pixels, int stride, int width, int height, RawPixelFormat pixelFormat, IntPtr writeFn, IntPtr user, out long outWritten);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeRawBytesToCallbackWithAlpha")]
        internal static extern int EncodeRawBytesToCallbackWithAlpha(IntPtr heifEncoder, IntPtr pixels, int stride, int width, int height, RawPixelFormat pixelFormat, IntPtr writeFn, IntPtr user, out long outWritten);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "EncodeRawBytesToCallbackWithAlphaEx")]
        internal static extern int EncodeRawBytesToCallbackWithAlphaEx(IntPtr heifEncoder, IntPtr pixels, int stride, int width, int height, RawPixelFormat pixelFormat, int premultipliedAlpha, IntPtr writeFn, IntPtr user, out long outWritten);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "FreeBuffer")]
        internal static extern void FreeBuffer(IntPtr p);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "GetLastErrorMessage")]
        internal static extern int GetLastErrorMessage(out IntPtr outUtf16, out int outCharLength);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "GetAvailableEncoderMask")]
        internal static extern int GetAvailableEncoderMask();

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "ProbeEncoderKind")]
        internal static extern int ProbeEncoderKind(int width, int height, int qp, int encoderKind);

        // Simplified one-shot batch JPEG API (iterator input + callback output)
        [StructLayout(LayoutKind.Sequential)]
        internal struct JpegBatchJobDesc
        {
            public int JobId;
            public int InputKind;  // 1=file path, 2=jpeg bytes
            public int OutputKind; // 1=callback, 2=file path

            public IntPtr InputPathUtf16;
            public IntPtr OutputPathUtf16;

            public IntPtr JpegBytes;
            public int JpegLength;
            public int OwnsJpegBytes;

            public IntPtr ReadFn;
            public IntPtr ReadUser;

            public IntPtr WriteFn;
            public IntPtr User;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        internal delegate int NextJobCallback(IntPtr user, out JpegBatchJobDesc job);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "RunJpegBatch")]
        internal static extern int RunJpegBatch(IntPtr heifEncoder, int maxParallelDecoders, int maxInFlight, IntPtr nextJobFn, IntPtr nextJobUser, IntPtr doneFn);

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, EntryPoint = "RunJpegBatchWithEvents")]
        internal static extern int RunJpegBatchWithEvents(IntPtr heifEncoder, int maxParallelDecoders, int maxInFlight, IntPtr nextJobFn, IntPtr nextJobUser, IntPtr doneFn, IntPtr eventFn, IntPtr eventUser);
    }

    private IntPtr _handle;
    private bool _disposed;

    private int _encodeInProgress;
    private int _encodeOwnerThreadId;

    public bool IsEncodingInProgress => Volatile.Read(ref _encodeInProgress) != 0;

    private void EnterEncodeGuard(string operationName)
    {
        if (Interlocked.CompareExchange(ref _encodeInProgress, 1, 0) != 0)
        {
            int owner = Volatile.Read(ref _encodeOwnerThreadId);
            throw new InvalidOperationException($"跨线程操作无效: HeifEncoder 实例当前正在执行编码(线程 {owner})，不能并发/重入调用 {operationName}。请为每个线程创建独立实例，或在外部对同一实例加锁。");
        }
        Volatile.Write(ref _encodeOwnerThreadId, Thread.CurrentThread.ManagedThreadId);
    }

    private void ExitEncodeGuard()
    {
        Volatile.Write(ref _encodeOwnerThreadId, 0);
        Volatile.Write(ref _encodeInProgress, 0);
    }

    public enum Encoder
    {
        IntelQsv = 2,
        Nvenc = 3,
        Amf = 4,
    }

    [Flags]
    public enum AvailableEncoders
    {
        None = 0,
        IntelQsv = 1 << 1,
        Nvenc = 1 << 2,
        Amf = 1 << 3,
    }

    public static AvailableEncoders GetAvailableEncoders()
    {
        int mask = NativeMethods.GetAvailableEncoderMask();
        return (AvailableEncoders)mask;
    }

    private static AvailableEncoders EncoderToMaskBit(Encoder encoder)
    {
        switch (encoder)
        {
            case Encoder.IntelQsv: return AvailableEncoders.IntelQsv;
            case Encoder.Nvenc: return AvailableEncoders.Nvenc;
            case Encoder.Amf: return AvailableEncoders.Amf;
            default: return AvailableEncoders.None;
        }
    }

    public enum RawPixelFormat
    {
        Rgb24 = 1,
        Bgr24 = 2,
        Rgba32 = 3,
        Bgra32 = 4,
    }

    public struct JpegFileInputParams
    {
        public string InputJpegPath { get; set; }
        public string OutputJpegPath { get; set; }
    }

    public struct JpegStreamInputParams
    {
        public Stream InputJpegStream { get; set; }
        public Stream OutputJpegStream { get; set; }
    }

    public enum EncodeStatus
    {
        Started = 1,
        Completed = 2,
    }

    public struct EncodeEvent<TInput>
    {
        public EncodeStatus Status { get; set; }
        public TInput Input { get; set; }

        /// <summary>
        /// Optional duration for Completed events. For Started events this is <see cref="TimeSpan.Zero"/>.
        /// </summary>
        public TimeSpan Duration { get; set; }
    }

    private sealed class StreamWriteState
    {
        public readonly Stream Stream;
        public byte[] Buffer = new byte[64 * 1024];
        public Exception Error;
        public StreamWriteState(Stream stream) { Stream = stream; }
    }

    private sealed class StreamReadState
    {
        public readonly Stream Stream;
        public byte[] Buffer = new byte[128 * 1024];
        public Exception Error;
        public StreamReadState(Stream stream) { Stream = stream; }
    }

    private static int StreamWriteCallback(IntPtr user, IntPtr data, int len)
    {
        if (user == IntPtr.Zero) return 1;
        var gch = GCHandle.FromIntPtr(user);
        var state = (StreamWriteState)gch.Target;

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

    private static readonly NativeMethods.WriteCallback s_writeCb = StreamWriteCallback;
    private static readonly IntPtr s_writeCbPtr = Marshal.GetFunctionPointerForDelegate(s_writeCb);

    private static int StreamReadCallback(IntPtr user, IntPtr dst, int len)
    {
        if (user == IntPtr.Zero) return -1;
        if (dst == IntPtr.Zero || len <= 0) return 0;

        var gch = GCHandle.FromIntPtr(user);
        var state = (StreamReadState)gch.Target;
        if (state.Error != null) return -1;

        try
        {
            if (state.Buffer == null || state.Buffer.Length < len)
                state.Buffer = new byte[Math.Max(len, 128 * 1024)];

            int n = state.Stream.Read(state.Buffer, 0, len);
            if (n <= 0) return 0;
            Marshal.Copy(state.Buffer, 0, dst, n);
            return n;
        }
        catch (Exception ex)
        {
            state.Error = ex;
            return -1;
        }
    }

    private static readonly NativeMethods.ReadCallback s_readCb = StreamReadCallback;
    private static readonly IntPtr s_readCbPtr = Marshal.GetFunctionPointerForDelegate(s_readCb);

    private static readonly NativeMethods.DoneCallback s_doneCb = DoneCallback;
    private static readonly IntPtr s_doneCbPtr = Marshal.GetFunctionPointerForDelegate(s_doneCb);

    private static void DoneCallback(IntPtr user)
    {
        if (user == IntPtr.Zero) return;
        try
        {
            var gch = GCHandle.FromIntPtr(user);
            if (gch.IsAllocated) gch.Free();
        }
        catch
        {
        }
    }

    private static void BatchEventCallback(IntPtr user, int status, int jobId)
    {
        if (user == IntPtr.Zero) return;
        var gch = GCHandle.FromIntPtr(user);
        var st = (BatchEventState)gch.Target;
        st.OnEvent(status, jobId);
    }

    private static readonly NativeMethods.BatchEventCallback s_batchEvtCb = BatchEventCallback;
    private static readonly IntPtr s_batchEvtCbPtr = Marshal.GetFunctionPointerForDelegate(s_batchEvtCb);

    private static int ReadExactly(Stream s, byte[] buffer, int offset, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buffer, offset + read, count - read);
            if (n <= 0) break;
            read += n;
        }
        return read;
    }

    private static int ReadStreamToPooledBuffer(Stream input, ref byte[] pooledBuffer)
    {
        if (input == null) throw new ArgumentNullException(nameof(input));
        if (input.CanSeek)
        {
            long len64 = input.Length - input.Position;
            if (len64 <= 0) return 0;
            if (len64 > int.MaxValue) throw new InvalidOperationException("JPEG stream is too large");
            int len = (int)len64;

            if (pooledBuffer == null || pooledBuffer.Length < len)
            {
                if (pooledBuffer != null) ArrayPool<byte>.Shared.Return(pooledBuffer);
                pooledBuffer = ArrayPool<byte>.Shared.Rent(len);
            }

            int got = ReadExactly(input, pooledBuffer, 0, len);
            if (got != len) throw new EndOfStreamException("Unexpected EOF while reading JPEG stream");
            return len;
        }

        const int Initial = 64 * 1024;
        if (pooledBuffer == null) pooledBuffer = ArrayPool<byte>.Shared.Rent(Initial);

        int total = 0;
        while (true)
        {
            int free = pooledBuffer.Length - total;
            if (free == 0)
            {
                byte[] bigger = ArrayPool<byte>.Shared.Rent(checked(pooledBuffer.Length * 2));
                Buffer.BlockCopy(pooledBuffer, 0, bigger, 0, total);
                ArrayPool<byte>.Shared.Return(pooledBuffer);
                pooledBuffer = bigger;
                free = pooledBuffer.Length - total;
            }

            int n = input.Read(pooledBuffer, total, free);
            if (n <= 0) break;
            total += n;
        }

        return total;
    }

    public int Qp { get; }
    public Encoder EncoderSelection { get; }

    public HeifEncoder(int qp, Encoder encoder, int? tileWidth = null, int? tileHeight = null, TilingMode tilingMode = TilingMode.Force)
    {
        Qp = qp <= 0 ? 25 : qp;
        EncoderSelection = encoder;

        var bit = EncoderToMaskBit(encoder);
        if (bit != AvailableEncoders.None)
        {
            int probeW = encoder == Encoder.Nvenc ? 256 : 4096;
            int probeH = encoder == Encoder.Nvenc ? 256 : 4096;
            int probed = NativeMethods.ProbeEncoderKind(probeW, probeH, Qp, (int)encoder);
            if (probed != (int)encoder)
                throw new InvalidOperationException($"当前机器不支持所选编码器：{encoder}(probe failed)");
        }

        int rc = NativeMethods.CreateHeifEncoder(Qp, encoder, out _handle);
        ThrowIfFailed(rc, "CreateHeifEncoder");
        if (_handle == IntPtr.Zero) throw new InvalidOperationException("CreateHeifEncoder returned a null handle");

        if (tileWidth.HasValue || tileHeight.HasValue)
        {
            int tw = tileWidth ?? tileHeight ?? 4096;
            int th = tileHeight ?? tileWidth ?? 4096;
            rc = NativeMethods.SetHeifEncoderTiling(_handle, tw, th, tilingMode);
            ThrowIfFailed(rc, "SetHeifEncoderTiling");
        }
    }

    ~HeifEncoder() => Dispose(false);

    public byte[] EncodeJpeg(ReadOnlySpan<byte> jpegBytes)
    {
        ThrowIfDisposed();
        if (jpegBytes.Length <= 0) throw new ArgumentOutOfRangeException(nameof(jpegBytes));

        EnterEncodeGuard(nameof(EncodeJpeg));
        try
        {
            IntPtr outPtr;
            int outLen;

            unsafe
            {
                fixed (byte* p = &MemoryMarshal.GetReference(jpegBytes))
                {
                    int rc = NativeMethods.EncodeJpegBytes(_handle, (IntPtr)p, jpegBytes.Length, out outPtr, out outLen);
                    ThrowIfFailed(rc, "EncodeJpegBytes");
                }
            }

            if (outPtr == IntPtr.Zero || outLen <= 0) throw new InvalidOperationException("Native returned empty output");
            try
            {
                var heic = new byte[outLen];
                Marshal.Copy(outPtr, heic, 0, outLen);
                return heic;
            }
            finally
            {
                NativeMethods.FreeBuffer(outPtr);
            }
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    public void EncodeJpegToStream(ReadOnlySpan<byte> jpegBytes, Stream output)
    {
        ThrowIfDisposed();
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (!output.CanWrite) throw new ArgumentException("Output stream is not writable", nameof(output));
        if (jpegBytes.Length <= 0) throw new ArgumentOutOfRangeException(nameof(jpegBytes));

        EnterEncodeGuard(nameof(EncodeJpegToStream));
        try
        {
            EncodeJpegToStreamNoGuard(jpegBytes, output);
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    public void EncodeJpegToFile(string inputJpegPath, string outputHeicPath)
    {
        if (inputJpegPath == null) throw new ArgumentNullException(nameof(inputJpegPath));
        if (outputHeicPath == null) throw new ArgumentNullException(nameof(outputHeicPath));
        ThrowIfDisposed();

        EnterEncodeGuard(nameof(EncodeJpegToFile));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputHeicPath)) ?? ".");
            using var fs = new FileStream(outputHeicPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            EncodeJpegFileToStream(inputJpegPath, fs);
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    public IEnumerable<EncodeEvent<JpegFileInputParams>> EncodeJpegToFile(System.Collections.Generic.IEnumerable<JpegFileInputParams> inputs)
    {
        if (inputs == null) throw new ArgumentNullException(nameof(inputs));
        ThrowIfDisposed();

        EnterEncodeGuard(nameof(EncodeJpegToFile));
        var q = new System.Collections.Concurrent.BlockingCollection<EncodeEvent<JpegFileInputParams>>();
        FileBatchState st = null;
        GCHandle gch = default;
        BatchEventState evtState = null;
        GCHandle evtGch = default;
        Exception runError = null;
        Task runTask = null;

        try
        {
            var e = inputs.GetEnumerator();
            if (!e.MoveNext())
            {
                q.CompleteAdding();
            }
            else
            {
                st = new FileBatchState(e);
                gch = GCHandle.Alloc(st);

                evtState = new BatchEventState(q);
                evtGch = GCHandle.Alloc(evtState);
                st.EventState = evtState;

                NativeMethods.NextJobCallback nextCb = FileNextJob;
                IntPtr nextPtr = Marshal.GetFunctionPointerForDelegate(nextCb);

                runTask = Task.Run(() =>
                {
                    try
                    {
                        const int MaxInFlight = 8;
                        int rc = NativeMethods.RunJpegBatchWithEvents(_handle, MaxInFlight, MaxInFlight, nextPtr, GCHandle.ToIntPtr(gch), IntPtr.Zero, s_batchEvtCbPtr, GCHandle.ToIntPtr(evtGch));
                        ThrowIfFailed(rc, "RunJpegBatchWithEvents");
                    }
                    catch (Exception ex)
                    {
                        runError = ex;
                    }
                    finally
                    {
                        try { q.CompleteAdding(); } catch { }
                    }
                });

                // Keep delegate alive
                GC.KeepAlive(nextCb);
            }

            foreach (var evt in q.GetConsumingEnumerable())
                yield return evt;

            if (runError != null) throw new InvalidOperationException("Batch JPEG encode failed", runError);
        }
        finally
        {
            try
            {
                if (st != null) st.Cancelled = true;
                if (evtState != null) evtState.Cancelled = true;
                if (runTask != null) runTask.Wait();
            }
            catch { }

            try { q.CompleteAdding(); } catch { }
            try { q.Dispose(); } catch { }

            if (evtGch.IsAllocated) evtGch.Free();
            if (gch.IsAllocated) gch.Free();

            ExitEncodeGuard();
        }
    }

    public IEnumerable<EncodeEvent<JpegStreamInputParams>> EncodeJpegToStream(System.Collections.Generic.IEnumerable<JpegStreamInputParams> inputs)
    {
        if (inputs == null) throw new ArgumentNullException(nameof(inputs));
        ThrowIfDisposed();

        EnterEncodeGuard(nameof(EncodeJpegToStream));
        var q = new System.Collections.Concurrent.BlockingCollection<EncodeEvent<JpegStreamInputParams>>();
        StreamBatchState st = null;
        GCHandle gch = default;
        BatchEventState evtState = null;
        GCHandle evtGch = default;
        Exception runError = null;
        Task runTask = null;

        try
        {
            var e = inputs.GetEnumerator();
            if (!e.MoveNext())
            {
                q.CompleteAdding();
            }
            else
            {
                st = new StreamBatchState(e);
                gch = GCHandle.Alloc(st);

                evtState = new BatchEventState(q);
                evtGch = GCHandle.Alloc(evtState);
                st.EventState = evtState;

                NativeMethods.NextJobCallback nextCb = StreamNextJob;
                IntPtr nextPtr = Marshal.GetFunctionPointerForDelegate(nextCb);

                runTask = Task.Run(() =>
                {
                    try
                    {
                        const int MaxInFlight = 8;
                        int rc = NativeMethods.RunJpegBatchWithEvents(_handle, MaxInFlight, MaxInFlight, nextPtr, GCHandle.ToIntPtr(gch), s_doneCbPtr, s_batchEvtCbPtr, GCHandle.ToIntPtr(evtGch));
                        ThrowIfFailed(rc, "RunJpegBatchWithEvents");
                    }
                    catch (Exception ex)
                    {
                        runError = ex;
                    }
                    finally
                    {
                        try { q.CompleteAdding(); } catch { }
                    }
                });

                GC.KeepAlive(nextCb);
            }

            foreach (var evt in q.GetConsumingEnumerable())
                yield return evt;

            if (runError != null) throw new InvalidOperationException("Batch JPEG encode failed", runError);
        }
        finally
        {
            try
            {
                if (st != null) st.Cancelled = true;
                if (evtState != null) evtState.Cancelled = true;
                if (runTask != null) runTask.Wait();
            }
            catch { }

            try { q.CompleteAdding(); } catch { }
            try { q.Dispose(); } catch { }

            try
            {
                if (st != null) st.ReleaseHandles();
            }
            catch { }

            if (evtGch.IsAllocated) evtGch.Free();
            if (gch.IsAllocated) gch.Free();

            ExitEncodeGuard();
        }
    }

    private void EncodeJpegToStreamNoGuard(ReadOnlySpan<byte> jpegBytes, Stream output)
    {
        ThrowIfDisposed();
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (!output.CanWrite) throw new ArgumentException("Output stream is not writable", nameof(output));
        if (jpegBytes.Length <= 0) throw new ArgumentOutOfRangeException(nameof(jpegBytes));

        var state = new StreamWriteState(output);
        var handle = GCHandle.Alloc(state);
        try
        {
            unsafe
            {
                fixed (byte* p = &MemoryMarshal.GetReference(jpegBytes))
                {
                    int rc = NativeMethods.EncodeJpegBytesToCallback(_handle, (IntPtr)p, jpegBytes.Length, s_writeCbPtr, GCHandle.ToIntPtr(handle), out long written);
                    ThrowIfFailed(rc, "EncodeJpegBytesToCallback");
                }
            }
            if (state.Error != null) throw new IOException("写入输出流失败", state.Error);
        }
        finally
        {
            handle.Free();
        }
    }

    private sealed class FileBatchState
    {
        public readonly System.Collections.Generic.IEnumerator<JpegFileInputParams> E;
        public bool FirstUsed;
        public volatile bool Cancelled;
        public int NextJobId;
        public readonly Dictionary<int, JpegFileInputParams> Map = new Dictionary<int, JpegFileInputParams>();
        public BatchEventState EventState;
        public FileBatchState(System.Collections.Generic.IEnumerator<JpegFileInputParams> e) => E = e;
    }

    private sealed class StreamBatchState
    {
        public readonly System.Collections.Generic.IEnumerator<JpegStreamInputParams> E;
        public bool FirstUsed;
        public volatile bool Cancelled;
        public int NextJobId;
        public readonly Dictionary<int, JpegStreamInputParams> Map = new Dictionary<int, JpegStreamInputParams>();
        public readonly List<GCHandle> InputHandles = new List<GCHandle>();
        public BatchEventState EventState;
        public StreamBatchState(System.Collections.Generic.IEnumerator<JpegStreamInputParams> e) => E = e;

        public void ReleaseHandles()
        {
            for (int i = 0; i < InputHandles.Count; i++)
            {
                try { if (InputHandles[i].IsAllocated) InputHandles[i].Free(); } catch { }
            }
            InputHandles.Clear();
        }
    }

    private sealed class BatchEventState
    {
        private readonly System.Collections.Concurrent.BlockingCollection<EncodeEvent<JpegFileInputParams>> _fileQ;
        private readonly System.Collections.Concurrent.BlockingCollection<EncodeEvent<JpegStreamInputParams>> _streamQ;
        private readonly object _gate = new object();

        private readonly Dictionary<int, object> _inputByJobId = new Dictionary<int, object>();
        private long _batchStartTick;
        private long _lastCompletedTick;

        public volatile bool Cancelled;

        public BatchEventState(System.Collections.Concurrent.BlockingCollection<EncodeEvent<JpegFileInputParams>> fileQ)
        {
            _fileQ = fileQ;
            _streamQ = null;
            _batchStartTick = Stopwatch.GetTimestamp();
            _lastCompletedTick = 0;
        }

        public BatchEventState(System.Collections.Concurrent.BlockingCollection<EncodeEvent<JpegStreamInputParams>> streamQ)
        {
            _streamQ = streamQ;
            _fileQ = null;
            _batchStartTick = Stopwatch.GetTimestamp();
            _lastCompletedTick = 0;
        }

        public void RegisterInput(int jobId, object input)
        {
            lock (_gate)
            {
                _inputByJobId[jobId] = input;
            }
        }

        public void OnEvent(int status, int jobId)
        {
            if (Cancelled) return;
            EncodeStatus st = status == 1 ? EncodeStatus.Started : EncodeStatus.Completed;
            TimeSpan dur = TimeSpan.Zero;
            object input;
            long nowTick = Stopwatch.GetTimestamp();

            lock (_gate)
            {
                if (!_inputByJobId.TryGetValue(jobId, out input))
                    return;

                if (st == EncodeStatus.Completed)
                {
                    if (_batchStartTick == 0) _batchStartTick = nowTick;
                    long fromTick = _lastCompletedTick != 0 ? _lastCompletedTick : _batchStartTick;
                    long dt = nowTick - fromTick;
                    dur = TimeSpan.FromSeconds((double)dt / Stopwatch.Frequency);
                    _lastCompletedTick = nowTick;
                }
            }

            if (_fileQ != null)
            {
                var inp = (JpegFileInputParams)input;
                _ = _fileQ.TryAdd(new EncodeEvent<JpegFileInputParams> { Status = st, Input = inp, Duration = dur });
                return;
            }

            if (_streamQ != null)
            {
                var inp = (JpegStreamInputParams)input;
                _ = _streamQ.TryAdd(new EncodeEvent<JpegStreamInputParams> { Status = st, Input = inp, Duration = dur });
            }
        }
    }

    private static int FileNextJob(IntPtr user, out NativeMethods.JpegBatchJobDesc job)
    {
        job = default;
        if (user == IntPtr.Zero) return -1;

        var st = (FileBatchState)GCHandle.FromIntPtr(user).Target;
        if (st.Cancelled) return 0;
        if (!st.FirstUsed) st.FirstUsed = true;
        else if (!st.E.MoveNext()) return 0;

        var cur = st.E.Current;
        if (string.IsNullOrEmpty(cur.InputJpegPath)) return -1;
        if (string.IsNullOrEmpty(cur.OutputJpegPath)) return -1;

        unsafe
        {
            fixed (char* inP = cur.InputJpegPath)
            fixed (char* outP = cur.OutputJpegPath)
            {
                int jobId = unchecked(++st.NextJobId);
                st.Map[jobId] = cur;

                st.EventState?.RegisterInput(jobId, cur);

                // Register for event mapping (best-effort; if callback isn't wired it does nothing).
                // The event state is carried via the event callback user pointer, not via this state.

                job.InputKind = 1;
                job.OutputKind = 2;
                job.JobId = jobId;
                job.InputPathUtf16 = (IntPtr)inP;
                job.OutputPathUtf16 = (IntPtr)outP;
                return 1;
            }
        }
    }

    private static int StreamNextJob(IntPtr user, out NativeMethods.JpegBatchJobDesc job)
    {
        job = default;
        if (user == IntPtr.Zero) return -1;

        var st = (StreamBatchState)GCHandle.FromIntPtr(user).Target;
        if (st.Cancelled) return 0;
        if (!st.FirstUsed) st.FirstUsed = true;
        else if (!st.E.MoveNext()) return 0;

        var cur = st.E.Current;
        if (cur.InputJpegStream == null) return -1;
        if (cur.OutputJpegStream == null || !cur.OutputJpegStream.CanWrite) return -1;

        int jobId2 = unchecked(++st.NextJobId);
        st.Map[jobId2] = cur;

        st.EventState?.RegisterInput(jobId2, cur);

        // Stream input: pass read callback to native; DO NOT dispose streams here.
        var rs = new StreamReadState(cur.InputJpegStream);
        var rsHandle = GCHandle.Alloc(rs);
        st.InputHandles.Add(rsHandle);

        // Stream output: pass write callback; native will invoke done callback (s_doneCbPtr) to free this handle.
        var ws = new StreamWriteState(cur.OutputJpegStream);
        var wsHandle = GCHandle.Alloc(ws);

        job.JobId = jobId2;
        job.InputKind = 3;
        job.OutputKind = 1;
        job.ReadFn = s_readCbPtr;
        job.ReadUser = GCHandle.ToIntPtr(rsHandle);
        job.WriteFn = s_writeCbPtr;
        job.User = GCHandle.ToIntPtr(wsHandle);
        return 1;
    }

    private void EncodeJpegFileToStream(string inputJpegPath, Stream output)
    {
        ThrowIfDisposed();
        if (inputJpegPath == null) throw new ArgumentNullException(nameof(inputJpegPath));
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (!output.CanWrite) throw new ArgumentException("Output stream is not writable", nameof(output));

        var state = new StreamWriteState(output);
        var handle = GCHandle.Alloc(state);
        try
        {
            long written;
            int rc = NativeMethods.EncodeJpegFileToCallback(_handle, inputJpegPath, s_writeCbPtr, GCHandle.ToIntPtr(handle), out written);
            ThrowIfFailed(rc, "EncodeJpegFileToCallback");
            if (state.Error != null) throw new IOException("写入输出流失败", state.Error);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// 把原始像素(RGB/BGR/RGBA/BGRA)编码成 HEIC 并写入输出流(避免分配一个巨大的 byte[])。
    /// </summary>
    public void EncodeRawToStream(ReadOnlySpan<byte> pixels, int stride, int width, int height, RawPixelFormat pixelFormat, Stream output)
    {
        ThrowIfDisposed();
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (!output.CanWrite) throw new ArgumentException("Output stream is not writable", nameof(output));
        if (pixels.Length <= 0) throw new ArgumentOutOfRangeException(nameof(pixels));
        if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        int bytesPerPixel = pixelFormat switch
        {
            RawPixelFormat.Rgb24 => 3,
            RawPixelFormat.Bgr24 => 3,
            RawPixelFormat.Rgba32 => 4,
            RawPixelFormat.Bgra32 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat))
        };

        int absStride = Math.Abs(stride);
        int minRowBytes = checked(width * bytesPerPixel);
        if (absStride < minRowBytes) throw new ArgumentOutOfRangeException(nameof(stride), "Stride is smaller than width*bytesPerPixel");
        int minTotal = checked(absStride * height);
        if (pixels.Length < minTotal) throw new ArgumentOutOfRangeException(nameof(pixels), "Buffer too small for stride*height");

        EnterEncodeGuard(nameof(EncodeRawToStream));
        try
        {
            var state = new StreamWriteState(output);
            var handle = GCHandle.Alloc(state);
            try
            {
                unsafe
                {
                    fixed (byte* p = &MemoryMarshal.GetReference(pixels))
                    {
                        int rc = NativeMethods.EncodeRawBytesToCallback(_handle, (IntPtr)p, stride, width, height, pixelFormat, s_writeCbPtr, GCHandle.ToIntPtr(handle), out long written);
                        ThrowIfFailed(rc, "EncodeRawBytesToCallback");
                    }
                }
                if (state.Error != null) throw new IOException("写入输出流失败", state.Error);
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    /// <summary>
    /// RAW(RGBA/BGRA) -> HEIC(保留透明度)写入输出流。
    /// </summary>
    public void EncodeRawToStreamWithAlpha(ReadOnlySpan<byte> pixels, int stride, int width, int height, RawPixelFormat pixelFormat, Stream output)
    {
        ThrowIfDisposed();
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (!output.CanWrite) throw new ArgumentException("Output stream is not writable", nameof(output));
        if (pixels.Length <= 0) throw new ArgumentOutOfRangeException(nameof(pixels));
        if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (pixelFormat != RawPixelFormat.Rgba32 && pixelFormat != RawPixelFormat.Bgra32)
            throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Alpha requires RGBA32/BGRA32");

        int absStride = Math.Abs(stride);
        int minRowBytes = checked(width * 4);
        if (absStride < minRowBytes) throw new ArgumentOutOfRangeException(nameof(stride), "Stride is smaller than width*4");
        int minTotal = checked(absStride * height);
        if (pixels.Length < minTotal) throw new ArgumentOutOfRangeException(nameof(pixels), "Buffer too small for stride*height");

        EnterEncodeGuard(nameof(EncodeRawToStreamWithAlpha));
        try
        {
            var state = new StreamWriteState(output);
            var handle = GCHandle.Alloc(state);
            try
            {
                unsafe
                {
                    fixed (byte* p = &MemoryMarshal.GetReference(pixels))
                    {
                        int rc = NativeMethods.EncodeRawBytesToCallbackWithAlpha(_handle, (IntPtr)p, stride, width, height, pixelFormat, s_writeCbPtr, GCHandle.ToIntPtr(handle), out long written);
                        ThrowIfFailed(rc, "EncodeRawBytesToCallbackWithAlpha");
                    }
                }
                if (state.Error != null) throw new IOException("写入输出流失败", state.Error);
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    public void EncodeRawToStreamWithAlpha(ReadOnlySpan<byte> pixels, int stride, int width, int height, RawPixelFormat pixelFormat, Stream output, bool premultipliedAlpha)
    {
        ThrowIfDisposed();
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (!output.CanWrite) throw new ArgumentException("Output stream is not writable", nameof(output));
        if (pixels.Length <= 0) throw new ArgumentOutOfRangeException(nameof(pixels));
        if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (pixelFormat != RawPixelFormat.Rgba32 && pixelFormat != RawPixelFormat.Bgra32)
            throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Alpha requires RGBA32/BGRA32");

        int absStride = Math.Abs(stride);
        int minRowBytes = checked(width * 4);
        if (absStride < minRowBytes) throw new ArgumentOutOfRangeException(nameof(stride), "Stride is smaller than width*4");
        int minTotal = checked(absStride * height);
        if (pixels.Length < minTotal) throw new ArgumentOutOfRangeException(nameof(pixels), "Buffer too small for stride*height");

        EnterEncodeGuard(nameof(EncodeRawToStreamWithAlpha));
        try
        {
            var state = new StreamWriteState(output);
            var handle = GCHandle.Alloc(state);
            try
            {
                unsafe
                {
                    fixed (byte* p = &MemoryMarshal.GetReference(pixels))
                    {
                        int rc = NativeMethods.EncodeRawBytesToCallbackWithAlphaEx(_handle, (IntPtr)p, stride, width, height, pixelFormat, premultipliedAlpha ? 1 : 0, s_writeCbPtr, GCHandle.ToIntPtr(handle), out long written);
                        ThrowIfFailed(rc, "EncodeRawBytesToCallbackWithAlphaEx");
                    }
                }
                if (state.Error != null) throw new IOException("写入输出流失败", state.Error);
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    /// <summary>
    /// RAW -> HEIC 写文件。
    /// </summary>
    public void EncodeRawToFile(ReadOnlySpan<byte> pixels, int stride, int width, int height, RawPixelFormat pixelFormat, string outputHeicPath)
    {
        if (outputHeicPath == null) throw new ArgumentNullException(nameof(outputHeicPath));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputHeicPath)) ?? ".");
        using var fs = new FileStream(outputHeicPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        EncodeRawToStream(pixels, stride, width, height, pixelFormat, fs);
    }

    public byte[] EncodeRaw(ReadOnlySpan<byte> pixels, int stride, int width, int height, RawPixelFormat pixelFormat)
    {
        ThrowIfDisposed();
        if (pixels.Length <= 0) throw new ArgumentOutOfRangeException(nameof(pixels));
        if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        int bytesPerPixel = pixelFormat switch
        {
            RawPixelFormat.Rgb24 => 3,
            RawPixelFormat.Bgr24 => 3,
            RawPixelFormat.Rgba32 => 4,
            RawPixelFormat.Bgra32 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat))
        };

        int absStride = Math.Abs(stride);
        int minRowBytes = checked(width * bytesPerPixel);
        if (absStride < minRowBytes) throw new ArgumentOutOfRangeException(nameof(stride), "Stride is smaller than width*bytesPerPixel");
        int minTotal = checked(absStride * height);
        if (pixels.Length < minTotal) throw new ArgumentOutOfRangeException(nameof(pixels), "Buffer too small for stride*height");

        EnterEncodeGuard(nameof(EncodeRaw));
        try
        {
            IntPtr outPtr;
            int outLen;
            unsafe
            {
                fixed (byte* p = &MemoryMarshal.GetReference(pixels))
                {
                    int rc = NativeMethods.EncodeRawBytes(_handle, (IntPtr)p, stride, width, height, pixelFormat, out outPtr, out outLen);
                    ThrowIfFailed(rc, "EncodeRawBytes");
                }
            }

            if (outPtr == IntPtr.Zero || outLen <= 0) throw new InvalidOperationException("Native returned empty output");
            try
            {
                var heic = new byte[outLen];
                Marshal.Copy(outPtr, heic, 0, outLen);
                return heic;
            }
            finally
            {
                NativeMethods.FreeBuffer(outPtr);
            }
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    public byte[] EncodeRawWithAlpha(ReadOnlySpan<byte> pixels, int stride, int width, int height, RawPixelFormat pixelFormat)
    {
        ThrowIfDisposed();
        if (pixels.Length <= 0) throw new ArgumentOutOfRangeException(nameof(pixels));
        if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (pixelFormat != RawPixelFormat.Rgba32 && pixelFormat != RawPixelFormat.Bgra32)
            throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Alpha requires RGBA32/BGRA32");

        int absStride = Math.Abs(stride);
        int minRowBytes = checked(width * 4);
        if (absStride < minRowBytes) throw new ArgumentOutOfRangeException(nameof(stride), "Stride is smaller than width*4");
        int minTotal = checked(absStride * height);
        if (pixels.Length < minTotal) throw new ArgumentOutOfRangeException(nameof(pixels), "Buffer too small for stride*height");

        EnterEncodeGuard(nameof(EncodeRawWithAlpha));
        try
        {
            IntPtr outPtr;
            int outLen;
            unsafe
            {
                fixed (byte* p = &MemoryMarshal.GetReference(pixels))
                {
                    int rc = NativeMethods.EncodeRawBytesWithAlpha(_handle, (IntPtr)p, stride, width, height, pixelFormat, out outPtr, out outLen);
                    ThrowIfFailed(rc, "EncodeRawBytesWithAlpha");
                }
            }

            if (outPtr == IntPtr.Zero || outLen <= 0) throw new InvalidOperationException("Native returned empty output");
            try
            {
                var heic = new byte[outLen];
                Marshal.Copy(outPtr, heic, 0, outLen);
                return heic;
            }
            finally
            {
                NativeMethods.FreeBuffer(outPtr);
            }
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    public byte[] EncodeRawWithAlpha(ReadOnlySpan<byte> pixels, int stride, int width, int height, RawPixelFormat pixelFormat, bool premultipliedAlpha)
    {
        ThrowIfDisposed();
        if (pixels.Length <= 0) throw new ArgumentOutOfRangeException(nameof(pixels));
        if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (pixelFormat != RawPixelFormat.Rgba32 && pixelFormat != RawPixelFormat.Bgra32)
            throw new ArgumentOutOfRangeException(nameof(pixelFormat), "Alpha requires RGBA32/BGRA32");

        int absStride = Math.Abs(stride);
        int minRowBytes = checked(width * 4);
        if (absStride < minRowBytes) throw new ArgumentOutOfRangeException(nameof(stride), "Stride is smaller than width*4");
        int minTotal = checked(absStride * height);
        if (pixels.Length < minTotal) throw new ArgumentOutOfRangeException(nameof(pixels), "Buffer too small for stride*height");

        EnterEncodeGuard(nameof(EncodeRawWithAlpha));
        try
        {
            IntPtr outPtr;
            int outLen;
            unsafe
            {
                fixed (byte* p = &MemoryMarshal.GetReference(pixels))
                {
                    int rc = NativeMethods.EncodeRawBytesWithAlphaEx(_handle, (IntPtr)p, stride, width, height, pixelFormat, premultipliedAlpha ? 1 : 0, out outPtr, out outLen);
                    ThrowIfFailed(rc, "EncodeRawBytesWithAlphaEx");
                }
            }

            if (outPtr == IntPtr.Zero || outLen <= 0) throw new InvalidOperationException("Native returned empty output");
            try
            {
                var heic = new byte[outLen];
                Marshal.Copy(outPtr, heic, 0, outLen);
                return heic;
            }
            finally
            {
                NativeMethods.FreeBuffer(outPtr);
            }
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    private sealed class CountWriteState
    {
        public long Written;
        public Exception Error;
    }

    private static int CountWriteCallback(IntPtr user, IntPtr data, int len)
    {
        if (user == IntPtr.Zero) return 1;
        var gch = GCHandle.FromIntPtr(user);
        var state = (CountWriteState)gch.Target;

        if (state.Error != null) return 1;
        if (len <= 0) return 0;

        try
        {
            state.Written += len;
            return 0;
        }
        catch (Exception ex)
        {
            state.Error = ex;
            return 1;
        }
    }

    /// <summary>
    /// 性能测试用：RAW->HEIC，但不落盘、不拷贝输出，只统计输出字节数。
    /// </summary>
    public long EncodeRawToCountingSink(ReadOnlySpan<byte> pixels, int stride, int width, int height, RawPixelFormat pixelFormat)
    {
        ThrowIfDisposed();
        if (pixels.Length <= 0) throw new ArgumentOutOfRangeException(nameof(pixels));
        if (stride == 0) throw new ArgumentOutOfRangeException(nameof(stride));
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        EnterEncodeGuard(nameof(EncodeRawToCountingSink));
        try
        {
            var state = new CountWriteState();
            var handle = GCHandle.Alloc(state);
            try
            {
                var cb = new NativeMethods.WriteCallback(CountWriteCallback);
                IntPtr fp = Marshal.GetFunctionPointerForDelegate(cb);

                long written;
                unsafe
                {
                    fixed (byte* p = &MemoryMarshal.GetReference(pixels))
                    {
                        int rc = NativeMethods.EncodeRawBytesToCallback(_handle, (IntPtr)p, stride, width, height, pixelFormat, fp, GCHandle.ToIntPtr(handle), out written);
                        ThrowIfFailed(rc, "EncodeRawBytesToCallback");
                    }
                }
                GC.KeepAlive(cb);
                if (state.Error != null) throw state.Error;
                return written;
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            ExitEncodeGuard();
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;

        IntPtr h = _handle;
        _handle = IntPtr.Zero;

        if (h != IntPtr.Zero)
        {
            try { NativeMethods.FreeHeifEncoder(h); }
            catch { }
        }
    }

    private static void ThrowIfFailed(int rc, string api)
    {
        if (rc == 0) return;

        string details = null;
        try
        {
            int rc2 = NativeMethods.GetLastErrorMessage(out IntPtr p, out int len);
            if (rc2 == 0 && p != IntPtr.Zero && len > 0)
            {
                try { details = Marshal.PtrToStringUni(p, len); }
                finally { NativeMethods.FreeBuffer(p); }
            }
        }
        catch
        {
        }

        if (!string.IsNullOrEmpty(details))
            throw new InvalidOperationException($"{api} failed (rc={rc}): {details}");
        throw new InvalidOperationException($"{api} failed (rc={rc})");
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
    }

    public enum TilingMode
    {
        Off = 0,
        Auto = 1,
        Force = 2,
    }
}
