// ==========================================
// File: ITB-SCREEN-RECORDER.Core/Contracts/Media/IMediaCompositionEngine.cs
// ==========================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ITB_SCREEN_RECORDER.Core.Contracts.Media;

/// <summary>
/// Describes an input source for native in-process FFmpeg composition.
/// </summary>
public sealed class NativeCompositionInput
{
    public string PathOrManifest { get; init; } = string.Empty;
    public bool IsConcatManifest { get; init; }
    public double? SeekSeconds { get; init; }
    public double? DurationSeconds { get; init; }
}

/// <summary>
/// Describes a native in-process FFmpeg composition/transcoding job.
/// </summary>
public sealed class NativeCompositionRequest
{
    public IReadOnlyList<NativeCompositionInput> Inputs { get; init; } = Array.Empty<NativeCompositionInput>();
    public string? FilterComplex { get; init; }
    public string OutputPath { get; init; } = string.Empty;
    public string VideoEncoderName { get; init; } = "libx264";
    public int VideoBitrateKbps { get; init; } = 4000;
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public double Fps { get; init; } = 30.0;
    public bool IncludeAudio { get; init; } = true;
    public int AudioSampleRate { get; init; } = 48000;
    public int AudioChannels { get; init; } = 2;
    public int AudioBitrateKbps { get; init; } = 128;
    public double? MaxDurationSeconds { get; init; }
    public string? VideoMapLabel { get; init; }
    public string? AudioMapLabel { get; init; }
}

/// <summary>
/// Native in-process media composition, remuxing, transcoding, and synthetic generation engine.
/// Executes all media operations via FFmpeg.AutoGen bindings with zero external process spawning.
/// </summary>
public interface IMediaCompositionEngine
{
    Task<bool> GenerateSyntheticVideoAsync(
        string xi_outputPath,
        int xi_width,
        int xi_height,
        double xi_fps,
        double xi_durationSeconds,
        bool xi_hasAudio,
        int xi_audioSampleRate = 48000,
        int xi_audioChannels = 2,
        byte[]? xi_stillImageBmp = null,
        CancellationToken xi_ct = default);

    Task<bool> RemuxToStreamAsync(
        string xi_inputPath,
        double xi_seekSeconds,
        double xi_durationSeconds,
        Stream xo_destinationStream,
        CancellationToken xi_ct = default);

    Task<bool> TranscodeToStreamAsync(
        string xi_inputPath,
        double xi_seekSeconds,
        double xi_durationSeconds,
        double xi_speed,
        int? xi_maxHeight,
        string xi_videoEncoderName,
        Stream xo_destinationStream,
        CancellationToken xi_ct = default);

    Task<bool> ConcatManifestToStreamAsync(
        string xi_manifestContent,
        Stream xo_destinationStream,
        bool xi_reencode,
        string xi_videoEncoderName,
        CancellationToken xi_ct = default);

    Task<bool> ConcatManifestToFileAsync(
        string xi_manifestContent,
        string xi_outputPath,
        double? xi_maxDurationSeconds,
        string xi_videoEncoderName,
        CancellationToken xi_ct = default);

    Task<bool> ExecuteCompositionAsync(
        NativeCompositionRequest xi_request,
        IProgress<(double SecondsProcessed, double Fps, double SpeedMultiplier)>? xi_progress = null,
        CancellationToken xi_ct = default);
}

