using PotatoMaker.Core;
using Xunit;

namespace PotatoMaker.Tests.Core;

public sealed class LosslessExportTests
{
    private static readonly VideoInfo Source = new(TimeSpan.FromHours(2), 3840, 2160, 119.88, 5000)
    {
        VideoCodec = "h264",
        AudioCodecs = ["aac", "pcm_s16le"]
    };

    [Fact]
    public void Analysis_KeepsCroppedPixelsAndFrameRateWithoutBitrateOrSplits()
    {
        string path = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        File.WriteAllText(path, "video");
        try
        {
            EncodeSettings settings = new EncodeSettings
            {
                CropAndTrimOnly = true,
                FrameRateMode = EncodeFrameRateMode.Fps30
            }.WithOutputSizeLimit(1);
            VideoClipRange range = new(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(90));
            const string crop = "crop=2160:2160:840:0";
            var analysis = StrategyAnalyzer.BuildAnalysis(path, Source, settings, crop, range);

            Assert.Equal(1, analysis.Plan.Parts);
            Assert.Equal("2160x2160", analysis.Plan.ResolutionLabel);
            Assert.Null(analysis.Plan.VideoBitrateKbps);
            Assert.False(analysis.Plan.IsBitrateCappedToSource);
            Assert.Null(analysis.Plan.ScaleFilter);
            Assert.Null(analysis.FrameRateFilter);
            Assert.Equal(Source.FrameRate, analysis.OutputFrameRate);
            Assert.Equal(crop, analysis.VideoFilter);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("crop=2160:2160:840:0")]
    [InlineData(null)]
    public void Trim_UsesAccurateLosslessVideoAndKeepsCompatibleAudio(string? crop)
    {
        var job = new EncodeJob("source.mp4", "out.tmp", TimeSpan.FromSeconds(2.5), 0, 128,
            crop, StartOffsetSecs: 3.1208, SegmentSecs: 2.5);

        string args = VideoEncoder.BuildLosslessArguments(job, Source).Arguments;

        Assert.Contains("-ss 3.1208", args);
        Assert.Contains("-ss 0", args);
        Assert.Contains("-t 2.5", args);
        Assert.Contains("libx264", args);
        Assert.Contains("-qp 0", args);
        Assert.Contains("-pix_fmt +", args);
        Assert.Contains("-fps_mode passthrough", args);
        Assert.Contains("-enc_time_base:v demux", args);
        Assert.Contains("-map 0:a?", args);
        Assert.Contains("-c:a copy", args);
        Assert.Contains("-c:a:1 alac", args);
        Assert.Contains("-f mp4", args);
        Assert.DoesNotContain("-b:", args);
        Assert.DoesNotContain("scale=", args);
        if (crop is null)
            Assert.DoesNotContain("-vf", args);
        else
            Assert.Contains($"-vf {crop}", args);
    }

    [Fact]
    public void FullRange_CopiesCompatibleVideoOnlyWhenUncropped()
    {
        var job = new EncodeJob("source.mp4", "out.tmp", Source.Duration, 0, 128, null);
        string original = VideoEncoder.BuildLosslessArguments(job, Source).Arguments;
        string cropped = VideoEncoder.BuildLosslessArguments(
            job with { VideoFilter = "crop=2160:2160:840:0" }, Source).Arguments;

        Assert.Contains("-c:v copy", original);
        Assert.DoesNotContain("libx264", original);
        Assert.Contains("libx264", cropped);
        Assert.DoesNotContain("-c:v copy", cropped);
    }

    [Fact]
    public void Filenames_KeepDifferentCropsAndCompressedCopySeparate()
    {
        var settings = new EncodeSettings { CropAndTrimOnly = true, OutputNamePrefix = "my_", OutputNameSuffix = "_video" };
        VideoClipRange range = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8));

        string Stem(EncodeSettings options, string? crop) =>
            OutputFileNameBuilder.BuildOutputStem("clip", options, range, crop);

        Assert.Equal("my_clip_000001000-000008000_lossless_video", Stem(settings, null));
        Assert.Equal("my_clip_000001000-000008000_lossless_2160x2160_video", Stem(settings, "crop=2160:2160:840:0"));
        Assert.Equal("my_clip_000001000-000008000_lossless_3840x1644_video", Stem(settings, "crop=3840:1644:0:258"));
        Assert.Equal("my_clip_000001000-000008000_video", Stem(settings with { CropAndTrimOnly = false }, null));
    }
}
