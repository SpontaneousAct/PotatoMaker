using PotatoMaker.Core;
using PotatoMaker.GUI.ViewModels;
using Xunit;

namespace PotatoMaker.Tests.ViewModels;

public sealed class VideoSummaryViewModelTests
{
    [Fact]
    public void EditSummary_ReflectsTheActualCropAndVideoCompatibility()
    {
        var summary = new VideoSummaryViewModel();
        var info = new VideoInfo(TimeSpan.FromMinutes(1), 1920, 1080, 60, 4000) { VideoCodec = "h264" };
        var strategy = new StrategyAnalysis("clip.mp4", null, null, 60, new EncodePlanner.EncodePlan(null, 1, null, "1920x1080"));
        summary.SetProbeResult(strategy.InputPath, info);
        summary.OutputSettings.CropAndTrimOnly = true;
        summary.SetStrategyResult(strategy);
        Assert.Contains("hidden frames", summary.EditSummary);

        summary.SetStrategyResult(strategy with { CropFilter = "crop=1080:1080:420:0" });
        Assert.Contains("bitrate cap", summary.EditSummary);
        summary.SetStrategyPending();
        Assert.Null(summary.EditSummary);

        summary.SetProbeResult(strategy.InputPath, info with { VideoCodec = "wmv3" });
        summary.SetStrategyResult(strategy);
        Assert.Contains("Re-encodes", summary.EditSummary);
        summary.OutputSettings.CropAndTrimOnly = false;
        Assert.Null(summary.EditSummary);
    }
}
