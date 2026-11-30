namespace ITB_SCREEN_RECORDER.Features.Extractor.Models
{
    /// <summary>
    /// Configuration options for the video extractor engine and concurrency limits.
    /// </summary>
    public class ExtractorOptions
    {
        public const string SectionName = "Extractor";

        /// <summary>
        /// Destination directory where cut videos and exported archives (Smart Cut / Tar Archives) are stored.
        /// </summary>
        public string ExportPath { get; set; } = @"C:\ProgramData\ITB-SCREEN-RECORDER\Exports";

        /// <summary>
        /// Maximum number of concurrent native media operations allowed for cutting and export operations.
        /// </summary>
        public int MaxConcurrentFfmpegProcesses { get; set; } = 4;

        public int MaxConcurrentMediaOperations
        {
            get => MaxConcurrentFfmpegProcesses;
            set => MaxConcurrentFfmpegProcesses = value;
        }
    }
}
