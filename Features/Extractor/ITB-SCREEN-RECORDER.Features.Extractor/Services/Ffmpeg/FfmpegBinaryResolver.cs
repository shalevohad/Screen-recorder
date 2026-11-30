// ==========================================
// File: Features/Extractor/Services/FfmpegBinaryResolver.cs
// ==========================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ITB_SCREEN_RECORDER.Features.Extractor.Models;
using ITB_SCREEN_RECORDER.Core.Media.Engine;

namespace ITB_SCREEN_RECORDER.Features.Extractor.Services
{
    public class FfmpegBinaryResolver : IFfmpegBinaryResolver
    {
        protected readonly ExtractorOptions Options;
        protected readonly ILogger<FfmpegBinaryResolver> Logger;

        // One-time process-wide static cache: capabilities are evaluated once upon startup and cached permanently
        private static FfmpegHardwareCapabilities? _cachedCapabilities;
        private static readonly object _probeLock = new();

        public FfmpegBinaryResolver(IOptions<ExtractorOptions> options, ILogger<FfmpegBinaryResolver> logger)
        {
            Options = options.Value;
            Logger = logger;
        }

        public virtual string ResolveFfmpeg() => string.Empty;
        public virtual string ResolveFfprobe() => string.Empty;

        public virtual string ResolveBinary(string baseName)
        {
            string binaryName = OperatingSystem.IsWindows() ? $"{baseName}.exe" : baseName;

            return string.Empty;
        }

        public FfmpegHardwareCapabilities GetCapabilities()
        {
            if (_cachedCapabilities != null) return _cachedCapabilities;

            lock (_probeLock)
            {
                if (_cachedCapabilities != null) return _cachedCapabilities;
                _cachedCapabilities = ProbeHardwareCapabilities();
                return _cachedCapabilities;
            }
        }

        public string GetOptimalVideoEncoderArgs(int? bitrateKbps = null)
        {
            return GetOptimalVideoEncoderArgs(bitrateKbps, zeroLatency: false);
        }

        public string GetOptimalVideoEncoderArgs(bool zeroLatency)
        {
            return GetOptimalVideoEncoderArgs(bitrateKbps: null, zeroLatency: zeroLatency);
        }

        public string GetOptimalVideoEncoderArgs(int? bitrateKbps, bool zeroLatency)
        {
            var caps = GetCapabilities();
            string baseArgs = zeroLatency ? caps.ZeroLatencyEncoderArgs : caps.EncoderArgs;

            if (bitrateKbps.HasValue && bitrateKbps.Value > 0)
            {
                var rx = new System.Text.RegularExpressions.Regex(@"-maxrate \d+k -bufsize \d+k");
                if (rx.IsMatch(baseArgs))
                {
                    return rx.Replace(baseArgs, $"-b:v {bitrateKbps.Value}k -maxrate {bitrateKbps.Value}k -bufsize {bitrateKbps.Value}k");
                }
                return $"{baseArgs} -b:v {bitrateKbps.Value}k -maxrate {bitrateKbps.Value}k -bufsize {bitrateKbps.Value}k";
            }
            return baseArgs;
        }

        /// <summary>
        /// Probes available GPU hardware encoders via a tiny (100ms) synthetic frame encoding run once per process lifetime.
        /// Evaluates NVIDIA NVENC -> Intel QuickSync QSV -> CPU libx264 software fallback in strict priority order.
        /// </summary>
        /// <returns>The verified hardware encoding capabilities descriptor.</returns>
        protected virtual FfmpegHardwareCapabilities ProbeHardwareCapabilities()
        {
            Logger.LogInformation("[FFmpeg Resolver] Probing hardware encoder capabilities through native bindings.");

            // 1. Probe NVIDIA NVENC (CUDA)
            if (TestSyntheticEncoder("h264_nvenc"))
            {
                Logger.LogInformation("[FFmpeg Resolver] >>> NVIDIA GPU acceleration verified: h264_nvenc engaged.");
                return new FfmpegHardwareCapabilities
                {
                    HardwareType = "NVIDIA NVENC",
                    VideoEncoder = "h264_nvenc",
                    EncoderArgs = "-c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq 19 -b:v 0 -maxrate 16000k -bufsize 32000k",
                    ZeroLatencyEncoderArgs = "-c:v h264_nvenc -preset p2 -tune ull -zerolatency 1 -rc vbr -cq 21 -b:v 0 -maxrate 6000k -bufsize 6000k -pix_fmt yuv420p",
                    HwaccelDecodeArgs = "-hwaccel cuda",
                    IsGpuAccelerated = true
                };
            }

            // 2. Probe Intel QuickSync (QSV)
            if (TestSyntheticEncoder("h264_qsv"))
            {
                Logger.LogInformation("[FFmpeg Resolver] >>> Intel QSV hardware acceleration verified: h264_qsv engaged.");
                return new FfmpegHardwareCapabilities
                {
                    HardwareType = "Intel QSV",
                    VideoEncoder = "h264_qsv",
                    EncoderArgs = "-c:v h264_qsv -preset medium -global_quality 19 -b:v 0 -maxrate 16000k -bufsize 32000k",
                    ZeroLatencyEncoderArgs = "-c:v h264_qsv -preset veryfast -global_quality 21 -b:v 0 -maxrate 6000k -bufsize 6000k -pix_fmt yuv420p",
                    HwaccelDecodeArgs = "-hwaccel qsv",
                    IsGpuAccelerated = true
                };
            }

            // 3. Software Fallback: CPU (libx264)
            Logger.LogInformation("[FFmpeg Resolver] >>> No functional GPU encoder verified. Operating in standard CPU mode (libx264).");
            return new FfmpegHardwareCapabilities
            {
                HardwareType = "CPU",
                VideoEncoder = "libx264",
                EncoderArgs = "-c:v libx264 -preset fast -crf 18 -maxrate 16000k -bufsize 32000k",
                ZeroLatencyEncoderArgs = "-c:v libx264 -preset veryfast -tune zerolatency -crf 21 -maxrate 6000k -bufsize 6000k -threads 2 -pix_fmt yuv420p",
                HwaccelDecodeArgs = "-hwaccel auto",
                IsGpuAccelerated = false
            };
        }

        private bool TestSyntheticEncoder(string encoder)
        {
            try
            {
                return FfmpegNativeCapabilities.SupportsEncoder(encoder);
            }
            catch
            {
                return false;
            }
        }

    }
}
