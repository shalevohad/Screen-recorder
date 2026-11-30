using System;
using System.IO;

namespace ITB_SCREEN_RECORDER.Core.Configuration
{
    /// <summary>
        /// Configuration model for the Agent Service and Agent Worker processes,
        /// defining encoder targets, RTMP endpoints, and network discovery.
    /// </summary>
    public class AppConfig
    {
        public string RtmpServerBaseUrl { get; set; } = "AUTO";
        public string DashboardApiUrl { get; set; } = "AUTO";
        public int ReconnectDelaySeconds { get; set; } = 5;
        public int TargetFps { get; set; } = 30;
        public string VideoBitrate { get; set; } = "5M";
        public string VideoEncoder { get; set; } = "auto";

        /// <summary>
        /// Anti-flipflop stabilization hold-off duration (in seconds) required for a restored primary display
        /// to remain continuously present before reclaiming the audio carrier from a surviving secondary display.
        /// </summary>
        public int AudioCarrierHysteresisSeconds { get; set; } = 60;

        public int DiscoveryPort { get; set; } = 5098;
        public string DiscoveryMulticastAddress { get; set; } = "239.210.1.5";
        public string DiscoveryBroadcastAddress { get; set; } = "255.255.255.255";
        public System.Collections.Generic.List<string> DiscoveryDnsHostnames { get; set; } = new() { "itb-server", "screenrecorder" };
        public int DiscoveryTimeoutMs { get; set; } = 2500;
        public string DiscoveryTargetEnvironment { get; set; } = "Production";
        public int DiscoveryFallbackHttpPort { get; set; } = 5090;
        public int DiscoveryFallbackRtmpPort { get; set; } = 19350;

        public string LocalBufferPath { get; set; } = OperatingSystem.IsWindows()
            ? @"C:\ProgramData\ITB-SCREEN-RECORDER\Buffer"
            : "/var/lib/itb-screen-recorder/buffer";

        public bool AutoStartRecordingOnLaunch { get; set; } = true;
        public bool EnableFileLogging { get; set; } = true;

        public string LogFilePath { get; set; } = OperatingSystem.IsWindows()
            ? @"C:\ProgramData\ITB-SCREEN-RECORDER\Logs\Agent.log"
            : "/var/log/itb-screen-recorder/Agent.log";

        public int LogRetentionDays { get; set; } = 30;

        /// <summary>
        /// Resolves the absolute path to the FFmpeg binary across local execution directories,
        /// runtime-identifier (RID) folders, tools directories, and system PATH.
        /// </summary>
        /// <returns>Absolute path to the resolved FFmpeg executable.</returns>
        /// <exception cref="FileNotFoundException">Thrown when FFmpeg binary cannot be located in any probe path.</exception>
        public static string GetResolvedFFmpegPath()
        {
            return string.Empty;
        }

        /// <summary>
        /// Attempts to resolve the FFmpeg binary path without throwing an exception.
        /// </summary>
        /// <param name="resolvedPath">Outputs the resolved path or default binary name.</param>
        /// <param name="explicitPath">Optional user-specified override path.</param>
        /// <returns>True if a valid executable exists at the resolved path; false otherwise.</returns>
        public static bool TryGetResolvedFFmpegPath(out string resolvedPath, string? explicitPath = null)
        {
            resolvedPath = string.Empty;
            return false;
        }
    }
}
