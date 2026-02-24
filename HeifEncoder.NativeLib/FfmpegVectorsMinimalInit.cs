using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FFmpeg.AutoGen.Bindings.StaticallyLinked;

namespace HeifEncoder.NativeLib;

internal static unsafe class FfmpegVectorsMinimalInit
{
    private static int s_initialized;

    public static void EnsureInitialized()
    {
        if (Volatile.Read(ref s_initialized) != 0) return;

        // Single-thread init is enough here; if two threads race, the assignments are idempotent.
        if (Interlocked.Exchange(ref s_initialized, 1) != 0) return;

        // avcodec
        vectors.avcodec_find_decoder = StaticallyLinkedBindings.avcodec_find_decoder;
        vectors.avcodec_find_decoder_by_name = StaticallyLinkedBindings.avcodec_find_decoder_by_name;
        vectors.avcodec_alloc_context3 = StaticallyLinkedBindings.avcodec_alloc_context3;
        vectors.avcodec_open2 = StaticallyLinkedBindings.avcodec_open2;
        vectors.avcodec_send_packet = StaticallyLinkedBindings.avcodec_send_packet;
        vectors.avcodec_receive_frame = StaticallyLinkedBindings.avcodec_receive_frame;
        vectors.avcodec_find_encoder_by_name = StaticallyLinkedBindings.avcodec_find_encoder_by_name;
        vectors.avcodec_is_open = StaticallyLinkedBindings.avcodec_is_open;
        vectors.avcodec_flush_buffers = StaticallyLinkedBindings.avcodec_flush_buffers;
        vectors.avcodec_free_context = StaticallyLinkedBindings.avcodec_free_context;
        vectors.avcodec_send_frame = StaticallyLinkedBindings.avcodec_send_frame;
        vectors.avcodec_receive_packet = StaticallyLinkedBindings.avcodec_receive_packet;

        // avutil
        vectors.av_malloc = StaticallyLinkedBindings.av_malloc;
        vectors.av_free = StaticallyLinkedBindings.av_free;
        vectors.av_dict_set = StaticallyLinkedBindings.av_dict_set;
        vectors.av_dict_set_int = StaticallyLinkedBindings.av_dict_set_int;
        vectors.av_dict_free = StaticallyLinkedBindings.av_dict_free;
        vectors.av_opt_set = StaticallyLinkedBindings.av_opt_set;
        vectors.av_opt_set_int = StaticallyLinkedBindings.av_opt_set_int;
        vectors.av_strerror = StaticallyLinkedBindings.av_strerror;
        vectors.av_log_set_level = StaticallyLinkedBindings.av_log_set_level;

        // avcodec packet/frame helpers
        vectors.av_packet_alloc = StaticallyLinkedBindings.av_packet_alloc;
        vectors.av_packet_free = StaticallyLinkedBindings.av_packet_free;
        vectors.av_packet_unref = StaticallyLinkedBindings.av_packet_unref;
        vectors.av_packet_from_data = StaticallyLinkedBindings.av_packet_from_data;

        vectors.av_frame_alloc = StaticallyLinkedBindings.av_frame_alloc;
        vectors.av_frame_free = StaticallyLinkedBindings.av_frame_free;
        vectors.av_frame_unref = StaticallyLinkedBindings.av_frame_unref;
        vectors.av_frame_get_buffer = StaticallyLinkedBindings.av_frame_get_buffer;
        vectors.av_frame_make_writable = StaticallyLinkedBindings.av_frame_make_writable;

        // swscale
        vectors.sws_getContext = StaticallyLinkedBindings.sws_getContext;
        vectors.sws_freeContext = StaticallyLinkedBindings.sws_freeContext;
        vectors.sws_scale = StaticallyLinkedBindings.sws_scale;

        // hwdevice (QSV / D3D11VA)
        vectors.av_hwdevice_ctx_create = StaticallyLinkedBindings.av_hwdevice_ctx_create;
        vectors.av_hwdevice_ctx_create_derived = StaticallyLinkedBindings.av_hwdevice_ctx_create_derived;
        vectors.av_hwframe_transfer_data = StaticallyLinkedBindings.av_hwframe_transfer_data;
        vectors.av_buffer_ref = StaticallyLinkedBindings.av_buffer_ref;
        vectors.av_buffer_unref = StaticallyLinkedBindings.av_buffer_unref;

        // Keep native output readable by default.
        ffmpeg.av_log_set_level(-8); // AV_LOG_QUIET
    }
}
