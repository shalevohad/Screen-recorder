using System;
using FFmpeg.AutoGen;

namespace ITB_SCREEN_RECORDER.Core.Media.Engine;

public static unsafe class FfmpegNativeCapabilities
{
    public static bool SupportsEncoder(string encoderName)
    {
        if (string.IsNullOrWhiteSpace(encoderName) || !FfmpegNativeResolver.EnsureInitialized())
        {
            return false;
        }

        return ffmpeg.avcodec_find_encoder_by_name(encoderName) != null;
    }
}
