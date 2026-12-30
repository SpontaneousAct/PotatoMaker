using PotatoMaker.Core;
using Xunit;

namespace PotatoMaker.Tests.Core;

public sealed class EditExportTests
{
    private static readonly VideoInfo Source = new(TimeSpan.FromHours(2), 3840, 2160, 119.88, 5000)
    {
        VideoCodec = "h264",
        AudioCodecs = ["aac", "pcm_s16le"]
    };

    [Fact]
    public void Analysis_KeepsCroppedResolutionAndFrameRateWithoutUploadBudgetOrSplits()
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

    private static readonly EncodeJob Selection = new(
        "source.mp4", "out.tmp", TimeSpan.FromSeconds(2.5), 0, 128, null, StartOffsetSecs: 3.1208, SegmentSecs: 2.5);

    [Theory]
    [InlineData("av1")]
    [InlineData("hevc")]
    [InlineData("h264")]
    [InlineData("vp9")]
    public void Trim_CopiesVideoAndSeeksOnlyBeforeInput(string codec)
    {
        var source = Source with { VideoCodec = codec };
        Assert.True(VideoEncoder.CanCopyVideo(source, null));
        string args = VideoEncoder.BuildEditArguments(Selection, source, EncoderChoice.Nvenc, true, 0).Arguments;

        Assert.True(args.IndexOf("-ss 3.1208", StringComparison.Ordinal) < args.IndexOf("-i ", StringComparison.Ordinal));
        Assert.Contains("-ss 3.1208", args);
        Assert.DoesNotContain("-ss 0", args);
        Assert.Contains("-t 2.5", args);
        Assert.Contains("-c:v copy", args);
        Assert.DoesNotContain("-maxrate", args);
        Assert.DoesNotContain("-vf", args);
        Assert.Contains("-map 0:a?", args);
        Assert.Contains("-c:a copy", args);
        Assert.Contains("-c:a:1 aac -b:a:1 128k", args);
        Assert.Contains("-f mp4", args);
    }

    [Theory]
    [InlineData(EncoderChoice.SvtAv1, "libx264", "-preset veryfast -crf 18")]
    [InlineData(EncoderChoice.Nvenc, "av1_nvenc", "-preset p3 -rc vbr")]
    public void Crop_UsesRateLimitedSinglePassAndKeepsTiming(EncoderChoice encoder, string codec, string options)
    {
        var job = Selection with { VideoFilter = "crop=2160:2160:840:0" };
        Assert.False(VideoEncoder.CanCopyVideo(Source, job.VideoFilter));
        Assert.False(VideoEncoder.CanCopyVideo(Source with { VideoCodec = "wmv3" }, null));
        string args = VideoEncoder.BuildEditArguments(job, Source, encoder, false, 2531).Arguments;
        Assert.Contains("-ss 3.1208", args);
        Assert.Contains("-ss 0", args);
        Assert.Contains("-t 2.5", args);
        Assert.Contains($"-c:v {codec}", args);
        Assert.Contains(options, args);
        Assert.Contains("-maxrate 2531k -bufsize 2531k", args);
        Assert.DoesNotContain("-qp 0", args);
        Assert.DoesNotContain("-pass ", args);
        Assert.Contains("-fps_mode passthrough", args);
        Assert.Contains("-enc_time_base:v demux", args);
        Assert.DoesNotContain("scale=", args);
        Assert.Contains($"-vf {job.VideoFilter}", args);
        Assert.Contains("-c:a copy", args);
    }

    [Fact]
    public void Av1_CropsInHardwareOnlyWhenCodedAndDisplayCoordinatesMatch()
    {
        var source = Source with { VideoCodec = "av1", PixelFormat = "yuv420p" };
        var job = Selection with { VideoFilter = "crop=2160:2100:800:12" };
        string Args(VideoInfo info) => VideoEncoder.BuildEditArguments(job, info, EncoderChoice.Nvenc, false, 2000).Arguments;

        Assert.Contains("-c:v av1_cuvid -crop 12x48x800x880", Args(source));
        Assert.DoesNotContain("-vf", Args(source));
        Assert.Contains("-vf crop=2160:2100:800:12", Args(source with { Rotation = 90 }));
        Assert.Contains("-vf crop=2160:2100:800:12", Args(source with { PixelFormat = "yuv420p10le" }));
    }

    [Fact]
    public void RateCeiling_UsesSourceBitrateAndRetainedAreaEvenForOldUnbudgetedJobs()
    {
        var source = new VideoInfo(TimeSpan.FromSeconds(600), 5120, 1440, 120, 77836) { AudioCodecs = ["aac"] };
        var job = Selection with { VideoFilter = "crop=2560:1440:1280:0" };
        const long bytes = 5_853_358_344;
        Assert.Equal(35026, VideoEncoder.EditMaxRateKbps(job, source, bytes));
        Assert.Equal(70052, VideoEncoder.EditMaxRateKbps(Selection, source, bytes));
        Assert.InRange(VideoEncoder.EditMaxRateKbps(job, source with { SourceVideoBitrateKbps = null }, bytes), 34000, 36000);
        Assert.InRange(VideoEncoder.EditMaxRateKbps(job, source, bytes / 2), 17000, 18000);
    }

    [Fact]
    public void IncompatibleAudio_DoesNotGetTheWholeSourceBitrate()
    {
        var source = new VideoInfo(TimeSpan.FromSeconds(5), 640, 360, 30) { AudioCodecs = ["vorbis"] };
        Assert.Equal(14, VideoEncoder.EditAudioRateKbps(Selection, source, 17604));
        Assert.Equal(128, VideoEncoder.EditAudioRateKbps(Selection, source, 1_000_000));
    }

    [Fact]
    public void Filenames_KeepDifferentCropsAndCompressedCopySeparate()
    {
        var settings = new EncodeSettings { CropAndTrimOnly = true, OutputNamePrefix = "my_", OutputNameSuffix = "_video" };
        VideoClipRange range = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8));

        string Stem(EncodeSettings options, string? crop) =>
            OutputFileNameBuilder.BuildOutputStem("clip", options, range, crop);

        Assert.Equal("my_clip_000001000-000008000_edit_video", Stem(settings, null));
        Assert.Equal("my_clip_000001000-000008000_edit_2160x2160_video", Stem(settings, "crop=2160:2160:840:0"));
        Assert.Equal("my_clip_000001000-000008000_edit_3840x1644_video", Stem(settings, "crop=3840:1644:0:258"));
        Assert.Equal("my_clip_000001000-000008000_video", Stem(settings with { CropAndTrimOnly = false }, null));
    }
}
