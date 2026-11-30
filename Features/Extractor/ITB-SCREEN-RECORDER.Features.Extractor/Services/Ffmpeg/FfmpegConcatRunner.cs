// ==========================================
// File: Features/Extractor/Services/FfmpegConcatRunner.cs
// ==========================================
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ITB_SCREEN_RECORDER.Core.Contracts.Media;
using ITB_SCREEN_RECORDER.Core.Media.Engine;
using Microsoft.Extensions.Logging;

namespace ITB_SCREEN_RECORDER.Features.Extractor.Services
{
    public class FfmpegConcatRunner : IFfmpegConcatRunner
    {
        private readonly IFfmpegBinaryResolver _binaryResolver;
        private readonly IMediaCompositionEngine _pipeline = new FfmpegInProcessPipeline();
        private readonly ILogger<FfmpegConcatRunner> _logger;

        public FfmpegConcatRunner(
            IFfmpegBinaryResolver binaryResolver,
            ILogger<FfmpegConcatRunner> logger)
        {
            _logger = logger;
            _binaryResolver = binaryResolver;
            _logger.LogInformation("Extractor initialized native in-process FFmpeg concat runner.");
        }

        public virtual async Task ExecuteStreamCopyAsync(string concatManifestContent, Stream destinationStream, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(concatManifestContent))
            {
                throw new ArgumentException("Concat manifest content cannot be empty.", nameof(concatManifestContent));
            }

            bool hasDummyGaps = concatManifestContent.Contains("dummy", StringComparison.OrdinalIgnoreCase);
            var caps = _binaryResolver.GetCapabilities();

            bool ok = await _pipeline.ConcatManifestToStreamAsync(
                concatManifestContent,
                destinationStream,
                hasDummyGaps,
                caps.VideoEncoder,
                ct).ConfigureAwait(false);

            if (!ok)
            {
                _logger.LogError("[FFmpeg Runner] Native in-process concat failed.");
                throw new InvalidOperationException("Native in-process FFmpeg concat failed.");
            }
        }
    }
}