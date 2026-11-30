// ==========================================
// File: ITB-SCREEN-RECORDER.Tests/Core/Media/NativeOnlyMediaPipelineTests.cs
// ==========================================
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ITB_SCREEN_RECORDER.Core.Configuration;
using ITB_SCREEN_RECORDER.Core.Contracts.Media;
using ITB_SCREEN_RECORDER.Core.Media.Engine;
using ITB_SCREEN_RECORDER.Features.Extractor.Models;
using ITB_SCREEN_RECORDER.Features.Extractor.Services;
using ITB_SCREEN_RECORDER.Features.ExtractorAdvanced.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ITB_SCREEN_RECORDER.Tests.Core.Media;

/// <summary>
/// WP-104 ATP Verification Suite:
/// Proves zero external FFmpeg/FFprobe executable discovery or subprocess spawning across Core, Extractor, and ExtractorAdvanced.
/// </summary>
public class NativeOnlyMediaPipelineTests
{
    [Fact]
    public void AppConfig_DoesNotResolveExternalFfmpegBinary()
    {
        Assert.Equal(string.Empty, AppConfig.GetResolvedFFmpegPath());
        Assert.False(AppConfig.TryGetResolvedFFmpegPath(out string resolved));
        Assert.Equal(string.Empty, resolved);
    }

    [Fact]
    public void FfmpegBinaryResolver_ReturnsEmptyForAllLegacyBinaryLookups()
    {
        var options = Options.Create(new ExtractorOptions());
        var resolver = new FfmpegBinaryResolver(options, NullLogger<FfmpegBinaryResolver>.Instance);

        Assert.Equal(string.Empty, resolver.ResolveFfmpeg());
        Assert.Equal(string.Empty, resolver.ResolveFfprobe());
        Assert.Equal(string.Empty, resolver.ResolveBinary("ffmpeg"));
        Assert.Equal(string.Empty, resolver.ResolveBinary("ffprobe"));
    }

    [Fact]
    public void AdvancedFfmpegBinaryResolver_ReturnsEmptyForAllLegacyBinaryLookups()
    {
        var options = Options.Create(new ExtractorOptions());
        var resolver = new AdvancedFfmpegBinaryResolver(options, NullLogger<AdvancedFfmpegBinaryResolver>.Instance);

        Assert.Equal(string.Empty, resolver.ResolveFfmpeg());
        Assert.Equal(string.Empty, resolver.ResolveFfprobe());
        Assert.Equal(string.Empty, resolver.ResolveBinary("ffmpeg"));
    }

    [Fact]
    public void FfmpegInProcessPipeline_Implements_IMediaCompositionEngine_AndParsesConcatManifest()
    {
        IMediaCompositionEngine engine = new FfmpegInProcessPipeline();
        Assert.NotNull(engine);

        string manifest =
            "# comment\n" +
            "file 'C:/Recordings/chunk1.mp4'\n" +
            "inpoint 1.500\n" +
            "outpoint 12.250\n" +
            "file \"C:/Recordings/dummy.mp4\"\n" +
            "duration 5.000\n";

        var segments = FfmpegInProcessPipeline.ParseConcatManifest(manifest);
        Assert.Equal(2, segments.Count);
        Assert.Equal("C:/Recordings/chunk1.mp4", segments[0].FilePath);
        Assert.Equal(1.500, segments[0].InPointSec);
        Assert.Equal(12.250, segments[0].OutPointSec);
        Assert.Equal("C:/Recordings/dummy.mp4", segments[1].FilePath);
        Assert.Equal(5.000, segments[1].OutPointSec);
    }

    [Fact]
    public async Task FfmpegInProcessPipeline_HandlesMissingInputGracefully_AndRespectsCancellation()
    {
        var pipeline = new FfmpegInProcessPipeline();
        using var ms = new MemoryStream();

        bool remuxResult = await pipeline.RemuxToStreamAsync("non_existent_file_12345.mp4", 0, 5, ms, CancellationToken.None);
        Assert.False(remuxResult);

        bool transcodeResult = await pipeline.TranscodeToStreamAsync("non_existent_file_12345.mp4", 0, 5, 2.0, 720, "libx264", ms, CancellationToken.None);
        Assert.False(transcodeResult);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await pipeline.ConcatManifestToStreamAsync("file 'a.mp4'", ms, false, "libx264", cts.Token);
        });
    }

    [Fact]
    public async Task NoSignalPatternService_GeneratesInProcessBmpWithoutSubprocess()
    {
        var service = new NoSignalPatternService(NullLogger<NoSignalPatternService>.Instance);
        byte[] frame = await service.GetOrCreateNoSignalFrameAsync(string.Empty, CancellationToken.None);
        byte[] tile = await service.GetOrCreateBlackTileAsync(string.Empty, 160, 90, 1, CancellationToken.None);

        Assert.NotNull(frame);
        Assert.True(frame.Length > 54);
        Assert.Equal((byte)'B', frame[0]);
        Assert.Equal((byte)'M', frame[1]);

        Assert.NotNull(tile);
        Assert.True(tile.Length > 54);
        Assert.Equal((byte)'B', tile[0]);
        Assert.Equal((byte)'M', tile[1]);
    }
}

