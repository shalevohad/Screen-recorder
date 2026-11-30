// ==========================================
// File: Features/Extractor/Services/BridgeVideoGenerator.cs
// ==========================================
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ITB_SCREEN_RECORDER.Core.Contracts.Media;
using ITB_SCREEN_RECORDER.Core.Media.Engine;
using ITB_SCREEN_RECORDER.Features.Extractor.Models;
using Microsoft.Extensions.Logging;

namespace ITB_SCREEN_RECORDER.Features.Extractor.Services
{
    /// <summary>
    /// Generates bridge videos (e.g. synthetic "No Signal" test pattern frames with silent audio)
    /// to fill recording gaps and maintain timeline synchronization across multi-station exports.
    /// </summary>
    public class BridgeVideoGenerator : IBridgeVideoGenerator
    {
        private readonly IFfmpegBinaryResolver _binaryResolver;
        private readonly INoSignalPatternService _patternService;
        private readonly IMediaCompositionEngine _pipeline = new FfmpegInProcessPipeline();
        private readonly ILogger<BridgeVideoGenerator> _logger;

        public BridgeVideoGenerator(
            IFfmpegBinaryResolver binaryResolver,
            INoSignalPatternService patternService,
            ILogger<BridgeVideoGenerator> logger)
        {
            _binaryResolver = binaryResolver;
            _patternService = patternService;
            _logger = logger;
        }

        /// <summary>
        /// Generates a synthetic MP4 video bridge matching the target station's resolution, frame rate, and audio properties.
        /// </summary>
        /// <param name="durationSeconds">Duration of the gap in seconds.</param>
        /// <param name="probe">Target station metadata (resolution, fps, audio channels and sample rate).</param>
        /// <param name="tempDir">Temporary directory to write the generated bridge MP4 file.</param>
        /// <param name="forceIncludeAudio">Whether to generate a silent audio track matching the station's audio stream.</param>
        /// <param name="ct">Cancellation token for aborting generation.</param>
        /// <returns>The file path to the generated bridge video file.</returns>
        public async Task<string> GenerateMatchedBridgeVideoAsync(
            double durationSeconds,
            ProbedStationMetadata probe,
            string tempDir,
            bool forceIncludeAudio,
            CancellationToken ct = default)
        {
            string bridgePath = Path.Combine(tempDir, $"bridge_{Guid.NewGuid():N}.mp4");
            double fps = Math.Clamp(probe.Fps > 0 ? probe.Fps : 30.0, 10, 120);
            int width = probe.Width > 0 ? probe.Width : 1920;
            int height = probe.Height > 0 ? probe.Height : 1080;
            int sampleRate = probe.AudioSampleRate > 0 ? probe.AudioSampleRate : 48000;
            int channels = probe.AudioChannels > 0 ? probe.AudioChannels : 2;

            byte[]? noSignalBytes = await _patternService.GetOrCreateNoSignalFrameAsync(string.Empty, ct).ConfigureAwait(false);
            await _pipeline.GenerateSyntheticVideoAsync(
                bridgePath,
                width,
                height,
                fps,
                durationSeconds,
                forceIncludeAudio,
                sampleRate,
                channels,
                noSignalBytes,
                ct).ConfigureAwait(false);

            return bridgePath;
        }
    }
}