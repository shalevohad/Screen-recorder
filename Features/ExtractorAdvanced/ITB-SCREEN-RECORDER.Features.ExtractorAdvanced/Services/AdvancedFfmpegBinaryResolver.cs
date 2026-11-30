// ==========================================
// File: Features/ExtractorAdvanced/Services/AdvancedFfmpegBinaryResolver.cs
// ==========================================
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ITB_SCREEN_RECORDER.Features.Extractor.Models;
using ITB_SCREEN_RECORDER.Features.Extractor.Services;

namespace ITB_SCREEN_RECORDER.Features.ExtractorAdvanced.Services
{
    /// <summary>
    /// Compatibility capability provider for the native media pipeline.
    /// </summary>
    public class AdvancedFfmpegBinaryResolver : FfmpegBinaryResolver
    {
        public AdvancedFfmpegBinaryResolver(
            IOptions<ExtractorOptions> options,
            ILogger<AdvancedFfmpegBinaryResolver> logger)
            : base(options, logger)
        {
        }

    }
}
