using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Threading;
using FFmpeg.AutoGen;
using ITB_SCREEN_RECORDER.Core.Common;
using ITB_SCREEN_RECORDER.Core.Configuration;
using ITB_SCREEN_RECORDER.Core.Media.Engine;

namespace ITB_SCREEN_RECORDER.Core.Diagnostics
{
    public class EncoderProbeStep
    {
        public string Tier { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Codec { get; set; } = string.Empty;
        public string Status { get; set; } = "untested"; // "selected", "failed", "untested"
        public string FailureReason { get; set; } = string.Empty;
    }

    public class GpuHardwareInfo
    {
        public string Name { get; set; } = string.Empty;
        public string DriverVersion { get; set; } = string.Empty;
        public string Provider { get; set; } = string.Empty;

        public GpuHardwareInfo() { }
        public GpuHardwareInfo(string name, string driverVersion, string provider)
        {
            Name = name;
            DriverVersion = driverVersion;
            Provider = provider;
        }
    }

    public class EncoderProbeReport
    {
        public string SelectedEncoder { get; set; } = "libx264";
        public List<EncoderProbeStep> Steps { get; set; } = new();
        public List<GpuHardwareInfo> DetectedGpus { get; set; } = new();
    }

    public class HardwareMetricsSnapshot
    {
        public double HostCpuUsagePct { get; set; }
        public double ProcessCpuUsagePct { get; set; }
        public double Gpu3dUsagePct { get; set; }
        public double GpuNvencUsagePct { get; set; }
        public double ProcessRamMb { get; set; }
        public double HostRamUsagePct { get; set; }
        public double HostTotalRamMb { get; set; }
    }

    public static class HardwareProbe
    {
        private static string? _resolvedEncoder;
        private static EncoderProbeReport? _cachedProbeReport;
        private static readonly SemaphoreSlim _probeLock = new(1, 1);
        private static HardwareTelemetry? _telemetryEngine;

#if WINDOWS
        // Windows GPU Cache
        private static readonly Dictionary<string, PerformanceCounter> _windowsGpuCounters = new();
        private static DateTime _lastWindowsGpuRefresh = DateTime.MinValue;
#endif

        // Linux GPU Cache
        private static double _cachedLinux3d = 0;
        private static double _cachedLinuxNvenc = 0;
        private static DateTime _lastLinuxGpuRefresh = DateTime.MinValue;

        private static readonly object _gpuLock = new object();

        public static async Task<EncoderProbeReport> GetEncoderProbeReportAsync(string? ffmpegPath = null)
        {
            if (_cachedProbeReport != null)
                return _cachedProbeReport;

            await _probeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_cachedProbeReport != null)
                    return _cachedProbeReport;

                var report = new EncoderProbeReport();
                var nvencStep = new EncoderProbeStep { Tier = "Tier 1", Name = "NVIDIA NVENC", Codec = "h264_nvenc" };
                var amfStep = new EncoderProbeStep { Tier = "Tier 2", Name = "AMD AMF", Codec = "h264_amf" };
                var qsvStep = new EncoderProbeStep { Tier = "Tier 3", Name = "Intel QuickSync", Codec = "h264_qsv" };
                var cpuStep = new EncoderProbeStep { Tier = "Tier 4", Name = "CPU Fallback", Codec = "libx264" };

                report.Steps.Add(nvencStep);
                report.Steps.Add(amfStep);
                report.Steps.Add(qsvStep);
                report.Steps.Add(cpuStep);

                if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
                {
                    if (!FfmpegNativeResolver.EnsureInitialized())
                    {
                        nvencStep.Status = "failed";
                        nvencStep.FailureReason = "FFmpeg native libraries missing";
                        amfStep.Status = "failed";
                        amfStep.FailureReason = "FFmpeg native libraries missing";
                        qsvStep.Status = "failed";
                        qsvStep.FailureReason = "FFmpeg native libraries missing";
                        cpuStep.Status = "selected";
                        report.SelectedEncoder = "libx264";
                        _cachedProbeReport = report;
                        _resolvedEncoder = "libx264";
                        return report;
                    }

                    Logger.Info("[PROBE] Native FFmpeg libraries detected. Continuing in-process encoder validation without spawning external FFmpeg processes.");
                }

                Logger.Info($"[PROBE] Probing hardware acceleration pipeline using native FFmpeg bindings: '{ffmpegPath ?? FfmpegNativeResolver.ResolvedNativePath}'");

                var detectedGpus = GetDetectedGpus();
                report.DetectedGpus = detectedGpus;

                if (detectedGpus.Count > 0)
                {
                    foreach (var gpu in detectedGpus)
                    {
                        Logger.Info($"[PROBE] Detected Graphics Hardware: '{gpu.Name}' (Driver: {gpu.DriverVersion}, Provider: {gpu.Provider})");
                    }
                }
                else
                {
                    Logger.Info("[PROBE] No dedicated graphics hardware identified via system display adapters.");
                }

                bool hasA100OrH100 = detectedGpus.Any(g =>
                    g.Name.Contains("A100", StringComparison.OrdinalIgnoreCase) ||
                    g.Name.Contains("H100", StringComparison.OrdinalIgnoreCase));

                Logger.Info("[PROBE] Testing NVIDIA NVENC hardware acceleration...");
                var (nvencOk, nvencError) = await TestEncoderSupportAsync(ffmpegPath, "h264_nvenc").ConfigureAwait(false);
                if (nvencOk)
                {
                    nvencStep.Status = "selected";
                    amfStep.Status = "untested";
                    qsvStep.Status = "untested";
                    cpuStep.Status = "untested";
                    report.SelectedEncoder = "h264_nvenc";
                    _cachedProbeReport = report;
                    _resolvedEncoder = "h264_nvenc";
                    Logger.Info($"[PROBE] Video Encoder selected: {report.SelectedEncoder}");
                    return report;
                }
                nvencStep.Status = "failed";
                if (hasA100OrH100)
                {
                    nvencStep.FailureReason = "NVIDIA A100/H100 architecture lacks NVENC video encoder (Compute-only GPU, NVDEC decoders only)";
                    Logger.Warn("[PROBE] [HARDWARE NOTICE] NVIDIA A100/H100 GPU detected. The NVIDIA A100 (GA100) is an enterprise datacenter GPU engineered without NVENC hardware video encoders (features NVDEC decoders only). CPU encoding (libx264) or an auxiliary workstation GPU will be utilized.");
                }
                else if (nvencError.Contains("Driver does not support the required nvenc API version", StringComparison.OrdinalIgnoreCase) ||
                    nvencError.Contains("minimum required Nvidia driver", StringComparison.OrdinalIgnoreCase))
                {
                    nvencStep.FailureReason = "NVIDIA Driver is outdated (Requires driver update to 570+ for NVENC SDK 13.1)";
                    Logger.Warn($"[PROBE] [ACTION REQUIRED] NVIDIA GPU/NVENC detected, but the installed NVIDIA driver is older than the NVENC SDK 13.1 API required by FFmpeg. Please update the NVIDIA driver to version 570.xx or newer (Production Branch / Enterprise) on this server.");
                }
                else if (nvencError.Contains("Cannot load nvcuda.dll", StringComparison.OrdinalIgnoreCase))
                {
                    nvencStep.FailureReason = "NVIDIA Driver / CUDA DLL missing";
                }
                else
                {
                    nvencStep.FailureReason = "Hardware / driver unavailable";
                }

                Logger.Info("[PROBE] NVENC unavailable. Testing AMD AMF (Radeon) hardware acceleration...");
                var (amfOk, amfError) = await TestEncoderSupportAsync(ffmpegPath, "h264_amf").ConfigureAwait(false);
                if (amfOk)
                {
                    amfStep.Status = "selected";
                    qsvStep.Status = "untested";
                    cpuStep.Status = "untested";
                    report.SelectedEncoder = "h264_amf";
                    _cachedProbeReport = report;
                    _resolvedEncoder = "h264_amf";
                    Logger.Info($"[PROBE] Video Encoder selected: {report.SelectedEncoder}");
                    return report;
                }
                amfStep.Status = "failed";
                amfStep.FailureReason = "AMD GPU / driver unavailable";

                Logger.Info("[PROBE] AMD AMF unavailable. Testing Intel Quick Sync (QSV) hardware acceleration...");
                var (qsvOk, qsvError) = await TestEncoderSupportAsync(ffmpegPath, "h264_qsv").ConfigureAwait(false);
                if (qsvOk)
                {
                    qsvStep.Status = "selected";
                    cpuStep.Status = "untested";
                    report.SelectedEncoder = "h264_qsv";
                    _cachedProbeReport = report;
                    _resolvedEncoder = "h264_qsv";
                    Logger.Info($"[PROBE] Video Encoder selected: {report.SelectedEncoder}");
                    return report;
                }
                qsvStep.Status = "failed";
                qsvStep.FailureReason = "Intel QSV hardware unavailable";

                cpuStep.Status = "selected";
                report.SelectedEncoder = "libx264";
                _cachedProbeReport = report;
                _resolvedEncoder = "libx264";
                Logger.Info($"[PROBE] No hardware encoder available. Video Encoder selected (CPU Fallback): {report.SelectedEncoder}");
                return report;
            }
            finally
            {
                _probeLock.Release();
            }
        }

        public static async Task<string> ResolveEncoderAsync(string ffmpegPath, string configuredEncoder)
        {
            if (!string.IsNullOrWhiteSpace(configuredEncoder) && !configuredEncoder.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                return configuredEncoder;
            }

            if (_resolvedEncoder != null)
                return _resolvedEncoder;

            var report = await GetEncoderProbeReportAsync(ffmpegPath).ConfigureAwait(false);
            return report.SelectedEncoder;
        }

        private static unsafe Task<(bool Supported, string ErrorMessage)> TestEncoderSupportAsync(string? ffmpegPath, string encoderName)
        {
            AVCodecContext* ctx = null;
            AVDictionary* opts = null;
            try
            {
                if (!FfmpegNativeResolver.EnsureInitialized())
                {
                    Logger.Warn($"[PROBE] Native FFmpeg libraries unavailable while checking {encoderName}.");
                    return Task.FromResult((false, "Native FFmpeg libraries unavailable"));
                }

                string? codecName = encoderName switch
                {
                    "h264_nvenc" => "h264_nvenc",
                    "h264_amf" => "h264_amf",
                    "h264_qsv" => "h264_qsv",
                    "libx264" => "libx264",
                    _ => null
                };

                if (string.IsNullOrEmpty(codecName))
                {
                    return Task.FromResult((false, $"Unsupported encoder target: {encoderName}"));
                }

                var codec = ffmpeg.avcodec_find_encoder_by_name(codecName);
                if (codec == null)
                {
                    return Task.FromResult((false, $"Native FFmpeg encoder '{codecName}' unavailable"));
                }

                ctx = ffmpeg.avcodec_alloc_context3(codec);
                if (ctx == null)
                {
                    return Task.FromResult((false, $"Failed to allocate codec context for '{codecName}'"));
                }

                ctx->codec_id = codec->id;
                ctx->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
                ctx->width = 256;
                ctx->height = 256;
                ctx->time_base = new AVRational { num = 1, den = 30 };
                ctx->framerate = new AVRational { num = 30, den = 1 };
                ctx->bit_rate = 1_000_000;
                ctx->max_b_frames = 0;
                ctx->pix_fmt = codecName == "h264_qsv"
                    ? AVPixelFormat.AV_PIX_FMT_NV12
                    : AVPixelFormat.AV_PIX_FMT_YUV420P;

                if (codecName == "h264_nvenc")
                {
                    ffmpeg.av_dict_set(&opts, "preset", "p2", 0);
                    ffmpeg.av_dict_set(&opts, "tune", "ll", 0);
                }
                else if (codecName == "h264_qsv")
                {
                    ffmpeg.av_dict_set(&opts, "preset", "veryfast", 0);
                    ffmpeg.av_dict_set(&opts, "low_power", "1", 0);
                }

                int openRet = ffmpeg.avcodec_open2(ctx, codec, &opts);
                if (openRet < 0)
                {
                    byte* errBuf = stackalloc byte[256];
                    ffmpeg.av_strerror(openRet, errBuf, 256);
                    string errText = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)errBuf) ?? $"error {openRet}";
                    return Task.FromResult((false, errText));
                }

                return Task.FromResult((true, string.Empty));
            }
            catch (Exception ex)
            {
                Logger.Warn($"[PROBE] Native encoder probe for {encoderName} failed ({ex.Message}). Assuming unsupported.");
                return Task.FromResult((false, ex.Message));
            }
            finally
            {
                if (opts != null)
                {
                    ffmpeg.av_dict_free(&opts);
                }
                if (ctx != null)
                {
                    ffmpeg.avcodec_free_context(&ctx);
                }
            }
        }

        public static List<GpuHardwareInfo> GetDetectedGpus()
        {
            var list = new List<GpuHardwareInfo>();
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var classKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                    if (classKey != null)
                    {
                        foreach (var subKeyName in classKey.GetSubKeyNames())
                        {
                            if (subKeyName.Length == 4 && int.TryParse(subKeyName, out _))
                            {
                                using var subKey = classKey.OpenSubKey(subKeyName);
                                if (subKey != null)
                                {
                                    var desc = subKey.GetValue("DriverDesc")?.ToString();
                                    var version = subKey.GetValue("DriverVersion")?.ToString();
                                    var provider = subKey.GetValue("ProviderName")?.ToString();

                                    if (!string.IsNullOrWhiteSpace(desc) &&
                                        !desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) &&
                                        !desc.Contains("RemoteFX", StringComparison.OrdinalIgnoreCase))
                                    {
                                        list.Add(new GpuHardwareInfo(desc.Trim(), (version ?? "Unknown").Trim(), (provider ?? "Unknown").Trim()));
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[PROBE] Registry GPU enumeration failed: {ex.Message}");
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                try
                {
                    if (File.Exists("/proc/driver/nvidia/version"))
                    {
                        string line = File.ReadAllLines("/proc/driver/nvidia/version").FirstOrDefault() ?? "";
                        list.Add(new GpuHardwareInfo("NVIDIA Graphics Device", line.Trim(), "NVIDIA"));
                    }
                }
                catch { }
            }
            return list;
        }

        public static string GetLocalIpAddress()
        {
            try
            {
                var interfaces = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .Where(ni => ni.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                                 ni.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback &&
                                 ni.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                    .OrderByDescending(ni => ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet)
                    .ThenByDescending(ni => ni.Speed);

                foreach (var ni in interfaces)
                {
                    var props = ni.GetIPProperties();
                    var unicast = props.UnicastAddresses
                        .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork &&
                                            !IPAddress.IsLoopback(u.Address));
                    if (unicast != null)
                    {
                        return unicast.Address.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[HardwareProbe] Failed to retrieve local IP address from network interfaces: {ex.Message}");
            }

            return "127.0.0.1";
        }

        public static HardwareMetricsSnapshot GetTelemetrySnapshot()
        {
            if (_telemetryEngine == null)
            {
                _telemetryEngine = new HardwareTelemetry();
            }

            var sysState = _telemetryEngine.GetSystemUsage();
            UpdateGpuMetrics(out double host3d, out double appNvenc);

            return new HardwareMetricsSnapshot
            {
                Gpu3dUsagePct = Math.Round(host3d, 2),
                GpuNvencUsagePct = Math.Round(appNvenc, 2),
                HostCpuUsagePct = Math.Round(sysState.HostCpu, 2),
                ProcessCpuUsagePct = Math.Round(sysState.ProcessCpu, 2),
                ProcessRamMb = Math.Round(sysState.ProcessRamMb, 2),
                HostRamUsagePct = Math.Round(sysState.HostRamPct, 2),
                HostTotalRamMb = Math.Round(sysState.HostTotalRamMb, 2)
            };
        }

        private static void UpdateGpuMetrics(out double host3d, out double appNvenc)
        {
            host3d = 0;
            appNvenc = 0;

            if (OperatingSystem.IsWindows())
            {
#if WINDOWS
                UpdateWindowsGpuMetrics(out host3d, out appNvenc);
#endif
            }
            else if (OperatingSystem.IsLinux())
            {
                UpdateLinuxGpuMetrics(out host3d, out appNvenc);
            }
        }

#if WINDOWS
        private static void UpdateWindowsGpuMetrics(out double host3d, out double appNvenc)
        {
            host3d = 0;
            appNvenc = 0;

#pragma warning disable CA1416
            lock (_gpuLock)
            {
                try
                {
                    if ((DateTime.UtcNow - _lastWindowsGpuRefresh).TotalSeconds > 10)
                    {
                        RefreshWindowsGpuCountersUnsafe();
                        _lastWindowsGpuRefresh = DateTime.UtcNow;
                    }

                    int currentPid = Process.GetCurrentProcess().Id;
                    double total3d = 0;
                    double appEncode = 0;

                    foreach (var kvp in _windowsGpuCounters)
                    {
                        try
                        {
                            double val = kvp.Value.NextValue();

                            if (kvp.Key.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase))
                            {
                                total3d += val;
                            }
                            else if (kvp.Key.Contains($"pid_{currentPid}_") &&
                                     kvp.Key.EndsWith("engtype_VideoEncode", StringComparison.OrdinalIgnoreCase))
                            {
                                appEncode += val;
                            }
                        }
                        catch { }
                    }

                    host3d = Math.Round(Math.Min(100.0, total3d), 1);
                    appNvenc = Math.Round(Math.Min(100.0, appEncode), 1);
                }
                catch { }
            }
#pragma warning restore CA1416
        }

        private static void RefreshWindowsGpuCountersUnsafe()
        {
#pragma warning disable CA1416
            try
            {
                var category = new PerformanceCounterCategory("GPU Engine");
                var instances = category.GetInstanceNames();
                var validInstances = new HashSet<string>(instances);

                var keysToRemove = _windowsGpuCounters.Keys.Where(k => !validInstances.Contains(k)).ToList();
                foreach (var key in keysToRemove)
                {
                    _windowsGpuCounters[key].Dispose();
                    _windowsGpuCounters.Remove(key);
                }

                foreach (var instance in instances)
                {
                    if (!_windowsGpuCounters.ContainsKey(instance))
                    {
                        if (instance.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase) ||
                            instance.EndsWith("engtype_VideoEncode", StringComparison.OrdinalIgnoreCase))
                        {
                            var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", instance, true);
                            counter.NextValue();
                            _windowsGpuCounters[instance] = counter;
                        }
                    }
                }
            }
            catch { }
#pragma warning restore CA1416
        }

#endif

        private static void UpdateLinuxGpuMetrics(out double host3d, out double appNvenc)
        {
            lock (_gpuLock)
            {
                if ((DateTime.UtcNow - _lastLinuxGpuRefresh).TotalSeconds < 2)
                {
                    host3d = _cachedLinux3d;
                    appNvenc = _cachedLinuxNvenc;
                    return;
                }

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "nvidia-smi",
                        Arguments = "--query-gpu=utilization.gpu,utilization.encoder --format=csv,noheader,nounits",
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    using var proc = Process.Start(psi);
                    if (proc != null)
                    {
                        string output = proc.StandardOutput.ReadToEnd();
                        proc.WaitForExit(500);

                        if (proc.ExitCode == 0)
                        {
                            var parts = output.Split(new[] { ',', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2)
                            {
                                if (double.TryParse(parts[0].Trim(), out double n3d)) _cachedLinux3d = Math.Round(n3d, 1);
                                if (double.TryParse(parts[1].Trim(), out double nEnc)) _cachedLinuxNvenc = Math.Round(nEnc, 1);

                                host3d = _cachedLinux3d;
                                appNvenc = _cachedLinuxNvenc;
                                _lastLinuxGpuRefresh = DateTime.UtcNow;
                                return;
                            }
                        }
                    }
                }
                catch { }

                try
                {
                    if (File.Exists("/sys/class/drm/card0/device/gpu_busy_percent"))
                    {
                        string busy = File.ReadAllText("/sys/class/drm/card0/device/gpu_busy_percent");
                        if (double.TryParse(busy.Trim(), out double amdBusy))
                        {
                            _cachedLinux3d = Math.Round(amdBusy, 1);
                            _cachedLinuxNvenc = 0;

                            host3d = _cachedLinux3d;
                            appNvenc = _cachedLinuxNvenc;
                            _lastLinuxGpuRefresh = DateTime.UtcNow;
                            return;
                        }
                    }
                }
                catch { }

                _lastLinuxGpuRefresh = DateTime.UtcNow;
                host3d = _cachedLinux3d;
                appNvenc = _cachedLinuxNvenc;
            }
        }
    }
}
