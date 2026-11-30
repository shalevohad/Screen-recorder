using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;

namespace ITB_SCREEN_RECORDER.Core.Media.Engine;

/// <summary>
/// Decodes a video frame through the native FFmpeg bindings without executable discovery or process creation.
/// </summary>
public unsafe sealed class FfmpegInProcessFrameExtractor
{
    public Task<byte[]?> ExtractFrameAsync(string xi_filePath, double xi_offsetSeconds, CancellationToken xi_ct = default)
    {
        return Task.Run(() => ExtractFrame(xi_filePath, xi_offsetSeconds, xi_ct), xi_ct);
    }

    public byte[]? ExtractFrame(string xi_filePath, double xi_offsetSeconds, CancellationToken xi_ct = default)
    {
        if (string.IsNullOrWhiteSpace(xi_filePath) || !File.Exists(xi_filePath)) return null;
        if (!FfmpegNativeResolver.EnsureInitialized()) return null;

        AVFormatContext* formatContext = null;
        AVCodecContext* codecContext = null;
        AVPacket* packet = null;
        AVFrame* decodedFrame = null;
        AVFrame* outputFrame = null;
        SwsContext* scaler = null;

        try
        {
            xi_ct.ThrowIfCancellationRequested();
            string normalizedPath = xi_filePath.Replace('\\', '/');
            if (ffmpeg.avformat_open_input(&formatContext, normalizedPath, null, null) < 0 || formatContext == null) return null;
            if (ffmpeg.avformat_find_stream_info(formatContext, null) < 0) return null;

            int videoStreamIndex = -1;
            AVStream* videoStream = null;
            for (uint index = 0; index < formatContext->nb_streams; index++)
            {
                AVStream* stream = formatContext->streams[index];
                if (stream != null && stream->codecpar != null && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    videoStreamIndex = (int)index;
                    videoStream = stream;
                    break;
                }
            }

            if (videoStreamIndex < 0 || videoStream == null) return null;
            AVCodec* decoder = ffmpeg.avcodec_find_decoder(videoStream->codecpar->codec_id);
            if (decoder == null) return null;
            codecContext = ffmpeg.avcodec_alloc_context3(decoder);
            if (codecContext == null) return null;
            if (ffmpeg.avcodec_parameters_to_context(codecContext, videoStream->codecpar) < 0 || ffmpeg.avcodec_open2(codecContext, decoder, null) < 0) return null;

            double timeBase = ffmpeg.av_q2d(videoStream->time_base);
            if (xi_offsetSeconds > 0 && timeBase > 0)
            {
                long seekPts = (long)(xi_offsetSeconds / timeBase);
                ffmpeg.av_seek_frame(formatContext, videoStreamIndex, seekPts, ffmpeg.AVSEEK_FLAG_BACKWARD);
                ffmpeg.avcodec_flush_buffers(codecContext);
            }

            decodedFrame = ffmpeg.av_frame_alloc();
            packet = ffmpeg.av_packet_alloc();
            if (decodedFrame == null || packet == null) return null;

            while (!xi_ct.IsCancellationRequested && ffmpeg.av_read_frame(formatContext, packet) >= 0)
            {
                try
                {
                    if (packet->stream_index != videoStreamIndex) continue;
                    if (ffmpeg.avcodec_send_packet(codecContext, packet) < 0) continue;
                    while (ffmpeg.avcodec_receive_frame(codecContext, decodedFrame) >= 0)
                    {
                        if (decodedFrame->width <= 0 || decodedFrame->height <= 0) continue;
                        outputFrame = ffmpeg.av_frame_alloc();
                        if (outputFrame == null) return null;
                        outputFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGR24;
                        outputFrame->width = decodedFrame->width;
                        outputFrame->height = decodedFrame->height;
                        if (ffmpeg.av_frame_get_buffer(outputFrame, 32) < 0) return null;

                        scaler = ffmpeg.sws_getContext(
                            decodedFrame->width, decodedFrame->height, (AVPixelFormat)decodedFrame->format,
                            outputFrame->width, outputFrame->height, AVPixelFormat.AV_PIX_FMT_BGR24,
                            ffmpeg.SWS_BILINEAR, null, null, null);
                        if (scaler == null) return null;

                        ffmpeg.sws_scale(scaler, decodedFrame->data, decodedFrame->linesize, 0, decodedFrame->height, outputFrame->data, outputFrame->linesize);
                        return CreateBmp(outputFrame);
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }

            return null;
        }
        finally
        {
            if (scaler != null) ffmpeg.sws_freeContext(scaler);
            if (outputFrame != null) ffmpeg.av_frame_free(&outputFrame);
            if (decodedFrame != null) ffmpeg.av_frame_free(&decodedFrame);
            if (packet != null) ffmpeg.av_packet_free(&packet);
            if (codecContext != null) ffmpeg.avcodec_free_context(&codecContext);
            if (formatContext != null) ffmpeg.avformat_close_input(&formatContext);
        }
    }

    private static byte[] CreateBmp(AVFrame* xi_frame)
    {
        int width = xi_frame->width;
        int height = xi_frame->height;
        int stride = width * 3;
        int paddedStride = (stride + 3) & ~3;
        int dataSize = paddedStride * height;
        byte[] result = new byte[54 + dataSize];

        result[0] = (byte)'B';
        result[1] = (byte)'M';
        WriteInt(result, 2, result.Length);
        WriteInt(result, 10, 54);
        WriteInt(result, 14, 40);
        WriteInt(result, 18, width);
        WriteInt(result, 22, height);
        WriteShort(result, 26, 1);
        WriteShort(result, 28, 24);
        WriteInt(result, 34, dataSize);
        WriteInt(result, 38, 2835);
        WriteInt(result, 42, 2835);

        for (int row = 0; row < height; row++)
        {
            byte* source = xi_frame->data[0] + (height - 1 - row) * xi_frame->linesize[0];
            int targetOffset = 54 + row * paddedStride;
            for (int column = 0; column < stride; column++) result[targetOffset + column] = source[column];
        }

        return result;
    }

    private static void WriteInt(byte[] xo_buffer, int xi_offset, int xi_value)
    {
        xo_buffer[xi_offset] = (byte)xi_value;
        xo_buffer[xi_offset + 1] = (byte)(xi_value >> 8);
        xo_buffer[xi_offset + 2] = (byte)(xi_value >> 16);
        xo_buffer[xi_offset + 3] = (byte)(xi_value >> 24);
    }

    private static void WriteShort(byte[] xo_buffer, int xi_offset, short xi_value)
    {
        xo_buffer[xi_offset] = (byte)xi_value;
        xo_buffer[xi_offset + 1] = (byte)(xi_value >> 8);
    }
}
