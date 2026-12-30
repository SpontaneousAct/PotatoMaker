using FFMpegCore;
using PotatoMaker.Core;
using Xunit;

namespace PotatoMaker.Tests.Core;

public sealed class VideoInfoTests
{
    [Theory]
    [InlineData(90)]
    [InlineData(-90)]
    [InlineData(270)]
    [InlineData(-270)]
    [InlineData(450)]
    public void FromProbeResult_QuarterTurn_UsesDisplayedDimensionsForCroppingAndPlanning(int rotation)
    {
        VideoInfo info = VideoInfo.FromProbeResult(TimeSpan.FromSeconds(60), new VideoStream
        {
            Width = 1920,
            Height = 1080,
            Rotation = rotation,
            FrameRate = 30,
            BitRate = 4_000_000
        });

        Assert.Equal(1080, info.Width);
        Assert.Equal(1920, info.Height);
        Assert.Equal(30, info.FrameRate);
        Assert.Equal(4000, info.SourceVideoBitrateKbps);
        Assert.Equal(TimeSpan.FromSeconds(60), info.Duration);

        // The same 21:9 preset previously produced a crop wider than the
        // 1080-pixel frame that FFmpeg supplies after automatic rotation.
        string? cropFilter = EncodePlanner.BuildCenteredCropFilterForAspectRatio(info.Width, info.Height, 21, 9);
        Assert.Equal("crop=1080:460:0:730", cropFilter);

        EncodePlanner.EncodePlan plan = EncodePlanner.PlanStrategy(
            info.Duration.TotalSeconds, info.Width, info.Height, info.FrameRate, new EncodeSettings());
        Assert.Equal("1080p (downscaled)", plan.ResolutionLabel);
        Assert.NotNull(plan.ScaleFilter);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(180)]
    [InlineData(-180)]
    [InlineData(360)]
    public void FromProbeResult_WithoutQuarterTurn_PreservesCodedDimensions(int rotation)
    {
        VideoInfo info = VideoInfo.FromProbeResult(TimeSpan.FromSeconds(10), new VideoStream
        {
            Width = 1920,
            Height = 1080,
            Rotation = rotation
        });

        Assert.Equal(1920, info.Width);
        Assert.Equal(1080, info.Height);
    }
}
