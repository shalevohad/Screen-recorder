// ==========================================
// File: ITB-SCREEN-RECORDER.Core/Media/Engine/FfmpegInProcessEncoder.cs
// ==========================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using ITB_SCREEN_RECORDER.Core.Common;
using ITB_SCREEN_RECORDER.Core.Configuration;
using ITB_SCREEN_RECORDER.Core.Media.Contracts;

namespace ITB_SCREEN_RECORDER.Core.Media.Engine
{
    /// <summary>
    /// High-performance, in-process hardware-accelerated video & audio encoder using native FFmpeg NuGet bindings (FFmpeg.AutoGen).
    /// Eliminates the need to spawn external processes by executing compression and RTMP streaming entirely in-memory.
    /// Centralized in Core to serve AgentWorker, Extractor, and ExtractorAdvanced Studio pipelines.
    /// </summary>
    public unsafe class FfmpegInProcessEncoder : IMediaStreamEncoder
    {
        private readonly AppConfig _config;
        private readonly object _syncLock = new();

        private AVFormatContext* _formatContext;
        private AVCodecContext* _videoCodecContext;
        private AVCodecContext* _audioCodecContext;
        private AVStream* _videoStream;
        private AVStream* _audioStream;

        private SwsContext* _swsContext;
        private SwrContext* _swrContext;

        private AVFrame* _encodedVideoFrame;
        private AVFrame* _encodedAudioFrame;
        private AVAudioFifo* _audioFifo;

        private AVPacket* _videoPacket;
        private AVPacket* _audioPacket;

        private int _srcWidth = 0;
        private int _srcHeight = 0;
        private int _inAudioSampleRate = 48000;
        private int _audioFrameSize = 1024;
        private long _videoFrameIndex = 0;
        private long _audioSampleIndex = 0;
        private bool _headerWritten = false;
        private int _audioErrorLogCount = 0;
        private bool _isInitialized = false;
        private bool _isDisposed = false;

        public bool IsRunning => _isInitialized && !_isDisposed;
        public bool HasAudio { get; private set; }

        static FfmpegInProcessEncoder()
        {
            FfmpegNativeResolver.EnsureInitialized();
        }

        public FfmpegInProcessEncoder(AppConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        public Task<bool> StartAsync(
            string destinationUrl,
            DateTime calibratedStartTime,
            int videoWidth,
            int videoHeight,
            int audioSampleRate,
            int audioChannels,
            string audioFormat,
            int targetFps,
            string videoBitrate,
            CancellationToken cancellationToken)
        {
            return Task.Run(() =>
            {
                lock (_syncLock)
                {
                    try
                    {
                        Logger.Info($"[INPROCESS-ENCODER] Starting in-process media stream to: {destinationUrl} ({videoWidth}x{videoHeight} @ {targetFps}fps)");

                        if (!FfmpegNativeResolver.EnsureInitialized())
                        {
                            Logger.Error("[INPROCESS-ENCODER] Native FFmpeg libraries failed to initialize.");
                            return false;
                        }

                        _srcWidth = videoWidth;
                        _srcHeight = videoHeight;
                        int encWidth = Math.Max(2, videoWidth & ~1);
                        int encHeight = Math.Max(2, videoHeight & ~1);

                        // 1. Allocate Output Format Context (FLV for RTMP, MP4 for local buffer)
                        string formatName = destinationUrl.StartsWith("rtmp://", StringComparison.OrdinalIgnoreCase) ||
                                           destinationUrl.StartsWith("rtmps://", StringComparison.OrdinalIgnoreCase)
                            ? "flv"
                            : "mp4";

                        fixed (AVFormatContext** fmtCtxPtr = &_formatContext)
                        {
                            int ret = ffmpeg.avformat_alloc_output_context2(fmtCtxPtr, null, formatName, destinationUrl);
                            if (ret < 0 || _formatContext == null)
                            {
                                Logger.Error($"[INPROCESS-ENCODER] Failed to allocate format context for format '{formatName}': {FormatAvError(ret)}");
                                return false;
                            }
                        }

                        // 2. Setup Video Stream & Codec Context (Tri-Tier Hardware Fallback per Rule 8)
                        int effectiveFps = targetFps > 0 ? targetFps : (_config.TargetFps > 0 ? _config.TargetFps : 30);

                        long bitrateNum = 4_000_000;
                        if (!string.IsNullOrWhiteSpace(videoBitrate) && int.TryParse(videoBitrate.TrimEnd('k', 'K', 'm', 'M'), out int parsed))
                        {
                            bitrateNum = videoBitrate.EndsWith("m", StringComparison.OrdinalIgnoreCase)
                                ? (long)parsed * 1_000_000
                                : (long)parsed * 1_000;
                        }

                        _videoStream = ffmpeg.avformat_new_stream(_formatContext, null);
                        if (_videoStream == null)
                        {
                            Logger.Error("[INPROCESS-ENCODER] Failed to create video stream.");
                            return false;
                        }

                        bool globalHeader = (_formatContext->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0;
                        if (!TryOpenVideoEncoder(encWidth, encHeight, effectiveFps, bitrateNum, globalHeader, out string selectedEncoderName))
                        {
                            Logger.Error("[INPROCESS-ENCODER] Failed to open any H.264 video encoder (NVENC/QSV/AMF/libx264/fallback).");
                            return false;
                        }

                        ffmpeg.avcodec_parameters_from_context(_videoStream->codecpar, _videoCodecContext);
                        _videoStream->time_base = _videoCodecContext->time_base;

                        // 3. Setup Software Video Scaler (BGRA -> Target Pixel Format)
                        _swsContext = ffmpeg.sws_getContext(
                            _srcWidth, _srcHeight, AVPixelFormat.AV_PIX_FMT_BGRA,
                            encWidth, encHeight, _videoCodecContext->pix_fmt,
                            ffmpeg.SWS_BILINEAR, null, null, null);

                        if (_swsContext == null)
                        {
                            Logger.Error("[INPROCESS-ENCODER] Failed to initialize SwsContext color conversion.");
                            return false;
                        }

                        // 4. Setup Audio Stream (if enabled)
                        HasAudio = audioChannels > 0;
                        if (HasAudio)
                        {
                            _inAudioSampleRate = audioSampleRate > 0 ? audioSampleRate : 48000;
                            AVCodec* audioCodec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
                            if (audioCodec != null)
                            {
                                _audioStream = ffmpeg.avformat_new_stream(_formatContext, null);
                                _audioCodecContext = ffmpeg.avcodec_alloc_context3(audioCodec);

                                _audioCodecContext->codec_id = AVCodecID.AV_CODEC_ID_AAC;
                                _audioCodecContext->codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO;
                                _audioCodecContext->sample_rate = _inAudioSampleRate;
                                _audioCodecContext->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
                                _audioCodecContext->bit_rate = 128_000;
                                _audioCodecContext->time_base = new AVRational { num = 1, den = _audioCodecContext->sample_rate };
                                _audioCodecContext->thread_count = 0;

                                ffmpeg.av_channel_layout_default(&_audioCodecContext->ch_layout, audioChannels);

                                if (globalHeader)
                                {
                                    _audioCodecContext->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
                                }

                                int audioOpenRet = ffmpeg.avcodec_open2(_audioCodecContext, audioCodec, null);
                                if (audioOpenRet == 0)
                                {
                                    ffmpeg.avcodec_parameters_from_context(_audioStream->codecpar, _audioCodecContext);
                                    _audioStream->time_base = _audioCodecContext->time_base;

                                    _audioFrameSize = _audioCodecContext->frame_size > 0 ? _audioCodecContext->frame_size : 1024;
                                    _audioFifo = ffmpeg.av_audio_fifo_alloc(_audioCodecContext->sample_fmt, _audioCodecContext->ch_layout.nb_channels, _audioFrameSize * 4);

                                    _encodedAudioFrame = ffmpeg.av_frame_alloc();
                                    _encodedAudioFrame->nb_samples = _audioFrameSize;
                                    _encodedAudioFrame->format = (int)_audioCodecContext->sample_fmt;
                                    _encodedAudioFrame->sample_rate = _audioCodecContext->sample_rate;
                                    ffmpeg.av_channel_layout_copy(&_encodedAudioFrame->ch_layout, &_audioCodecContext->ch_layout);
                                    ffmpeg.av_frame_get_buffer(_encodedAudioFrame, 0);

                                    // Allocate SwrContext for float interleaved -> FLTP planar conversion
                                    AVChannelLayout inLayout;
                                    ffmpeg.av_channel_layout_default(&inLayout, audioChannels);

                                    SwrContext* swr = null;
                                    ffmpeg.swr_alloc_set_opts2(
                                        &swr,
                                        &_audioCodecContext->ch_layout, _audioCodecContext->sample_fmt, _audioCodecContext->sample_rate,
                                        &inLayout, AVSampleFormat.AV_SAMPLE_FMT_FLT, _inAudioSampleRate,
                                        0, null);
                                    _swrContext = swr;
                                    int swrRet = ffmpeg.swr_init(_swrContext);
                                    if (swrRet < 0 || _audioFifo == null)
                                    {
                                        Logger.Warn($"[INPROCESS-ENCODER] Audio resampler/FIFO init failed ({FormatAvError(swrRet)}). Continuing video-only.");
                                        HasAudio = false;
                                    }
                                    else
                                    {
                                        Logger.Info("[INPROCESS-ENCODER] In-process AAC audio encoder & FIFO initialized.");
                                    }
                                }
                                else
                                {
                                    Logger.Warn($"[INPROCESS-ENCODER] Failed to open AAC audio codec: {FormatAvError(audioOpenRet)}");
                                    HasAudio = false;
                                }
                            }
                        }

                        // 5. Open Destination URL (RTMPS/RTMP/File)
                        if ((_formatContext->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
                        {
                            AVDictionary* ioOptions = null;
                            if (destinationUrl.StartsWith("rtmps://", StringComparison.OrdinalIgnoreCase))
                            {
                                ffmpeg.av_dict_set(&ioOptions, "tls_verify", "0", 0);
                            }

                            AVIOContext* pb = null;
                            int ioRet = ffmpeg.avio_open2(&pb, destinationUrl, ffmpeg.AVIO_FLAG_WRITE, null, &ioOptions);
                            ffmpeg.av_dict_free(&ioOptions);
                            if (ioRet < 0)
                            {
                                Logger.Error($"[INPROCESS-ENCODER] Failed to open output URL '{destinationUrl}': {FormatAvError(ioRet)}");
                                return false;
                            }
                            _formatContext->pb = pb;
                        }

                        // Set metadata tags
                        long startEpochMs = new DateTimeOffset(calibratedStartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
                        ffmpeg.av_dict_set(&_formatContext->metadata, "itb_start_epoch_ms", startEpochMs.ToString(), 0);
                        ffmpeg.av_dict_set(&_formatContext->metadata, "hostname", Environment.MachineName, 0);

                        // 6. Write Stream Header
                        AVDictionary* headerOptions = null;
                        if (formatName == "flv")
                        {
                            ffmpeg.av_dict_set(&headerOptions, "flvflags", "no_duration_filesize", 0);
                        }
                        else if (formatName == "mp4")
                        {
                            ffmpeg.av_dict_set(&headerOptions, "movflags", "+faststart", 0);
                        }

                        int headerRet = ffmpeg.avformat_write_header(_formatContext, &headerOptions);
                        ffmpeg.av_dict_free(&headerOptions);
                        if (headerRet < 0)
                        {
                            Logger.Error($"[INPROCESS-ENCODER] avformat_write_header failed: {FormatAvError(headerRet)}");
                            return false;
                        }
                        _headerWritten = true;

                        // 7. Allocate reusable frames & packets
                        _encodedVideoFrame = ffmpeg.av_frame_alloc();
                        _encodedVideoFrame->format = (int)_videoCodecContext->pix_fmt;
                        _encodedVideoFrame->width = _videoCodecContext->width;
                        _encodedVideoFrame->height = _videoCodecContext->height;
                        ffmpeg.av_frame_get_buffer(_encodedVideoFrame, 32);

                        _videoPacket = ffmpeg.av_packet_alloc();
                        _audioPacket = ffmpeg.av_packet_alloc();

                        _videoFrameIndex = 0;
                        _audioSampleIndex = 0;
                        _isInitialized = true;

                        Logger.Info($"[INPROCESS-ENCODER] Pipeline initialized and ready. Encoder: {selectedEncoderName}, Output: {formatName}");
                        return true;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"[INPROCESS-ENCODER] Initialization exception: {ex}");
                        Dispose();
                        return false;
                    }
                }
            }, cancellationToken);
        }

        public Task<bool> CompleteAudioHandshakeAsync(CancellationToken cancellationToken)
        {
            // In-process encoder does not require external TCP loopback socket handshake
            return Task.FromResult(true);
        }

        public bool WriteVideoFrame(byte[] frameData)
        {
            if (!_isInitialized || _isDisposed || _videoCodecContext == null || _formatContext == null) return false;

            lock (_syncLock)
            {
                try
                {
                    fixed (byte* pSrc = frameData)
                    {
                        byte*[] srcData = { pSrc };
                        int[] srcLinesize = { _srcWidth * 4 };

                        ffmpeg.av_frame_make_writable(_encodedVideoFrame);

                        ffmpeg.sws_scale(
                            _swsContext,
                            srcData, srcLinesize, 0, _srcHeight,
                            _encodedVideoFrame->data, _encodedVideoFrame->linesize);

                        _encodedVideoFrame->pts = _videoFrameIndex++;

                        int sendRet = ffmpeg.avcodec_send_frame(_videoCodecContext, _encodedVideoFrame);
                        if (sendRet < 0) return false;

                        while (ffmpeg.avcodec_receive_packet(_videoCodecContext, _videoPacket) == 0)
                        {
                            _videoPacket->stream_index = _videoStream->index;
                            ffmpeg.av_packet_rescale_ts(_videoPacket, _videoCodecContext->time_base, _videoStream->time_base);

                            ffmpeg.av_interleaved_write_frame(_formatContext, _videoPacket);
                            ffmpeg.av_packet_unref(_videoPacket);
                        }
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[INPROCESS-ENCODER] WriteVideoFrame error: {ex.Message}");
                    return false;
                }
            }
        }

        public void WriteAudioData(byte[] audioData)
        {
            WriteAudioData(audioData, 0, audioData.Length);
        }

        public void WriteAudioData(byte[] audioData, int offset, int count)
        {
            if (!_isInitialized || _isDisposed || !HasAudio || _audioCodecContext == null || _audioFifo == null || _encodedAudioFrame == null || _swrContext == null) return;

            lock (_syncLock)
            {
                AVFrame* resampled = null;
                try
                {
                    int channels = _audioCodecContext->ch_layout.nb_channels;
                    int bytesPerSample = sizeof(float) * channels;
                    if (bytesPerSample <= 0) return;

                    int samplesCount = count / bytesPerSample;
                    if (samplesCount <= 0) return;

                    fixed (byte* pAudio = &audioData[offset])
                    {
                        long delay = ffmpeg.swr_get_delay(_swrContext, _inAudioSampleRate);
                        int maxOutSamples = (int)ffmpeg.av_rescale_rnd(
                            delay + samplesCount,
                            _audioCodecContext->sample_rate,
                            _inAudioSampleRate,
                            AVRounding.AV_ROUND_UP);
                        maxOutSamples = Math.Max(maxOutSamples, samplesCount);

                        resampled = ffmpeg.av_frame_alloc();
                        if (resampled == null) return;

                        resampled->nb_samples = maxOutSamples;
                        resampled->format = (int)_audioCodecContext->sample_fmt;
                        resampled->sample_rate = _audioCodecContext->sample_rate;
                        ffmpeg.av_channel_layout_copy(&resampled->ch_layout, &_audioCodecContext->ch_layout);
                        if (ffmpeg.av_frame_get_buffer(resampled, 0) < 0) return;

                        byte* inPtr = pAudio;
                        byte** inData = &inPtr;
                        byte** outData = (byte**)&resampled->data;
                        int converted = ffmpeg.swr_convert(_swrContext, outData, maxOutSamples, inData, samplesCount);
                        if (converted > 0)
                        {
                            int needed = ffmpeg.av_audio_fifo_size(_audioFifo) + converted;
                            if (ffmpeg.av_audio_fifo_realloc(_audioFifo, needed) >= 0)
                            {
                                ffmpeg.av_audio_fifo_write(_audioFifo, (void**)&resampled->data, converted);
                            }
                        }

                        while (ffmpeg.av_audio_fifo_size(_audioFifo) >= _audioFrameSize)
                        {
                            ffmpeg.av_frame_make_writable(_encodedAudioFrame);
                            _encodedAudioFrame->nb_samples = _audioFrameSize;
                            int read = ffmpeg.av_audio_fifo_read(_audioFifo, (void**)&_encodedAudioFrame->data, _audioFrameSize);
                            if (read < _audioFrameSize) break;

                            _encodedAudioFrame->pts = _audioSampleIndex;
                            _audioSampleIndex += read;

                            if (ffmpeg.avcodec_send_frame(_audioCodecContext, _encodedAudioFrame) == 0)
                            {
                                while (ffmpeg.avcodec_receive_packet(_audioCodecContext, _audioPacket) == 0)
                                {
                                    _audioPacket->stream_index = _audioStream->index;
                                    ffmpeg.av_packet_rescale_ts(_audioPacket, _audioCodecContext->time_base, _audioStream->time_base);
                                    ffmpeg.av_interleaved_write_frame(_formatContext, _audioPacket);
                                    ffmpeg.av_packet_unref(_audioPacket);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (Interlocked.Increment(ref _audioErrorLogCount) <= 3)
                    {
                        Logger.Warn($"[INPROCESS-ENCODER] WriteAudioData error: {ex.Message}");
                    }
                }
                finally
                {
                    if (resampled != null)
                    {
                        ffmpeg.av_frame_free(&resampled);
                    }
                }
            }
        }

        private bool TryOpenVideoEncoder(
            int encWidth,
            int encHeight,
            int effectiveFps,
            long bitrateNum,
            bool globalHeader,
            out string selectedEncoderName)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(_config.VideoEncoder) &&
                !_config.VideoEncoder.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(_config.VideoEncoder.Trim());
            }

            foreach (string tier in new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264", "libopenh264" })
            {
                if (!candidates.Exists(c => c.Equals(tier, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add(tier);
                }
            }

            foreach (string candidateName in candidates)
            {
                AVCodec* codec = ffmpeg.avcodec_find_encoder_by_name(candidateName);
                if (codec != null && TryInitializeVideoCodecContext(codec, candidateName, encWidth, encHeight, effectiveFps, bitrateNum, globalHeader))
                {
                    selectedEncoderName = candidateName;
                    return true;
                }
            }

            AVCodec* defaultH264 = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_H264);
            if (defaultH264 != null)
            {
                string fallbackName = Marshal.PtrToStringUTF8((IntPtr)defaultH264->name) ?? "h264";
                if (TryInitializeVideoCodecContext(defaultH264, fallbackName, encWidth, encHeight, effectiveFps, bitrateNum, globalHeader))
                {
                    selectedEncoderName = fallbackName;
                    return true;
                }
            }

            selectedEncoderName = string.Empty;
            return false;
        }

        private bool TryInitializeVideoCodecContext(
            AVCodec* videoCodec,
            string encoderName,
            int encWidth,
            int encHeight,
            int effectiveFps,
            long bitrateNum,
            bool globalHeader)
        {
            AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(videoCodec);
            if (ctx == null) return false;

            AVDictionary* videoOptions = null;
            try
            {
                ctx->codec_id = videoCodec->id;
                ctx->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
                ctx->width = encWidth;
                ctx->height = encHeight;
                ctx->time_base = new AVRational { num = 1, den = effectiveFps };
                ctx->framerate = new AVRational { num = effectiveFps, den = 1 };
                ctx->gop_size = effectiveFps; // 1-second keyframe interval (Rule 1)
                ctx->keyint_min = effectiveFps;
                ctx->max_b_frames = 0; // Required for low-latency WebRTC WHEP playback
                ctx->bit_rate = bitrateNum;
                ctx->thread_count = 0;
                ctx->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;

                if (encoderName.Contains("nvenc", StringComparison.OrdinalIgnoreCase))
                {
                    ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
                    ffmpeg.av_dict_set(&videoOptions, "preset", "p2", 0);
                    ffmpeg.av_dict_set(&videoOptions, "tune", "ll", 0);
                    ffmpeg.av_dict_set(&videoOptions, "rc", "vbr", 0);
                    ffmpeg.av_dict_set(&videoOptions, "forced-idr", "1", 0);
                    ffmpeg.av_dict_set(&videoOptions, "surfaces", "2", 0);
                    ffmpeg.av_dict_set(&videoOptions, "delay", "0", 0);
                    ffmpeg.av_dict_set(&videoOptions, "gpu", "0", 0);
                }
                else if (encoderName.Contains("qsv", StringComparison.OrdinalIgnoreCase))
                {
                    ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
                    ffmpeg.av_dict_set(&videoOptions, "preset", "veryfast", 0);
                    ffmpeg.av_dict_set(&videoOptions, "forced_idr", "1", 0);
                    ffmpeg.av_dict_set(&videoOptions, "low_power", "1", 0);
                    ffmpeg.av_dict_set(&videoOptions, "async_depth", "1", 0);
                }
                else if (encoderName.Contains("amf", StringComparison.OrdinalIgnoreCase))
                {
                    ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
                    ffmpeg.av_dict_set(&videoOptions, "usage", "ultralowlatency", 0);
                    ffmpeg.av_dict_set(&videoOptions, "quality", "speed", 0);
                }
                else
                {
                    ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
                    if (encoderName.Contains("x264", StringComparison.OrdinalIgnoreCase))
                    {
                        ffmpeg.av_dict_set(&videoOptions, "preset", "ultrafast", 0);
                        ffmpeg.av_dict_set(&videoOptions, "tune", "zerolatency", 0);
                        ffmpeg.av_dict_set(&videoOptions, "profile", "baseline", 0);
                        ffmpeg.av_dict_set(&videoOptions, "threads", "auto", 0);
                    }
                }

                if (globalHeader)
                {
                    ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
                }

                int openRet = ffmpeg.avcodec_open2(ctx, videoCodec, &videoOptions);
                if (openRet < 0)
                {
                    Logger.Warn($"[INPROCESS-ENCODER] Encoder '{encoderName}' unavailable ({FormatAvError(openRet)}). Trying next tier...");
                    ffmpeg.avcodec_free_context(&ctx);
                    return false;
                }

                _videoCodecContext = ctx;
                Logger.Info($"[INPROCESS-ENCODER] Selected video encoder tier: '{encoderName}' ({encWidth}x{encHeight}, pix_fmt={ctx->pix_fmt})");
                return true;
            }
            catch
            {
                if (ctx != null)
                {
                    ffmpeg.avcodec_free_context(&ctx);
                }
                return false;
            }
            finally
            {
                ffmpeg.av_dict_free(&videoOptions);
            }
        }

        private static string FormatAvError(int err)
        {
            byte* buf = stackalloc byte[256];
            ffmpeg.av_strerror(err, buf, 256);
            return Marshal.PtrToStringUTF8((IntPtr)buf) ?? $"FFmpeg error {err}";
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _isInitialized = false;

            lock (_syncLock)
            {
                try
                {
                    if (_formatContext != null)
                    {
                        if (_headerWritten)
                        {
                            if (_videoCodecContext != null && _videoPacket != null && _videoStream != null)
                            {
                                ffmpeg.avcodec_send_frame(_videoCodecContext, null);
                                while (ffmpeg.avcodec_receive_packet(_videoCodecContext, _videoPacket) == 0)
                                {
                                    _videoPacket->stream_index = _videoStream->index;
                                    ffmpeg.av_packet_rescale_ts(_videoPacket, _videoCodecContext->time_base, _videoStream->time_base);
                                    ffmpeg.av_interleaved_write_frame(_formatContext, _videoPacket);
                                    ffmpeg.av_packet_unref(_videoPacket);
                                }
                            }

                            ffmpeg.av_write_trailer(_formatContext);
                        }

                        if ((_formatContext->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0 && _formatContext->pb != null)
                        {
                            AVIOContext* pb = _formatContext->pb;
                            ffmpeg.avio_closep(&pb);
                            _formatContext->pb = pb;
                        }
                    }

                    if (_swsContext != null)
                    {
                        ffmpeg.sws_freeContext(_swsContext);
                        _swsContext = null;
                    }

                    if (_swrContext != null)
                    {
                        fixed (SwrContext** swrPtr = &_swrContext)
                        {
                            ffmpeg.swr_free(swrPtr);
                        }
                    }

                    if (_audioFifo != null)
                    {
                        ffmpeg.av_audio_fifo_free(_audioFifo);
                        _audioFifo = null;
                    }

                    if (_encodedVideoFrame != null)
                    {
                        fixed (AVFrame** framePtr = &_encodedVideoFrame)
                        {
                            ffmpeg.av_frame_free(framePtr);
                        }
                    }

                    if (_encodedAudioFrame != null)
                    {
                        fixed (AVFrame** framePtr = &_encodedAudioFrame)
                        {
                            ffmpeg.av_frame_free(framePtr);
                        }
                    }

                    if (_videoPacket != null)
                    {
                        fixed (AVPacket** pktPtr = &_videoPacket)
                        {
                            ffmpeg.av_packet_free(pktPtr);
                        }
                    }

                    if (_audioPacket != null)
                    {
                        fixed (AVPacket** pktPtr = &_audioPacket)
                        {
                            ffmpeg.av_packet_free(pktPtr);
                        }
                    }

                    if (_videoCodecContext != null)
                    {
                        fixed (AVCodecContext** ctxPtr = &_videoCodecContext)
                        {
                            ffmpeg.avcodec_free_context(ctxPtr);
                        }
                    }

                    if (_audioCodecContext != null)
                    {
                        fixed (AVCodecContext** ctxPtr = &_audioCodecContext)
                        {
                            ffmpeg.avcodec_free_context(ctxPtr);
                        }
                    }

                    if (_formatContext != null)
                    {
                        fixed (AVFormatContext** fmtCtxPtr = &_formatContext)
                        {
                            ffmpeg.avformat_free_context(*fmtCtxPtr);
                        }
                        _formatContext = null;
                    }

                    Logger.Info("[INPROCESS-ENCODER] Disposed cleanly.");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[INPROCESS-ENCODER] Cleanup note: {ex.Message}");
                }
            }
        }
    }
}
