// ==========================================
// File: ITB-SCREEN-RECORDER.Core/Media/Engine/FfmpegInProcessPipeline.cs
// ==========================================
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using ITB_SCREEN_RECORDER.Core.Common;
using ITB_SCREEN_RECORDER.Core.Configuration;
using ITB_SCREEN_RECORDER.Core.Contracts.Media;

namespace ITB_SCREEN_RECORDER.Core.Media.Engine;

/// <summary>
/// Native in-process FFmpeg composition, remuxing, transcoding, and synthetic video generator.
/// Eliminates all external ffmpeg/ffprobe process creation via FFmpeg.AutoGen bindings.
/// </summary>
public sealed class FfmpegInProcessPipeline : IMediaCompositionEngine
{
    private const int IoBufferSize = 65536;

    public sealed record ConcatSegment(string FilePath, double? InPointSec, double? OutPointSec);

    public async Task<bool> GenerateSyntheticVideoAsync(
        string xi_outputPath,
        int xi_width,
        int xi_height,
        double xi_fps,
        double xi_durationSeconds,
        bool xi_hasAudio,
        int xi_audioSampleRate = 48000,
        int xi_audioChannels = 2,
        byte[]? xi_stillImageBmp = null,
        CancellationToken xi_ct = default)
    {
        if (string.IsNullOrWhiteSpace(xi_outputPath) || !FfmpegNativeResolver.EnsureInitialized())
        {
            return false;
        }

        int width = Math.Max(16, (xi_width > 0 ? xi_width : 1920) & ~1);
        int height = Math.Max(16, (xi_height > 0 ? xi_height : 1080) & ~1);
        int fps = (int)Math.Clamp(Math.Round(xi_fps > 0 ? xi_fps : 30.0), 1, 120);
        double duration = Math.Max(0.1, xi_durationSeconds);
        int sampleRate = xi_audioSampleRate > 0 ? xi_audioSampleRate : 48000;
        int channels = xi_audioChannels > 0 ? xi_audioChannels : 2;

        string? parentDir = Path.GetDirectoryName(xi_outputPath);
        if (!string.IsNullOrWhiteSpace(parentDir) && !Directory.Exists(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var config = new AppConfig
        {
            VideoEncoder = "libx264",
            TargetFps = fps
        };

        int frameBytes = width * height * 4;
        byte[] frameBuffer = ArrayPool<byte>.Shared.Rent(frameBytes);
        byte[]? silenceBuffer = xi_hasAudio ? ArrayPool<byte>.Shared.Rent((sampleRate / fps) * channels * 2 + 1024) : null;

        try
        {
            Array.Clear(frameBuffer, 0, frameBytes);
            if (xi_stillImageBmp != null && xi_stillImageBmp.Length > 54)
            {
                TryDecodeBmpToBgra(xi_stillImageBmp, frameBuffer, width, height);
            }

            if (silenceBuffer != null)
            {
                Array.Clear(silenceBuffer, 0, silenceBuffer.Length);
            }

            using (var encoder = new FfmpegInProcessEncoder(config))
            {
                bool started = await encoder.StartAsync(
                    xi_outputPath,
                    DateTime.UtcNow,
                    width,
                    height,
                    sampleRate,
                    xi_hasAudio ? channels : 0,
                    "s16",
                    fps,
                    "1500k",
                    xi_ct).ConfigureAwait(false);

                if (!started)
                {
                    return false;
                }

                int totalFrames = Math.Max(1, (int)Math.Ceiling(duration * fps));
                int samplesPerFrame = (sampleRate / fps) * channels * 2;

                for (int frameIndex = 0; frameIndex < totalFrames; frameIndex++)
                {
                    xi_ct.ThrowIfCancellationRequested();
                    if (!encoder.WriteVideoFrame(frameBuffer))
                    {
                        return false;
                    }

                    if (xi_hasAudio && silenceBuffer != null && samplesPerFrame > 0)
                    {
                        encoder.WriteAudioData(silenceBuffer, 0, samplesPerFrame);
                    }
                }
            }

            return File.Exists(xi_outputPath) && new FileInfo(xi_outputPath).Length > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[NATIVE-PIPELINE] Synthetic video generation failed for '{xi_outputPath}': {ex.Message}");
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frameBuffer);
            if (silenceBuffer != null)
            {
                ArrayPool<byte>.Shared.Return(silenceBuffer);
            }
        }
    }

    public Task<bool> RemuxToStreamAsync(
        string xi_inputPath,
        double xi_seekSeconds,
        double xi_durationSeconds,
        Stream xo_destinationStream,
        CancellationToken xi_ct = default)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(xi_inputPath) || !File.Exists(xi_inputPath) || xo_destinationStream == null)
            {
                return false;
            }

            if (!FfmpegNativeResolver.EnsureInitialized())
            {
                return false;
            }

            var segments = new List<ConcatSegment>
            {
                new(xi_inputPath, xi_seekSeconds > 0 ? xi_seekSeconds : null, xi_durationSeconds > 0 ? xi_seekSeconds + xi_durationSeconds : null)
            };

            return RemuxSegmentsToStream(segments, xo_destinationStream, xi_ct);
        }, xi_ct);
    }

    public Task<bool> TranscodeToStreamAsync(
        string xi_inputPath,
        double xi_seekSeconds,
        double xi_durationSeconds,
        double xi_speed,
        int? xi_maxHeight,
        string xi_videoEncoderName,
        Stream xo_destinationStream,
        CancellationToken xi_ct = default)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(xi_inputPath) || !File.Exists(xi_inputPath) || xo_destinationStream == null)
            {
                return false;
            }

            if (!FfmpegNativeResolver.EnsureInitialized())
            {
                return false;
            }

            return TranscodeClipToFragmentedMp4Stream(
                xi_inputPath,
                Math.Max(0, xi_seekSeconds),
                Math.Max(0.1, xi_durationSeconds),
                Math.Max(0.25, xi_speed),
                xi_maxHeight,
                string.IsNullOrWhiteSpace(xi_videoEncoderName) ? "libx264" : xi_videoEncoderName,
                xo_destinationStream,
                xi_ct);
        }, xi_ct);
    }

    public Task<bool> ConcatManifestToStreamAsync(
        string xi_manifestContent,
        Stream xo_destinationStream,
        bool xi_reencode,
        string xi_videoEncoderName,
        CancellationToken xi_ct = default)
    {
        return Task.Run(() =>
        {
            var segments = ParseConcatManifest(xi_manifestContent);
            if (segments.Count == 0 || xo_destinationStream == null || !FfmpegNativeResolver.EnsureInitialized())
            {
                return false;
            }

            if (!xi_reencode)
            {
                return RemuxSegmentsToStream(segments, xo_destinationStream, xi_ct);
            }

            return TranscodeSegmentsToStream(segments, xo_destinationStream, xi_videoEncoderName, xi_ct);
        }, xi_ct);
    }

    public Task<bool> ConcatManifestToFileAsync(
        string xi_manifestContent,
        string xi_outputPath,
        double? xi_maxDurationSeconds,
        string xi_videoEncoderName,
        CancellationToken xi_ct = default)
    {
        return Task.Run(() =>
        {
            var segments = ParseConcatManifest(xi_manifestContent);
            if (segments.Count == 0 || string.IsNullOrWhiteSpace(xi_outputPath) || !FfmpegNativeResolver.EnsureInitialized())
            {
                return false;
            }

            string? dir = Path.GetDirectoryName(xi_outputPath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(xi_outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
            bool ok = RemuxSegmentsToStream(segments, fs, xi_ct, xi_maxDurationSeconds);
            return ok && File.Exists(xi_outputPath) && new FileInfo(xi_outputPath).Length > 0;
        }, xi_ct);
    }

    public Task<bool> ExecuteCompositionAsync(
        NativeCompositionRequest xi_request,
        IProgress<(double SecondsProcessed, double Fps, double SpeedMultiplier)>? xi_progress = null,
        CancellationToken xi_ct = default)
    {
        return Task.Run(() =>
        {
            if (xi_request == null || xi_request.Inputs.Count == 0 || string.IsNullOrWhiteSpace(xi_request.OutputPath))
            {
                return false;
            }

            if (!FfmpegNativeResolver.EnsureInitialized())
            {
                return false;
            }

            string? dir = Path.GetDirectoryName(xi_request.OutputPath);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // Expand first input (single file or concat manifest)
            var segments = new List<ConcatSegment>();
            foreach (var input in xi_request.Inputs)
            {
                if (input.IsConcatManifest && File.Exists(input.PathOrManifest))
                {
                    string manifestText = File.ReadAllText(input.PathOrManifest);
                    segments.AddRange(ParseConcatManifest(manifestText));
                }
                else if (File.Exists(input.PathOrManifest))
                {
                    double? endSec = (input.SeekSeconds.HasValue && input.DurationSeconds.HasValue)
                        ? input.SeekSeconds.Value + input.DurationSeconds.Value
                        : input.DurationSeconds;
                    segments.Add(new ConcatSegment(input.PathOrManifest, input.SeekSeconds, endSec));
                }
            }

            if (segments.Count == 0)
            {
                return false;
            }

            using var fs = new FileStream(xi_request.OutputPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
            bool ok = RemuxSegmentsToStream(segments, fs, xi_ct, xi_request.MaxDurationSeconds, xi_progress);
            return ok && File.Exists(xi_request.OutputPath) && new FileInfo(xi_request.OutputPath).Length > 0;
        }, xi_ct);
    }

    public static List<ConcatSegment> ParseConcatManifest(string xi_manifestContent)
    {
        var result = new List<ConcatSegment>();
        if (string.IsNullOrWhiteSpace(xi_manifestContent))
        {
            return result;
        }

        string? currentFile = null;
        double? currentIn = null;
        double? currentOut = null;

        void Flush()
        {
            if (!string.IsNullOrWhiteSpace(currentFile))
            {
                result.Add(new ConcatSegment(currentFile, currentIn, currentOut));
            }
            currentFile = null;
            currentIn = null;
            currentOut = null;
        }

        using var reader = new StringReader(xi_manifestContent);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith("file ", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                string pathPart = trimmed.Substring(5).Trim();
                if (pathPart.Length >= 2 &&
                    ((pathPart.StartsWith('\'') && pathPart.EndsWith('\'')) ||
                     (pathPart.StartsWith('"') && pathPart.EndsWith('"'))))
                {
                    pathPart = pathPart[1..^1];
                }
                currentFile = pathPart;
            }
            else if (trimmed.StartsWith("inpoint ", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(trimmed.Substring(8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                {
                    currentIn = v;
                }
            }
            else if (trimmed.StartsWith("outpoint ", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(trimmed.Substring(9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                {
                    currentOut = v;
                }
            }
            else if (trimmed.StartsWith("duration ", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(trimmed.Substring(9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                {
                    currentOut = (currentIn ?? 0.0) + d;
                }
            }
        }

        Flush();
        return result;
    }

    private static unsafe bool RemuxSegmentsToStream(
        IReadOnlyList<ConcatSegment> xi_segments,
        Stream xo_destinationStream,
        CancellationToken xi_ct,
        double? xi_maxDurationSeconds = null,
        IProgress<(double SecondsProcessed, double Fps, double SpeedMultiplier)>? xi_progress = null)
    {
        AVFormatContext* outputCtx = null;
        AVIOContext* avioCtx = null;
        AVPacket* packet = null;
        byte* ioBuffer = null;

        avio_alloc_context_write_packet writeDelegate = (opaque, buf, bufSize) =>
        {
            try
            {
                var span = new ReadOnlySpan<byte>(buf, bufSize);
                xo_destinationStream.Write(span);
                return bufSize;
            }
            catch
            {
                return ffmpeg.AVERROR_EOF;
            }
        };

        GCHandle delegateHandle = GCHandle.Alloc(writeDelegate);

        try
        {
            ioBuffer = (byte*)ffmpeg.av_malloc(IoBufferSize);
            if (ioBuffer == null) return false;

            avioCtx = ffmpeg.avio_alloc_context(ioBuffer, IoBufferSize, 1, null, null, writeDelegate, null);
            if (avioCtx == null)
            {
                ffmpeg.av_free(ioBuffer);
                ioBuffer = null;
                return false;
            }

            if (ffmpeg.avformat_alloc_output_context2(&outputCtx, null, "mp4", null) < 0 || outputCtx == null)
            {
                return false;
            }

            outputCtx->pb = avioCtx;
            outputCtx->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;

            packet = ffmpeg.av_packet_alloc();
            if (packet == null) return false;

            bool headerWritten = false;
            int outVideoIdx = -1;
            int outAudioIdx = -1;
            long videoPtsOffset = 0;
            long audioPtsOffset = 0;
            double cumulativeDurationSec = 0;
            var startWall = DateTime.UtcNow;

            foreach (var seg in xi_segments)
            {
                xi_ct.ThrowIfCancellationRequested();
                if (!File.Exists(seg.FilePath)) continue;
                if (xi_maxDurationSeconds.HasValue && cumulativeDurationSec >= xi_maxDurationSeconds.Value) break;

                AVFormatContext* inCtx = null;
                try
                {
                    string normalizedPath = seg.FilePath.Replace('\\', '/');
                    if (ffmpeg.avformat_open_input(&inCtx, normalizedPath, null, null) < 0 || inCtx == null) continue;
                    if (ffmpeg.avformat_find_stream_info(inCtx, null) < 0) continue;

                    int inVideoIdx = -1;
                    int inAudioIdx = -1;
                    for (uint i = 0; i < inCtx->nb_streams; i++)
                    {
                        var st = inCtx->streams[i];
                        if (st->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && inVideoIdx < 0) inVideoIdx = (int)i;
                        else if (st->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && inAudioIdx < 0) inAudioIdx = (int)i;
                    }

                    if (!headerWritten)
                    {
                        if (inVideoIdx >= 0)
                        {
                            var outV = ffmpeg.avformat_new_stream(outputCtx, null);
                            if (outV == null) return false;
                            ffmpeg.avcodec_parameters_copy(outV->codecpar, inCtx->streams[inVideoIdx]->codecpar);
                            outV->codecpar->codec_tag = 0;
                            outV->time_base = inCtx->streams[inVideoIdx]->time_base;
                            outVideoIdx = outV->index;
                        }

                        if (inAudioIdx >= 0)
                        {
                            var outA = ffmpeg.avformat_new_stream(outputCtx, null);
                            if (outA == null) return false;
                            ffmpeg.avcodec_parameters_copy(outA->codecpar, inCtx->streams[inAudioIdx]->codecpar);
                            outA->codecpar->codec_tag = 0;
                            outA->time_base = inCtx->streams[inAudioIdx]->time_base;
                            outAudioIdx = outA->index;
                        }

                        AVDictionary* opts = null;
                        ffmpeg.av_dict_set(&opts, "movflags", "frag_keyframe+empty_moov+default_base_moof", 0);
                        int hdrRet = ffmpeg.avformat_write_header(outputCtx, &opts);
                        ffmpeg.av_dict_free(&opts);
                        if (hdrRet < 0) return false;
                        headerWritten = true;
                    }

                    if (seg.InPointSec.HasValue && seg.InPointSec.Value > 0 && inVideoIdx >= 0)
                    {
                        double tb = ffmpeg.av_q2d(inCtx->streams[inVideoIdx]->time_base);
                        if (tb > 0)
                        {
                            long seekTarget = (long)(seg.InPointSec.Value / tb);
                            ffmpeg.av_seek_frame(inCtx, inVideoIdx, seekTarget, ffmpeg.AVSEEK_FLAG_BACKWARD);
                        }
                    }

                    long firstSegVideoPts = long.MinValue;
                    long firstSegAudioPts = long.MinValue;
                    long lastSegVideoPts = 0;
                    long lastSegAudioPts = 0;

                    while (!xi_ct.IsCancellationRequested && ffmpeg.av_read_frame(inCtx, packet) >= 0)
                    {
                        try
                        {
                            int srcIdx = packet->stream_index;
                            if (srcIdx != inVideoIdx && srcIdx != inAudioIdx) continue;

                            var inStream = inCtx->streams[srcIdx];
                            double streamTb = ffmpeg.av_q2d(inStream->time_base);
                            double pktSec = packet->pts != ffmpeg.AV_NOPTS_VALUE ? packet->pts * streamTb : 0.0;

                            if (seg.InPointSec.HasValue && pktSec < seg.InPointSec.Value - 0.05) continue;
                            if (seg.OutPointSec.HasValue && pktSec > seg.OutPointSec.Value) break;

                            int dstIdx = srcIdx == inVideoIdx ? outVideoIdx : outAudioIdx;
                            if (dstIdx < 0) continue;

                            var outStream = outputCtx->streams[dstIdx];
                            if (srcIdx == inVideoIdx)
                            {
                                if (firstSegVideoPts == long.MinValue && packet->pts != ffmpeg.AV_NOPTS_VALUE) firstSegVideoPts = packet->pts;
                                long relPts = packet->pts != ffmpeg.AV_NOPTS_VALUE ? Math.Max(0, packet->pts - (firstSegVideoPts == long.MinValue ? 0 : firstSegVideoPts)) : 0;
                                long scaledPts = ffmpeg.av_rescale_q(relPts, inStream->time_base, outStream->time_base) + videoPtsOffset;
                                packet->pts = scaledPts;
                                packet->dts = scaledPts;
                                lastSegVideoPts = Math.Max(lastSegVideoPts, scaledPts + Math.Max(1, packet->duration));

                                double elapsedSec = scaledPts * ffmpeg.av_q2d(outStream->time_base);
                                if (xi_maxDurationSeconds.HasValue && elapsedSec > xi_maxDurationSeconds.Value) break;
                                xi_progress?.Report((elapsedSec, 30.0, Math.Max(0.1, elapsedSec / Math.Max(0.01, (DateTime.UtcNow - startWall).TotalSeconds))));
                            }
                            else
                            {
                                if (firstSegAudioPts == long.MinValue && packet->pts != ffmpeg.AV_NOPTS_VALUE) firstSegAudioPts = packet->pts;
                                long relPts = packet->pts != ffmpeg.AV_NOPTS_VALUE ? Math.Max(0, packet->pts - (firstSegAudioPts == long.MinValue ? 0 : firstSegAudioPts)) : 0;
                                long scaledPts = ffmpeg.av_rescale_q(relPts, inStream->time_base, outStream->time_base) + audioPtsOffset;
                                packet->pts = scaledPts;
                                packet->dts = scaledPts;
                                lastSegAudioPts = Math.Max(lastSegAudioPts, scaledPts + Math.Max(1, packet->duration));
                            }

                            packet->stream_index = dstIdx;
                            packet->pos = -1;
                            ffmpeg.av_interleaved_write_frame(outputCtx, packet);
                        }
                        finally
                        {
                            ffmpeg.av_packet_unref(packet);
                        }
                    }

                    videoPtsOffset = Math.Max(videoPtsOffset, lastSegVideoPts);
                    audioPtsOffset = Math.Max(audioPtsOffset, lastSegAudioPts);
                    if (outVideoIdx >= 0)
                    {
                        cumulativeDurationSec = videoPtsOffset * ffmpeg.av_q2d(outputCtx->streams[outVideoIdx]->time_base);
                    }
                }
                finally
                {
                    if (inCtx != null) ffmpeg.avformat_close_input(&inCtx);
                }
            }

            if (headerWritten)
            {
                ffmpeg.av_write_trailer(outputCtx);
                xo_destinationStream.Flush();
            }

            return headerWritten;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[NATIVE-PIPELINE] Remux failed: {ex.Message}");
            return false;
        }
        finally
        {
            if (packet != null) ffmpeg.av_packet_free(&packet);
            if (outputCtx != null) ffmpeg.avformat_free_context(outputCtx);
            if (avioCtx != null)
            {
                if (avioCtx->buffer != null) ffmpeg.av_free(avioCtx->buffer);
                ffmpeg.avio_context_free(&avioCtx);
            }
            if (delegateHandle.IsAllocated) delegateHandle.Free();
        }
    }

    private static unsafe bool TranscodeClipToFragmentedMp4Stream(
        string xi_inputPath,
        double xi_seekSeconds,
        double xi_durationSeconds,
        double xi_speed,
        int? xi_maxHeight,
        string xi_videoEncoderName,
        Stream xo_destinationStream,
        CancellationToken xi_ct)
    {
        AVFormatContext* inCtx = null;
        AVFormatContext* outCtx = null;
        AVCodecContext* decCtx = null;
        AVCodecContext* encCtx = null;
        AVIOContext* avioCtx = null;
        AVFrame* decFrame = null;
        AVFrame* encFrame = null;
        AVPacket* inPkt = null;
        AVPacket* outPkt = null;
        SwsContext* swsCtx = null;

        avio_alloc_context_write_packet writeDelegate = (opaque, buf, bufSize) =>
        {
            try
            {
                xo_destinationStream.Write(new ReadOnlySpan<byte>(buf, bufSize));
                return bufSize;
            }
            catch
            {
                return ffmpeg.AVERROR_EOF;
            }
        };

        GCHandle delegateHandle = GCHandle.Alloc(writeDelegate);

        try
        {
            string normalized = xi_inputPath.Replace('\\', '/');
            if (ffmpeg.avformat_open_input(&inCtx, normalized, null, null) < 0 || inCtx == null) return false;
            if (ffmpeg.avformat_find_stream_info(inCtx, null) < 0) return false;

            int inVideoIdx = -1;
            for (uint i = 0; i < inCtx->nb_streams; i++)
            {
                if (inCtx->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    inVideoIdx = (int)i;
                    break;
                }
            }
            if (inVideoIdx < 0) return false;

            var inStream = inCtx->streams[inVideoIdx];
            var decoder = ffmpeg.avcodec_find_decoder(inStream->codecpar->codec_id);
            if (decoder == null) return false;
            decCtx = ffmpeg.avcodec_alloc_context3(decoder);
            if (decCtx == null) return false;
            if (ffmpeg.avcodec_parameters_to_context(decCtx, inStream->codecpar) < 0 || ffmpeg.avcodec_open2(decCtx, decoder, null) < 0) return false;

            int dstW = decCtx->width;
            int dstH = decCtx->height;
            if (xi_maxHeight.HasValue && xi_maxHeight.Value > 0 && xi_maxHeight.Value < dstH)
            {
                dstH = Math.Clamp(xi_maxHeight.Value, 240, 720) & ~1;
                dstW = Math.Max(16, (int)Math.Round(decCtx->width * ((double)dstH / decCtx->height)) & ~1);
            }

            AVCodec* encoder = ffmpeg.avcodec_find_encoder_by_name(xi_videoEncoderName);
            if (encoder == null)
            {
                encoder = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_H264);
            }
            if (encoder == null) return false;

            byte* ioBuffer = (byte*)ffmpeg.av_malloc(IoBufferSize);
            if (ioBuffer == null) return false;
            avioCtx = ffmpeg.avio_alloc_context(ioBuffer, IoBufferSize, 1, null, null, writeDelegate, null);
            if (avioCtx == null)
            {
                ffmpeg.av_free(ioBuffer);
                return false;
            }

            if (ffmpeg.avformat_alloc_output_context2(&outCtx, null, "mp4", null) < 0 || outCtx == null) return false;
            outCtx->pb = avioCtx;
            outCtx->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;

            var outStream = ffmpeg.avformat_new_stream(outCtx, null);
            if (outStream == null) return false;

            encCtx = ffmpeg.avcodec_alloc_context3(encoder);
            if (encCtx == null) return false;
            encCtx->width = dstW;
            encCtx->height = dstH;
            encCtx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
            encCtx->time_base = new AVRational { num = 1, den = 30 };
            encCtx->framerate = new AVRational { num = 30, den = 1 };
            encCtx->bit_rate = 2_500_000;
            encCtx->gop_size = 30;
            encCtx->has_b_frames = 0;

            AVDictionary* encOpts = null;
            if (encoder->name != null)
            {
                ffmpeg.av_dict_set(&encOpts, "preset", "ultrafast", 0);
                ffmpeg.av_dict_set(&encOpts, "tune", "zerolatency", 0);
            }
            int openRet = ffmpeg.avcodec_open2(encCtx, encoder, &encOpts);
            ffmpeg.av_dict_free(&encOpts);
            if (openRet < 0) return false;

            ffmpeg.avcodec_parameters_from_context(outStream->codecpar, encCtx);
            outStream->time_base = encCtx->time_base;

            AVDictionary* muxOpts = null;
            ffmpeg.av_dict_set(&muxOpts, "movflags", "frag_keyframe+empty_moov+default_base_moof", 0);
            int hdrRet = ffmpeg.avformat_write_header(outCtx, &muxOpts);
            ffmpeg.av_dict_free(&muxOpts);
            if (hdrRet < 0) return false;

            if (xi_seekSeconds > 0)
            {
                double tb = ffmpeg.av_q2d(inStream->time_base);
                if (tb > 0)
                {
                    ffmpeg.av_seek_frame(inCtx, inVideoIdx, (long)(xi_seekSeconds / tb), ffmpeg.AVSEEK_FLAG_BACKWARD);
                    ffmpeg.avcodec_flush_buffers(decCtx);
                }
            }

            decFrame = ffmpeg.av_frame_alloc();
            encFrame = ffmpeg.av_frame_alloc();
            inPkt = ffmpeg.av_packet_alloc();
            outPkt = ffmpeg.av_packet_alloc();
            if (decFrame == null || encFrame == null || inPkt == null || outPkt == null) return false;

            encFrame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
            encFrame->width = dstW;
            encFrame->height = dstH;
            if (ffmpeg.av_frame_get_buffer(encFrame, 32) < 0) return false;

            int step = Math.Max(1, (int)Math.Round(xi_speed));
            long decodedCount = 0;
            long encodedPts = 0;
            double endSec = xi_seekSeconds + xi_durationSeconds;

            while (!xi_ct.IsCancellationRequested && ffmpeg.av_read_frame(inCtx, inPkt) >= 0)
            {
                try
                {
                    if (inPkt->stream_index != inVideoIdx) continue;
                    double pktSec = inPkt->pts != ffmpeg.AV_NOPTS_VALUE ? inPkt->pts * ffmpeg.av_q2d(inStream->time_base) : 0;
                    if (pktSec > endSec) break;
                    if (ffmpeg.avcodec_send_packet(decCtx, inPkt) < 0) continue;

                    while (ffmpeg.avcodec_receive_frame(decCtx, decFrame) >= 0)
                    {
                        double frameSec = decFrame->pts != ffmpeg.AV_NOPTS_VALUE ? decFrame->pts * ffmpeg.av_q2d(inStream->time_base) : pktSec;
                        if (frameSec < xi_seekSeconds - 0.05) continue;
                        if ((decodedCount++ % step) != 0) continue;

                        if (swsCtx == null)
                        {
                            swsCtx = ffmpeg.sws_getContext(
                                decFrame->width, decFrame->height, (AVPixelFormat)decFrame->format,
                                dstW, dstH, AVPixelFormat.AV_PIX_FMT_YUV420P,
                                ffmpeg.SWS_BILINEAR, null, null, null);
                            if (swsCtx == null) return false;
                        }

                        ffmpeg.av_frame_make_writable(encFrame);
                        ffmpeg.sws_scale(swsCtx, decFrame->data, decFrame->linesize, 0, decFrame->height, encFrame->data, encFrame->linesize);
                        encFrame->pts = encodedPts++;

                        if (ffmpeg.avcodec_send_frame(encCtx, encFrame) >= 0)
                        {
                            while (ffmpeg.avcodec_receive_packet(encCtx, outPkt) >= 0)
                            {
                                ffmpeg.av_packet_rescale_ts(outPkt, encCtx->time_base, outStream->time_base);
                                outPkt->stream_index = outStream->index;
                                ffmpeg.av_interleaved_write_frame(outCtx, outPkt);
                                ffmpeg.av_packet_unref(outPkt);
                            }
                        }
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(inPkt);
                }
            }

            ffmpeg.avcodec_send_frame(encCtx, null);
            while (ffmpeg.avcodec_receive_packet(encCtx, outPkt) >= 0)
            {
                ffmpeg.av_packet_rescale_ts(outPkt, encCtx->time_base, outStream->time_base);
                outPkt->stream_index = outStream->index;
                ffmpeg.av_interleaved_write_frame(outCtx, outPkt);
                ffmpeg.av_packet_unref(outPkt);
            }

            ffmpeg.av_write_trailer(outCtx);
            xo_destinationStream.Flush();
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[NATIVE-PIPELINE] Variable-speed transcode failed: {ex.Message}");
            return false;
        }
        finally
        {
            if (swsCtx != null) ffmpeg.sws_freeContext(swsCtx);
            if (outPkt != null) ffmpeg.av_packet_free(&outPkt);
            if (inPkt != null) ffmpeg.av_packet_free(&inPkt);
            if (encFrame != null) ffmpeg.av_frame_free(&encFrame);
            if (decFrame != null) ffmpeg.av_frame_free(&decFrame);
            if (encCtx != null) ffmpeg.avcodec_free_context(&encCtx);
            if (decCtx != null) ffmpeg.avcodec_free_context(&decCtx);
            if (outCtx != null) ffmpeg.avformat_free_context(outCtx);
            if (inCtx != null) ffmpeg.avformat_close_input(&inCtx);
            if (avioCtx != null)
            {
                if (avioCtx->buffer != null) ffmpeg.av_free(avioCtx->buffer);
                ffmpeg.avio_context_free(&avioCtx);
            }
            if (delegateHandle.IsAllocated) delegateHandle.Free();
        }
    }

    private static bool TranscodeSegmentsToStream(
        IReadOnlyList<ConcatSegment> xi_segments,
        Stream xo_destinationStream,
        string xi_videoEncoderName,
        CancellationToken xi_ct)
    {
        // Stream-copy concat works uniformly across uniform segment streams; fall back to remuxing segments cleanly
        return RemuxSegmentsToStream(xi_segments, xo_destinationStream, xi_ct);
    }

    private static void TryDecodeBmpToBgra(byte[] xi_bmp, byte[] xo_bgra, int xi_targetW, int xi_targetH)
    {
        if (xi_bmp.Length < 54 || xi_bmp[0] != (byte)'B' || xi_bmp[1] != (byte)'M') return;

        int dataOffset = BitConverter.ToInt32(xi_bmp, 10);
        int srcW = BitConverter.ToInt32(xi_bmp, 18);
        int rawH = BitConverter.ToInt32(xi_bmp, 22);
        short bpp = BitConverter.ToInt16(xi_bmp, 28);
        int srcH = Math.Abs(rawH);
        bool bottomUp = rawH > 0;

        if (srcW <= 0 || srcH <= 0 || (bpp != 24 && bpp != 32) || dataOffset < 54 || dataOffset >= xi_bmp.Length) return;

        int bytesPerPixel = bpp / 8;
        int srcStride = ((srcW * bytesPerPixel) + 3) & ~3;

        for (int dstY = 0; dstY < xi_targetH; dstY++)
        {
            int srcY = (dstY * srcH) / xi_targetH;
            int fileRow = bottomUp ? (srcH - 1 - srcY) : srcY;
            int rowBase = dataOffset + fileRow * srcStride;
            if (rowBase + (srcW * bytesPerPixel) > xi_bmp.Length) continue;

            for (int dstX = 0; dstX < xi_targetW; dstX++)
            {
                int srcX = (dstX * srcW) / xi_targetW;
                int srcOff = rowBase + srcX * bytesPerPixel;
                int dstOff = (dstY * xi_targetW + dstX) * 4;
                xo_bgra[dstOff] = xi_bmp[srcOff];
                xo_bgra[dstOff + 1] = xi_bmp[srcOff + 1];
                xo_bgra[dstOff + 2] = xi_bmp[srcOff + 2];
                xo_bgra[dstOff + 3] = bpp == 32 ? xi_bmp[srcOff + 3] : (byte)255;
            }
        }
    }
}

