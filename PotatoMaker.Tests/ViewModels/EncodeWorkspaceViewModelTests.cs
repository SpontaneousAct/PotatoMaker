using Xunit;
using PotatoMaker.Core;
using PotatoMaker.GUI.Services;
using PotatoMaker.GUI.ViewModels;
using CommunityToolkit.Mvvm.Input;

namespace PotatoMaker.Tests.ViewModels;

public sealed class EncodeWorkspaceViewModelTests
{
    [Fact]
    public async Task SelectingFile_PopulatesProbeAndStrategySummary()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            bool accepted = workspace.FileInput.SetFile(inputPath);
            Assert.True(accepted);

            await analysisService.WaitForStrategyCountAsync(1);

            Assert.True(workspace.VideoSummary.HasData);
            Assert.True(workspace.VideoSummary.HasStrategy);
            Assert.Equal("1920x1080", workspace.VideoSummary.Resolution);
            Assert.Equal("0:00.0", workspace.VideoSummary.SelectedStart);
            Assert.Equal("1:35.0", workspace.VideoSummary.SelectedEnd);
            Assert.Contains(workspace.VideoSummary.CropOptions, option => option.Id == "16:9");
            Assert.Contains(workspace.VideoSummary.CropOptions, option => option.Id == "32:9");
            Assert.Equal("0:00.0 - 1:35.0", workspace.VideoSummary.SelectedRange);
            Assert.Equal("1:35.0", workspace.VideoSummary.SelectedDuration);
            Assert.Equal("59.94 fps", workspace.VideoSummary.StrategyOutputFrameRate);
            Assert.Equal("Auto", workspace.VideoSummary.StrategyCrop);
            Assert.Equal("1920x800", workspace.VideoSummary.CropModeHelperText);
            Assert.True(workspace.VideoSummary.IsCropModeHelperVisible);
            Assert.Equal("crop=1920:800:0:140,scale=-2:min(ih\\,1080)", workspace.VideoSummary.StrategyFilter);
            Assert.Equal("Ready", workspace.ConversionLog.StatusText);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ChangingClipRange_RebuildsStrategyForTrimmedDuration()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.ClipRange.StartSeconds = 15;
            workspace.ClipRange.EndSeconds = 45;

            await analysisService.WaitForStrategyCountAsync(2);

            Assert.Equal(TimeSpan.FromSeconds(30), analysisService.LastRequestedClipRange?.Duration);
            Assert.Equal(TimeSpan.FromSeconds(15), analysisService.LastRequestedClipRange?.Start);
            Assert.Equal("0:15.0", workspace.VideoSummary.SelectedStart);
            Assert.Equal("0:45.0", workspace.VideoSummary.SelectedEnd);
            Assert.Equal("0:15.0 - 0:45.0", workspace.VideoSummary.SelectedRange);
            Assert.Equal("0:30.0", workspace.VideoSummary.SelectedDuration);
            Assert.NotNull(workspace.VideoSummary.StrategyAnalysis);
            Assert.Equal("crop=1920:800:0:140", workspace.VideoSummary.StrategyAnalysis!.CropFilter);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ChangingClipRange_UpdatesSummaryImmediatelyAndCoalescesStrategyRefresh()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.ClipRange.StartSeconds = 5;
            workspace.ClipRange.EndSeconds = 80;
            workspace.ClipRange.StartSeconds = 15;
            workspace.ClipRange.EndSeconds = 45;

            Assert.Equal("0:15.0 - 0:45.0", workspace.VideoSummary.SelectedRange);
            Assert.Equal("0:30.0", workspace.VideoSummary.SelectedDuration);
            await analysisService.WaitForStrategyCountAsync(5);

            Assert.Equal(5, analysisService.StrategyCount);
            Assert.Equal(TimeSpan.FromSeconds(15), analysisService.LastRequestedClipRange?.Start);
            Assert.Equal(TimeSpan.FromSeconds(45), analysisService.LastRequestedClipRange?.End);
            Assert.Equal(1, analysisService.DetectCropCallCount);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ChangingClipRange_DuringCropDetection_KeepsPendingStateUntilCropCompletes()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new DelayedCropAnalysisService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForCropDetectionRequestAsync();

            Assert.Equal(ConversionStatus.Analysing, workspace.ConversionLog.Status);

            workspace.ClipRange.StartSeconds = 15;
            workspace.ClipRange.EndSeconds = 45;

            Assert.Equal("0:15.0 - 0:45.0", workspace.VideoSummary.SelectedRange);
            Assert.Equal("0:30.0", workspace.VideoSummary.SelectedDuration);
            Assert.False(workspace.VideoSummary.HasStrategy);
            Assert.Equal("Analyzing crop and strategy...", workspace.VideoSummary.StrategyStatus);
            Assert.Null(workspace.VideoSummary.StrategyCrop);

            analysisService.CompleteCropDetection("crop=1920:800:0:140");
            await analysisService.WaitForStrategyCountAsync(1);

            Assert.True(workspace.VideoSummary.HasStrategy);
            Assert.Equal("Auto", workspace.VideoSummary.StrategyCrop);
            Assert.Equal("1920x800", workspace.VideoSummary.CropModeHelperText);
            Assert.Equal(TimeSpan.FromSeconds(15), analysisService.LastRequestedClipRange?.Start);
            Assert.Equal(TimeSpan.FromSeconds(45), analysisService.LastRequestedClipRange?.End);
            Assert.Equal(1, analysisService.DetectCropCallCount);
            Assert.Equal(1, analysisService.StrategyCount);
            Assert.Equal(ConversionStatus.Idle, workspace.ConversionLog.Status);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ChangingCropMode_RebuildsStrategyWithSelectedAspectRatio()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.VideoSummary.SelectedCropOption = workspace.VideoSummary.CropOptions.Single(option => option.Id == "21:9");

            await analysisService.WaitForStrategyCountAsync(2);

            Assert.Equal("crop=1920:820:0:130", workspace.VideoSummary.StrategyAnalysis!.CropFilter);
            Assert.Equal("21:9", workspace.VideoSummary.StrategyCrop);
            Assert.Null(workspace.VideoSummary.CropModeHelperText);
            Assert.False(workspace.VideoSummary.IsCropModeHelperVisible);
            Assert.Equal("crop=1920:820:0:130,scale=-2:min(ih\\,1080)", workspace.VideoSummary.StrategyFilter);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ChangingCropMode_To32By9_RebuildsStrategyWithExpectedCropFilter()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.VideoSummary.SelectedCropOption = workspace.VideoSummary.CropOptions.Single(option => option.Id == "32:9");

            await analysisService.WaitForStrategyCountAsync(2);

            Assert.Equal("crop=1920:540:0:270", workspace.VideoSummary.StrategyAnalysis!.CropFilter);
            Assert.Equal("32:9", workspace.VideoSummary.StrategyCrop);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ChangingCropMode_ToSourceAspectRatio_RebuildsStrategyWithoutCropFilter()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.VideoSummary.SelectedCropOption = workspace.VideoSummary.CropOptions.Single(option => option.Id == "16:9");

            await analysisService.WaitForStrategyCountAsync(2);

            Assert.Null(workspace.VideoSummary.StrategyAnalysis!.CropFilter);
            Assert.Equal("16:9", workspace.VideoSummary.StrategyCrop);
            Assert.Equal("scale=-2:min(ih\\,1080)", workspace.VideoSummary.StrategyFilter);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task AutoCropHelper_ShowsNoCropDetected_WhenDetectionReturnsNothing()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService
            {
                DetectedCropFilter = null
            };
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            Assert.Equal("No crop detected", workspace.VideoSummary.CropModeHelperText);
            Assert.True(workspace.VideoSummary.IsCropModeHelperVisible);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public void VideoSummary_HidesUltrawideCropOption_ForNear21By9Source()
    {
        var summary = new VideoSummaryViewModel();

        summary.SetProbeResult(
            Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4"),
            new VideoInfo(TimeSpan.FromSeconds(60), 1920, 800, 24));

        Assert.DoesNotContain(summary.CropOptions, option => option.Id == "21:9");
    }

    [Fact]
    public void VideoSummary_ShowsSourceAspectRatioCropOption_ForMatchingSourceAspectRatio()
    {
        var summary = new VideoSummaryViewModel();

        summary.SetProbeResult(
            Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4"),
            new VideoInfo(TimeSpan.FromSeconds(60), 1920, 1080, 24));

        Assert.Contains(summary.CropOptions, option => option.Id == "16:9");
        Assert.Contains(summary.CropOptions, option => option.Id == "32:9");
    }

    [Fact]
    public void VideoSummary_StartsWithEmptyDisabledDropdowns()
    {
        var summary = new VideoSummaryViewModel();

        Assert.Empty(summary.CropOptions);
        Assert.Empty(summary.FrameRateOptions);
        Assert.False(summary.CanSelectCropMode);
        Assert.False(summary.CanSelectFrameRate);
        Assert.Null(summary.SelectedCropOption);
        Assert.Null(summary.SelectedFrameRateOption);
    }

    [Fact]
    public void VideoSummary_ShowsSourceFrameRateOption_ForMatchingSourceFrameRate()
    {
        var outputSettings = new OutputSettingsViewModel();
        var summary = new VideoSummaryViewModel(outputSettings);

        outputSettings.SetFrameRateMode(EncodeFrameRateMode.Fps60);
        summary.SetProbeResult(
            Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4"),
            new VideoInfo(TimeSpan.FromSeconds(60), 1920, 1080, 60));

        EncodeFrameRateMode[] modes = summary.FrameRateOptions.Select(option => option.Value).ToArray();

        Assert.Equal([EncodeFrameRateMode.Fps30, EncodeFrameRateMode.Original], modes);
        Assert.Equal(EncodeFrameRateMode.Original, summary.SelectedFrameRateOption?.Value);
        Assert.Equal("60 FPS", summary.SelectedFrameRateOption?.Label);
        Assert.Equal(EncodeFrameRateMode.Fps60, outputSettings.FrameRateMode);
    }

    [Fact]
    public void VideoSummary_HidesNoOpHigherFrameRateOptions_ForNonIntegerSourceFrameRate()
    {
        var outputSettings = new OutputSettingsViewModel();
        var summary = new VideoSummaryViewModel(outputSettings);

        outputSettings.SetFrameRateMode(EncodeFrameRateMode.Fps60);
        summary.SetProbeResult(
            Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4"),
            new VideoInfo(TimeSpan.FromSeconds(60), 1920, 1080, 59.94));

        EncodeFrameRateMode[] modes = summary.FrameRateOptions.Select(option => option.Value).ToArray();

        Assert.Equal(
        [
            EncodeFrameRateMode.Fps30,
            EncodeFrameRateMode.Original
        ], modes);
        Assert.Equal(EncodeFrameRateMode.Original, summary.SelectedFrameRateOption?.Value);
        Assert.Equal("59.94 FPS", summary.SelectedFrameRateOption?.Label);
    }

    [Fact]
    public void VideoSummary_UsesSharedOutputSettingsInstance()
    {
        var workspace = new EncodeWorkspaceViewModel(
            new RecordingAnalysisService(),
            new NoOpEncodingService(),
            new StaticEncoderCapabilityService(),
            null,
            initializeEncoderSupport: false);

        Assert.Same(workspace.OutputSettings, workspace.VideoSummary.OutputSettings);
    }

    [Fact]
    public async Task CropAndTrimOnly_ExportsSelectionAndRestoresCompressionPreferences()
    {
        string path = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(path, "video");
        try
        {
            var analysis = new RecordingAnalysisService(useCorePlanner: true);
            var encoder = new RecordingEncodingService();
            using var workspace = new EncodeWorkspaceViewModel(
                analysis, encoder, new StaticEncoderCapabilityService(), null, initializeEncoderSupport: false);
            Assert.True(workspace.FileInput.SetFile(path));
            await analysis.WaitForStrategyCountAsync(1);
            var summary = workspace.VideoSummary;
            workspace.ClipRange.StartSeconds = 12.5;
            workspace.ClipRange.EndSeconds = 27.25;
            workspace.OutputSettings.SetFrameRateMode(EncodeFrameRateMode.Fps30);
            workspace.OutputSettings.OutputSizeLimitMb = 1;
            Assert.Equal("Compress", workspace.EncodeButtonText);

            workspace.OutputSettings.SetNvencSupport(true);
            workspace.OutputSettings.UseNvencEncoder = false;
            workspace.OutputSettings.CropAndTrimOnly = true;
            Assert.Equal("Export", workspace.EncodeButtonText);
            Assert.False(summary.CanSelectFrameRate);
            Assert.Equal(EncodeFrameRateMode.Original, summary.SelectedFrameRateOption?.Value);
            Assert.Equal("crop=1920:800:0:140", summary.StrategyFilter);
            summary.SelectedCropOption = summary.CropOptions.Single(option => option.Id == "none");
            Assert.Null(summary.StrategyAnalysis!.CropFilter);
            summary.SelectedCropOption = summary.CropOptions.Single(option => option.Id == "1:1");
            Assert.Equal("1080x1080", summary.StrategyResolution);
            Assert.Equal("59.94 fps", summary.StrategyOutputFrameRate);
            Assert.Null(summary.StrategyBitrate);
            Assert.Equal("Single file", summary.StrategyParts);

            await workspace.StartEncodeCommand.ExecuteAsync(null);
            EncodeRequest request = await encoder.WaitForRequestAsync();
            Assert.True(request.Settings.CropAndTrimOnly);
            Assert.Equal(EncoderChoice.Nvenc, request.Settings.Encoder);
            Assert.Equal("crop=1080:1080:420:0", request.Strategy.VideoFilter);
            Assert.Equal(TimeSpan.FromSeconds(12.5), request.ClipRange?.Start);
            Assert.Equal(TimeSpan.FromSeconds(27.25), request.ClipRange?.End);

            workspace.OutputSettings.CropAndTrimOnly = false;
            Assert.False(workspace.OutputSettings.UseNvencEncoder);
            Assert.Equal("Compress", workspace.EncodeButtonText);
            Assert.True(summary.CanSelectFrameRate);
            Assert.Equal(EncodeFrameRateMode.Fps30, summary.SelectedFrameRateOption?.Value);
            Assert.Equal("30 fps", summary.StrategyOutputFrameRate);
            Assert.Equal(1, workspace.OutputSettings.OutputSizeLimitMb);
            Assert.NotNull(summary.StrategyBitrate);
            Assert.Equal(1, analysis.DetectCropCallCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task StartingEncode_ForwardsSelectedClipRange()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var encodingService = new RecordingEncodingService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                encodingService,
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.ClipRange.StartSeconds = 12;
            workspace.ClipRange.EndSeconds = 27;
            await analysisService.WaitForStrategyCountAsync(2);

            workspace.OutputSettings.UseNvencEncoder = false;
            workspace.OutputSettings.SetCpuEncodePreset(10);
            workspace.OutputSettings.SetFrameRateMode(EncodeFrameRateMode.Fps30);
            workspace.OutputSettings.OutputSizeLimitMb = 50;
            workspace.OutputSettings.OutputNamePrefix = "share_";
            workspace.OutputSettings.OutputNameSuffix = "_mobile";

            workspace.EncodeButtonCommand.Execute(null);
            EncodeRequest request = await encodingService.WaitForRequestAsync();

            Assert.Equal(TimeSpan.FromSeconds(12), request.ClipRange?.Start);
            Assert.Equal(TimeSpan.FromSeconds(27), request.ClipRange?.End);
            Assert.Equal(EncoderChoice.SvtAv1, request.Settings.Encoder);
            Assert.Equal("share_", request.Settings.OutputNamePrefix);
            Assert.Equal("_mobile", request.Settings.OutputNameSuffix);
            Assert.Equal(EncodeFrameRateMode.Fps30, request.Settings.FrameRateMode);
            Assert.Equal(47.5, request.Settings.TargetSizeMb);
            Assert.Equal(45.0, request.Settings.EffectiveTargetMb);
            Assert.Equal(10, request.Settings.SvtAv1Preset);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task SuccessfulEncode_NotifiesCompletion()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var notifier = new RecordingEncodeCompletionNotifier();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false,
                notifier,
                TimeSpan.FromMilliseconds(100));

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            await workspace.StartEncodeCommand.ExecuteAsync(null);

            Assert.Equal(1, notifier.NotificationCount);
            Assert.Equal(ConversionStatus.Done, workspace.ConversionLog.Status);
            Assert.Equal(100, workspace.ConversionLog.ProgressPercent);
            Assert.StartsWith("Done in ", workspace.ConversionLog.StatusText);
            Assert.True(workspace.StartEncodeCommand.CanExecute(null));
            Assert.False(workspace.CancelEncodeCommand.CanExecute(null));

            await Task.Delay(200);

            Assert.Equal(ConversionStatus.Done, workspace.ConversionLog.Status);
            Assert.StartsWith("Done in ", workspace.ConversionLog.StatusText);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task AddToQueue_SnapshotsCurrentSelectionAndSettings()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, new string('q', 1_000));

        try
        {
            var analysisService = new RecordingAnalysisService();
            var queue = new CompressionQueueViewModel(
                null,
                new NoOpEncodingService(),
                new EncodeExecutionCoordinator());
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                queue,
                new EncodeExecutionCoordinator(),
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.ClipRange.StartSeconds = 20;
            workspace.ClipRange.EndSeconds = 45;
            await analysisService.WaitForStrategyCountAsync(2);
            workspace.OutputSettings.SetCustomOutputFolder(@"D:\Queued");
            workspace.OutputSettings.UseNvencEncoder = false;
            workspace.OutputSettings.SetCpuEncodePreset(8);
            workspace.OutputSettings.OutputNamePrefix = "social_";
            workspace.OutputSettings.OutputNameSuffix = "_mobile";

            await ((IAsyncRelayCommand)workspace.AddToQueueCommand).ExecuteAsync(null);

            CompressionQueueItemViewModel queuedItem = Assert.Single(queue.Items);
            Assert.Equal(Path.GetFullPath(inputPath), queuedItem.InputPath);
            Assert.Equal(Path.GetFullPath(@"D:\Queued"), queuedItem.OutputDirectory);
            Assert.Equal(TimeSpan.FromSeconds(20), queuedItem.ClipRange.Start);
            Assert.Equal(TimeSpan.FromSeconds(45), queuedItem.ClipRange.End);
            Assert.Equal(EncoderChoice.SvtAv1, queuedItem.Settings.Encoder);
            Assert.Equal(8, queuedItem.Settings.SvtAv1Preset);
            Assert.Equal("social_", queuedItem.Settings.OutputNamePrefix);
            Assert.Equal("_mobile", queuedItem.Settings.OutputNameSuffix);
            Assert.Equal(263, queuedItem.SelectedSizeBytes);
            Assert.True(workspace.IsCurrentSelectionQueued);
            Assert.Equal(0d, workspace.QueueButtonAddOpacity);
            Assert.Equal(1d, workspace.QueueButtonAddedOpacity);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task AddToQueue_AllowsSameClipAgainWhenCropModeChanges()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, new string('q', 1_000));

        try
        {
            var analysisService = new RecordingAnalysisService();
            var queue = new CompressionQueueViewModel(
                null,
                new NoOpEncodingService(),
                new EncodeExecutionCoordinator());
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                queue,
                new EncodeExecutionCoordinator(),
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            await ((IAsyncRelayCommand)workspace.AddToQueueCommand).ExecuteAsync(null);
            Assert.Single(queue.Items);
            Assert.True(workspace.IsCurrentSelectionQueued);
            Assert.False(workspace.AddToQueueCommand.CanExecute(null));

            workspace.VideoSummary.SelectedCropOption = workspace.VideoSummary.CropOptions.Single(option => option.Id == "21:9");
            await analysisService.WaitForStrategyCountAsync(2);
            Assert.False(workspace.IsCurrentSelectionQueued);
            Assert.True(workspace.AddToQueueCommand.CanExecute(null));

            await ((IAsyncRelayCommand)workspace.AddToQueueCommand).ExecuteAsync(null);

            Assert.Equal(2, queue.Items.Count);
            Assert.Equal("crop=1920:800:0:140", queue.Items[0].Strategy.CropFilter);
            Assert.Equal("crop=1920:820:0:130", queue.Items[1].Strategy.CropFilter);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task SuccessfulEncode_MarksCurrentVideoAsProcessed()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var tracker = new RecordingProcessedVideoTracker();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false,
                processedVideoTracker: tracker);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            await workspace.StartEncodeCommand.ExecuteAsync(null);

            Assert.Equal(Path.GetFullPath(inputPath), await tracker.WaitForMarkedPathAsync());
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task CancelledEncode_DoesNotNotifyCompletion()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var notifier = new RecordingEncodeCompletionNotifier();
            var encodingService = new BlockingEncodingService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                encodingService,
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false,
                notifier,
                TimeSpan.FromMilliseconds(100));

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            Task encodeTask = workspace.StartEncodeCommand.ExecuteAsync(null);
            await encodingService.WaitForStartAsync();
            workspace.CancelEncodeCommand.Execute(null);
            await encodeTask;

            Assert.Equal(0, notifier.NotificationCount);
            Assert.Equal(ConversionStatus.Cancelled, workspace.ConversionLog.Status);

            await Task.Delay(200);

            Assert.Equal(ConversionStatus.Idle, workspace.ConversionLog.Status);
            Assert.Equal("Ready", workspace.ConversionLog.StatusText);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task FailedEncode_DoesNotNotifyCompletion()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var notifier = new RecordingEncodeCompletionNotifier();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new ThrowingEncodingService(),
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false,
                notifier);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            await workspace.StartEncodeCommand.ExecuteAsync(null);

            Assert.Equal(0, notifier.NotificationCount);
            Assert.Equal(ConversionStatus.Error, workspace.ConversionLog.Status);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task TrimCommands_UseCurrentPlaybackPosition()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var player = new VideoPlayerViewModel(initializePlayer: false);
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                player,
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            player.TimelineSeconds = 18;
            player.SetTrimStartCommand.Execute(null);
            await analysisService.WaitForStrategyCountAsync(2);

            player.TimelineSeconds = 41;
            player.SetTrimEndCommand.Execute(null);
            await analysisService.WaitForStrategyCountAsync(3);

            Assert.Equal(TimeSpan.FromSeconds(18), workspace.ClipRange.Start);
            Assert.Equal(TimeSpan.FromSeconds(41), workspace.ClipRange.End);
            Assert.Equal("0:18.0 - 0:41.0", workspace.VideoSummary.SelectedRange);
            Assert.Equal("0:23.0", workspace.VideoSummary.SelectedDuration);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ResetRange_RestoresTheFullClip()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var player = new VideoPlayerViewModel(initializePlayer: false);
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                player,
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.ClipRange.StartSeconds = 18;
            workspace.ClipRange.EndSeconds = 41;
            Assert.True(workspace.ResetRangeCommand.CanExecute(null));

            workspace.ResetRangeCommand.Execute(null);

            Assert.Equal(TimeSpan.Zero, workspace.ClipRange.Start);
            Assert.Equal(workspace.VideoSummary.Info!.Duration, workspace.ClipRange.End);
            Assert.False(workspace.ResetRangeCommand.CanExecute(null));
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task PreviewTrimBoundary_UpdatesPlaybackPositionWhileAdjustingSelection()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var player = new VideoPlayerViewModel(initializePlayer: false);
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                player,
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.BeginTrimBoundaryPreview();
            workspace.PreviewTrimBoundary(ClipBoundary.Start, TimeSpan.FromSeconds(22));
            await analysisService.WaitForStrategyCountAsync(2);

            Assert.Equal(TimeSpan.FromSeconds(22), workspace.ClipRange.Start);
            Assert.Equal(22, workspace.VideoPlayer.TimelineSeconds);

            workspace.PreviewTrimBoundary(ClipBoundary.End, TimeSpan.FromSeconds(48));
            await analysisService.WaitForStrategyCountAsync(3);

            Assert.Equal(TimeSpan.FromSeconds(48), workspace.ClipRange.End);
            Assert.Equal(48, workspace.VideoPlayer.TimelineSeconds);

            workspace.EndTrimBoundaryPreview();
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task PreviewTrimBoundary_ClampsToMinimumDurationAtStart()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var player = new VideoPlayerViewModel(initializePlayer: false);
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                player,
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.ClipRange.StartSeconds = 0;
            workspace.ClipRange.EndSeconds = 5;
            await analysisService.WaitForStrategyCountAsync(2);

            workspace.BeginTrimBoundaryPreview();
            workspace.PreviewTrimBoundary(ClipBoundary.End, TimeSpan.Zero);
            await analysisService.WaitForStrategyCountAsync(3);

            Assert.Equal(TimeSpan.Zero, workspace.ClipRange.Start);
            Assert.Equal(TimeSpan.FromSeconds(0.1), workspace.ClipRange.End);
            Assert.Equal(0.1, workspace.VideoPlayer.TimelineSeconds, precision: 3);

            workspace.EndTrimBoundaryPreview();
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ChangingOutputSettings_PersistsThroughCoordinator()
    {
        string outputFolder = Path.Combine(Path.GetTempPath(), $"potatomaker-out-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputFolder);

        try
        {
            var settingsCoordinator = new RecordingSettingsCoordinator(new AppSettings
            {
                Theme = AppTheme.Light,
                UseNvencEncoder = true,
                OutputNamePrefix = "",
                OutputNameSuffix = "_discord",
                FrameRateMode = EncodeFrameRateMode.Original,
                PreviewVolumePercent = 100,
                SvtAv1Preset = 6,
                LastOutputFolder = null
            });
            var workspace = new EncodeWorkspaceViewModel(
                new RecordingAnalysisService(),
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                settingsCoordinator,
                initializeEncoderSupport: false);

            workspace.OutputSettings.SetCustomOutputFolder(outputFolder);

            AppSettings persisted = await settingsCoordinator.WaitForUpdateAsync();

            Assert.Equal(outputFolder, persisted.LastOutputFolder);
        }
        finally
        {
            Directory.Delete(outputFolder, recursive: true);
        }
    }

    [Fact]
    public async Task SelectingAndClearingFile_PreservesExplicitCustomOutputFolderWhenItMatchesSourceFolder()
    {
        string outputFolder = Path.Combine(Path.GetTempPath(), $"potatomaker-out-{Guid.NewGuid():N}");
        string inputPath = Path.Combine(outputFolder, $"potatomaker-{Guid.NewGuid():N}.mp4");
        Directory.CreateDirectory(outputFolder);
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var settingsCoordinator = new RecordingSettingsCoordinator(new AppSettings
            {
                Theme = AppTheme.Light,
                UseNvencEncoder = true,
                OutputNamePrefix = "",
                OutputNameSuffix = "_discord",
                FrameRateMode = EncodeFrameRateMode.Original,
                PreviewVolumePercent = 100,
                SvtAv1Preset = 6,
                LastOutputFolder = outputFolder
            });
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                settingsCoordinator,
                initializeEncoderSupport: false);

            Assert.Equal(outputFolder, workspace.OutputSettings.CustomOutputFolder);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            Assert.Equal(outputFolder, workspace.OutputSettings.CustomOutputFolder);
            Assert.Equal(outputFolder, workspace.OutputSettings.OutputFolderPath);
            Assert.Equal(outputFolder, settingsCoordinator.Current.LastOutputFolder);

            workspace.FileInput.ClearFileCommand.Execute(null);

            Assert.Equal(outputFolder, workspace.OutputSettings.CustomOutputFolder);
            Assert.Equal(outputFolder, workspace.OutputSettings.OutputFolderPath);
            Assert.Equal(outputFolder, settingsCoordinator.Current.LastOutputFolder);
        }
        finally
        {
            File.Delete(inputPath);
            Directory.Delete(outputFolder, recursive: true);
        }
    }

    [Fact]
    public async Task ChangingOutputNameSettings_PersistsThroughCoordinator()
    {
        var settingsCoordinator = new RecordingSettingsCoordinator(new AppSettings
        {
            Theme = AppTheme.Light,
            UseNvencEncoder = true,
            OutputNamePrefix = "",
            OutputNameSuffix = "_discord",
            FrameRateMode = EncodeFrameRateMode.Original,
            PreviewVolumePercent = 100,
            SvtAv1Preset = 6
        });
        var workspace = new EncodeWorkspaceViewModel(
            new RecordingAnalysisService(),
            new NoOpEncodingService(),
            new StaticEncoderCapabilityService(),
            settingsCoordinator,
            initializeEncoderSupport: false);

        workspace.OutputSettings.OutputNamePrefix = "share_";

        AppSettings persisted = await settingsCoordinator.WaitForUpdateAsync();

        Assert.Equal("share_", persisted.OutputNamePrefix);
        Assert.Equal("_discord", persisted.OutputNameSuffix);
    }

    [Fact]
    public void InitialSettings_ApplyVolumeAndCpuPreset()
    {
        const double initialVolume = 37;
        const int initialPreset = 10;
        const EncodeFrameRateMode initialFrameRateMode = EncodeFrameRateMode.Fps30;
        var player = new VideoPlayerViewModel(initializePlayer: false);
        var workspace = new EncodeWorkspaceViewModel(
            new RecordingAnalysisService(),
            new NoOpEncodingService(),
            player,
            new StaticEncoderCapabilityService(),
            new RecordingSettingsCoordinator(new AppSettings
            {
                Theme = AppTheme.Light,
                UseNvencEncoder = false,
                OutputNamePrefix = "clip_",
                OutputNameSuffix = "_mobile",
                FrameRateMode = initialFrameRateMode,
                PreviewVolumePercent = initialVolume,
                SvtAv1Preset = initialPreset,
                LastOutputFolder = "C:\\encoded"
            }),
            initializeEncoderSupport: false);

        Assert.Equal(initialVolume, workspace.VideoPlayer.VolumePercent);
        Assert.Equal(initialPreset, workspace.OutputSettings.CpuEncodePreset);
        Assert.False(workspace.OutputSettings.UseNvencEncoder);
        Assert.Equal("clip_", workspace.OutputSettings.OutputNamePrefix);
        Assert.Equal("_mobile", workspace.OutputSettings.OutputNameSuffix);
        Assert.Equal(initialFrameRateMode, workspace.OutputSettings.FrameRateMode);
        Assert.Equal("C:\\encoded", workspace.OutputSettings.CustomOutputFolder);
    }

    [Fact]
    public async Task LoadingFile_DefaultsFrameRateModeToSourceFpsWithoutPersistingSetting()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var settingsCoordinator = new RecordingSettingsCoordinator(new AppSettings
            {
                Theme = AppTheme.Light,
                UseNvencEncoder = false,
                OutputNamePrefix = "clip_",
                OutputNameSuffix = "_mobile",
                FrameRateMode = EncodeFrameRateMode.Fps30,
                PreviewVolumePercent = 100,
                SvtAv1Preset = 6
            });
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                settingsCoordinator,
                initializeEncoderSupport: false);

            Assert.Equal(EncodeFrameRateMode.Fps30, workspace.OutputSettings.FrameRateMode);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            Assert.Equal(EncodeFrameRateMode.Original, workspace.OutputSettings.FrameRateMode);
            Assert.Equal(EncodeFrameRateMode.Original, analysisService.LastRequestedSettings?.FrameRateMode);
            Assert.Equal(EncodeFrameRateMode.Fps30, settingsCoordinator.Current.FrameRateMode);
            Assert.Equal("59.94 FPS", workspace.VideoSummary.SelectedFrameRateOption?.Label);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task ChangingVolume_PersistsThroughCoordinator()
    {
        var settingsCoordinator = new RecordingSettingsCoordinator(new AppSettings
        {
            Theme = AppTheme.Light,
            UseNvencEncoder = true,
            OutputNamePrefix = "",
            OutputNameSuffix = "_discord",
            FrameRateMode = EncodeFrameRateMode.Original,
            PreviewVolumePercent = 100,
            SvtAv1Preset = 6
        });
        var workspace = new EncodeWorkspaceViewModel(
            new RecordingAnalysisService(),
            new NoOpEncodingService(),
            new VideoPlayerViewModel(initializePlayer: false),
            new StaticEncoderCapabilityService(),
            settingsCoordinator,
            initializeEncoderSupport: false);

        workspace.VideoPlayer.VolumePercent = 44;

        AppSettings persisted = await settingsCoordinator.WaitForUpdateAsync();

        Assert.Equal(44, persisted.PreviewVolumePercent);
    }

    [Fact]
    public async Task ChangingCpuPreset_PersistsThroughCoordinator()
    {
        var settingsCoordinator = new RecordingSettingsCoordinator(new AppSettings
        {
            Theme = AppTheme.Light,
            UseNvencEncoder = true,
            OutputNamePrefix = "",
            OutputNameSuffix = "_discord",
            FrameRateMode = EncodeFrameRateMode.Original,
            PreviewVolumePercent = 100,
            SvtAv1Preset = 6
        });
        var workspace = new EncodeWorkspaceViewModel(
            new RecordingAnalysisService(),
            new NoOpEncodingService(),
            new StaticEncoderCapabilityService(),
            settingsCoordinator,
            initializeEncoderSupport: false);

        workspace.OutputSettings.SetCpuEncodePreset(11);

        AppSettings persisted = await settingsCoordinator.WaitForUpdateAsync();

        Assert.Equal(10, persisted.SvtAv1Preset);
    }

    [Fact]
    public async Task ChangingFrameRateMode_RebuildsStrategyAndPersistsThroughCoordinator()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var settingsCoordinator = new RecordingSettingsCoordinator(new AppSettings
            {
                Theme = AppTheme.Light,
                UseNvencEncoder = true,
                OutputNamePrefix = "",
                OutputNameSuffix = "_discord",
                FrameRateMode = EncodeFrameRateMode.Original,
                PreviewVolumePercent = 100,
                SvtAv1Preset = 6
            });
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                settingsCoordinator,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.OutputSettings.SetFrameRateMode(EncodeFrameRateMode.Fps30);

            await analysisService.WaitForStrategyCountAsync(2);
            AppSettings persisted = await settingsCoordinator.WaitForUpdateAsync();

            Assert.Equal(EncodeFrameRateMode.Fps30, analysisService.LastRequestedSettings?.FrameRateMode);
            Assert.Equal(EncodeFrameRateMode.Fps30, persisted.FrameRateMode);
            Assert.Equal("30 fps", workspace.VideoSummary.StrategyOutputFrameRate);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task DisposingDuringEncode_CancelsWithoutThrowing()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var encodingService = new BlockingEncodingService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                encodingService,
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            Task encodeTask = workspace.StartEncodeCommand.ExecuteAsync(null);
            await encodingService.WaitForStartAsync();

            workspace.Dispose();

            await encodeTask;
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    [Fact]
    public async Task EncodingInProgress_LocksSourceSelectionUntilCompletion()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        string replacementPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mov");
        await File.WriteAllTextAsync(inputPath, "video");
        await File.WriteAllTextAsync(replacementPath, "replacement");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var encodingService = new BlockingEncodingService();
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                encodingService,
                new StaticEncoderCapabilityService(),
                null,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            string fullInputPath = Path.GetFullPath(inputPath);
            Task encodeTask = workspace.StartEncodeCommand.ExecuteAsync(null);
            await encodingService.WaitForStartAsync();

            Assert.True(workspace.IsEncodeInProgress);
            Assert.False(workspace.FileInput.ClearFileCommand.CanExecute(null));
            Assert.False(workspace.FileInput.SelectFileCommand.CanExecute(null));

            workspace.FileInput.ClearFileCommand.Execute(null);
            Assert.Equal(fullInputPath, workspace.FileInput.InputFilePath);

            bool changed = workspace.FileInput.SetFile(replacementPath);

            Assert.False(changed);
            Assert.Equal(fullInputPath, workspace.FileInput.InputFilePath);
            Assert.Equal(FileInputViewModel.LockedSelectionMessage, workspace.FileInput.ValidationMessage);

            workspace.CancelEncodeCommand.Execute(null);
            await encodeTask;

            Assert.False(workspace.IsEncodeInProgress);
            Assert.True(workspace.FileInput.ClearFileCommand.CanExecute(null));
            Assert.True(workspace.FileInput.SelectFileCommand.CanExecute(null));
        }
        finally
        {
            File.Delete(inputPath);
            File.Delete(replacementPath);
        }
    }

    private sealed class RecordingAnalysisService(bool useCorePlanner = false) : IVideoAnalysisService
    {
        private readonly List<StrategyAnalysis> _strategies = [];

        public string? DetectedCropFilter { get; set; } = "crop=1920:800:0:140";

        public Task<VideoInfo> ProbeAsync(string inputPath, CancellationToken ct = default) =>
            Task.FromResult(new VideoInfo(TimeSpan.FromSeconds(95), 1920, 1080, 59.94));

        public int StrategyCount
        {
            get
            {
                lock (_strategies)
                {
                    return _strategies.Count;
                }
            }
        }

        public int DetectCropCallCount { get; private set; }

        public VideoClipRange? LastRequestedClipRange { get; private set; }

        public EncodeSettings? LastRequestedSettings { get; private set; }

        public Task<string?> DetectCropAsync(string inputPath, VideoInfo info, CancellationToken ct = default)
        {
            DetectCropCallCount++;
            return Task.FromResult(DetectedCropFilter);
        }

        public Task<StrategyAnalysis> AnalyzeStrategyAsync(
            string inputPath,
            VideoInfo info,
            EncodeSettings settings,
            string? cropFilter = null,
            VideoClipRange? clipRange = null,
            CancellationToken ct = default)
        {
            LastRequestedClipRange = clipRange;
            LastRequestedSettings = settings;
            var strategy = useCorePlanner
                ? StrategyAnalyzer.BuildAnalysis(inputPath, info, settings, cropFilter, clipRange)
                : new StrategyAnalysis(
                    Path.GetFullPath(inputPath),
                    cropFilter,
                    EncodePlanner.BuildFrameRateFilter(info.FrameRate, settings),
                    EncodePlanner.ResolveOutputFrameRate(info.FrameRate, settings),
                    new EncodePlanner.EncodePlan(1800, 1, "scale=-2:min(ih\\,1080)", "1080p (original)"));

            lock (_strategies)
            {
                _strategies.Add(strategy);
            }

            return Task.FromResult(strategy);
        }

        public async Task<StrategyAnalysis> WaitForStrategyCountAsync(int expectedCount)
        {
            for (int attempt = 0; attempt < 200; attempt++)
            {
                lock (_strategies)
                {
                    if (_strategies.Count >= expectedCount)
                        return _strategies[expectedCount - 1];
                }

                await Task.Delay(10);
            }

            throw new TimeoutException($"Timed out waiting for {expectedCount} strategy calls.");
        }
    }

    private sealed class DelayedCropAnalysisService : IVideoAnalysisService
    {
        private readonly TaskCompletionSource _cropRequestedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string?> _cropResultTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<StrategyAnalysis> _strategies = [];

        public int DetectCropCallCount { get; private set; }

        public int StrategyCount
        {
            get
            {
                lock (_strategies)
                {
                    return _strategies.Count;
                }
            }
        }

        public VideoClipRange? LastRequestedClipRange { get; private set; }

        public Task<VideoInfo> ProbeAsync(string inputPath, CancellationToken ct = default) =>
            Task.FromResult(new VideoInfo(TimeSpan.FromSeconds(95), 1920, 1080, 59.94));

        public Task<string?> DetectCropAsync(string inputPath, VideoInfo info, CancellationToken ct = default)
        {
            DetectCropCallCount++;
            _cropRequestedTcs.TrySetResult();
            ct.Register(() => _cropResultTcs.TrySetCanceled(ct));
            return _cropResultTcs.Task;
        }

        public Task<StrategyAnalysis> AnalyzeStrategyAsync(
            string inputPath,
            VideoInfo info,
            EncodeSettings settings,
            string? cropFilter = null,
            VideoClipRange? clipRange = null,
            CancellationToken ct = default)
        {
            LastRequestedClipRange = clipRange;
            var strategy = new StrategyAnalysis(
                Path.GetFullPath(inputPath),
                cropFilter,
                EncodePlanner.BuildFrameRateFilter(info.FrameRate, settings),
                EncodePlanner.ResolveOutputFrameRate(info.FrameRate, settings),
                new EncodePlanner.EncodePlan(1800, 1, "scale=-2:min(ih\\,1080)", "1080p (original)"));

            lock (_strategies)
            {
                _strategies.Add(strategy);
            }

            return Task.FromResult(strategy);
        }

        public void CompleteCropDetection(string? cropFilter) => _cropResultTcs.TrySetResult(cropFilter);

        public Task WaitForCropDetectionRequestAsync() => _cropRequestedTcs.Task;

        public async Task<StrategyAnalysis> WaitForStrategyCountAsync(int expectedCount)
        {
            for (int attempt = 0; attempt < 200; attempt++)
            {
                lock (_strategies)
                {
                    if (_strategies.Count >= expectedCount)
                        return _strategies[expectedCount - 1];
                }

                await Task.Delay(10);
            }

            throw new TimeoutException($"Timed out waiting for {expectedCount} strategy calls.");
        }
    }

    private sealed class NoOpEncodingService : IVideoEncodingService
    {
        public Task<ProcessingPipelineResult> RunAsync(
            EncodeRequest request,
            Microsoft.Extensions.Logging.ILogger<ProcessingPipeline> logger,
            IProgress<EncodeProgress>? progress = null,
            CancellationToken ct = default) =>
            Task.FromResult(new ProcessingPipelineResult([], 0));
    }

    private sealed class RecordingEncodingService : IVideoEncodingService
    {
        private readonly TaskCompletionSource<EncodeRequest> _requestTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ProcessingPipelineResult> RunAsync(
            EncodeRequest request,
            Microsoft.Extensions.Logging.ILogger<ProcessingPipeline> logger,
            IProgress<EncodeProgress>? progress = null,
            CancellationToken ct = default)
        {
            _requestTcs.TrySetResult(request);
            return Task.FromResult(new ProcessingPipelineResult([], 0));
        }

        public Task<EncodeRequest> WaitForRequestAsync() => _requestTcs.Task;
    }

    private sealed class BlockingEncodingService : IVideoEncodingService
    {
        private readonly TaskCompletionSource _startTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ProcessingPipelineResult> RunAsync(
            EncodeRequest request,
            Microsoft.Extensions.Logging.ILogger<ProcessingPipeline> logger,
            IProgress<EncodeProgress>? progress = null,
            CancellationToken ct = default)
        {
            _startTcs.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new OperationCanceledException(ct);
        }

        public Task WaitForStartAsync() => _startTcs.Task;
    }

    private sealed class ThrowingEncodingService : IVideoEncodingService
    {
        public Task<ProcessingPipelineResult> RunAsync(
            EncodeRequest request,
            Microsoft.Extensions.Logging.ILogger<ProcessingPipeline> logger,
            IProgress<EncodeProgress>? progress = null,
            CancellationToken ct = default) =>
            Task.FromException<ProcessingPipelineResult>(new InvalidOperationException("Encode failed."));
    }

    private sealed class StaticEncoderCapabilityService : IEncoderCapabilityService
    {
        public Task<bool> IsAv1NvencSupportedAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task ChangingOutputSizeLimit_RebuildsStrategyAndPersistsThroughCoordinator()
    {
        string inputPath = Path.Combine(Path.GetTempPath(), $"potatomaker-{Guid.NewGuid():N}.mp4");
        await File.WriteAllTextAsync(inputPath, "video");

        try
        {
            var analysisService = new RecordingAnalysisService();
            var settingsCoordinator = new RecordingSettingsCoordinator(new AppSettings());
            var workspace = new EncodeWorkspaceViewModel(
                analysisService,
                new NoOpEncodingService(),
                new StaticEncoderCapabilityService(),
                settingsCoordinator,
                initializeEncoderSupport: false);

            Assert.True(workspace.FileInput.SetFile(inputPath));
            await analysisService.WaitForStrategyCountAsync(1);

            workspace.OutputSettings.OutputSizeLimitMb = 50;

            await analysisService.WaitForStrategyCountAsync(2);
            AppSettings persisted = await settingsCoordinator.WaitForUpdateAsync();

            Assert.Equal(50, persisted.OutputSizeLimitMb);
            Assert.Equal(47.5, analysisService.LastRequestedSettings?.TargetSizeMb);
            Assert.Equal(45.0, analysisService.LastRequestedSettings?.EffectiveTargetMb);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    private sealed class RecordingEncodeCompletionNotifier : IEncodeCompletionNotifier
    {
        public int NotificationCount { get; private set; }

        public void NotifyEncodeSucceeded()
        {
            NotificationCount++;
        }
    }

    private sealed class RecordingProcessedVideoTracker : IProcessedVideoTracker
    {
        private readonly TaskCompletionSource<string> _markedPathTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler? ProcessedVideosChanged;

        public bool IsProcessed(string videoPath, DateTimeOffset lastModified) => false;

        public Task MarkProcessedAsync(string videoPath, CancellationToken ct = default)
        {
            _markedPathTcs.TrySetResult(Path.GetFullPath(videoPath));
            ProcessedVideosChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task<string> WaitForMarkedPathAsync() => _markedPathTcs.Task;
    }

    private sealed class RecordingSettingsCoordinator : IAppSettingsCoordinator
    {
        private TaskCompletionSource<AppSettings> _updateTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RecordingSettingsCoordinator(AppSettings initialSettings)
        {
            Current = initialSettings;
        }

        public AppSettings Current { get; private set; }

        public Task UpdateAsync(Func<AppSettings, AppSettings> update, CancellationToken ct = default)
        {
            Current = update(Current);
            _updateTcs.TrySetResult(Current);
            return Task.CompletedTask;
        }

        public async Task<AppSettings> WaitForUpdateAsync()
        {
            AppSettings settings = await _updateTcs.Task;
            _updateTcs = new TaskCompletionSource<AppSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
            return settings;
        }
    }
}
